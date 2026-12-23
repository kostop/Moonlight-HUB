using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace MoonlightHub.Core;

/// <summary>
/// 原生进程内剪贴板同步引擎（替代全部 Python 旁路脚本）：
/// 基于 Win32 WM_CLIPBOARDUPDATE 事件驱动（零轮询开销），原生支持文本与无损原图（PNG/CF_DIB 像素面积择优），
/// 通过序号与内容哈希抑制回环，并与 <see cref="FileClipboardBridge"/> 协同处理文件快传。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NativeClipboardEngine : IDisposable
{
    private const string ClassName = "MoonlightHubNativeClipboard";
    private const uint WM_CLOSE_CLIP = 0x8011;
    private const uint WM_RUN_CLIP = 0x8012;
    private const uint WM_CLIPBOARDUPDATE = 0x031D;
    private const uint CF_DIB = 8;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_HDROP = 15;
    private const uint CF_DIBV5 = 17;
    private const int MaxBytes = 32 * 1024 * 1024;

    private static readonly TimeSpan EchoSuppressWindow = TimeSpan.FromSeconds(4);
    private static int _classSeq;

    private readonly ConcurrentQueue<Action> _work = new();
    private Thread? _thread;
    private IntPtr _hwnd;
    private string? _windowClassName;
    private WndProc? _wndProc;
    private uint _pngFormat;
    private uint _ownSequence;
    private string _lastAppliedHash = string.Empty;
    private DateTime _lastAppliedUtc;
    private volatile bool _enabled;

    public event Action<string>? LocalTextCopied;
    public event Action<byte[]>? LocalImageCopied;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public void Start()
    {
        if (_thread != null) return;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "NativeClipboard" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// 原生剪贴板激活时停止残留的旧版 Python 旁路剪贴板脚本（deskflow_clipboard_sync.py / deskflow-config-sync.py），
    /// 防止新旧两套剪贴板同步同时运行把同一份内容重复写入两遍；绝不触碰 deskflow-core。
    /// </summary>
    public static int StopLegacyClipboardSidecars()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var stopped = 0;
        foreach (var proc in System.Diagnostics.Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (!proc.ProcessName.StartsWith("python", StringComparison.OrdinalIgnoreCase)) continue;
                    var (_, cmd) = NativeProcessInfo.Query(proc.Id);
                    if (string.IsNullOrWhiteSpace(cmd)) continue;
                    if (!cmd.Contains("deskflow_clipboard_sync.py", StringComparison.OrdinalIgnoreCase)
                        && !cmd.Contains("deskflow-config-sync.py", StringComparison.OrdinalIgnoreCase))
                        continue;
                    proc.Kill(entireProcessTree: true);
                    stopped++;
                }
                catch { }
            }
        }
        if (stopped > 0)
            Log.Info($"原生剪贴板: 已停止 {stopped} 个残留旧版 Python 旁路同步脚本，避免剪贴板重复写入");
        return stopped;
    }

    /// <summary>将对端传来的纯文本写入本机剪贴板并记录回环抑制（同内容 4 秒内不重复写入历史）。</summary>
    /// <param name="text">UTF-8 解码后的文本内容。</param>
    public Task<bool> ApplyRemoteTextAsync(string text)
    {
        var hash = HashUtf8(text);
        return OnWindowThread(() =>
        {
            if (hash == _lastAppliedHash && (DateTime.UtcNow - _lastAppliedUtc) < EchoSuppressWindow)
                return true;
            _lastAppliedHash = hash;
            _lastAppliedUtc = DateTime.UtcNow;
            if (!SetUnicodeText(text)) return false;
            _lastAppliedUtc = DateTime.UtcNow;
            return true;
        });
    }

    /// <summary>将对端传来的无损 PNG 图像同时写入 CF_DIB 与 PNG 剪贴板格式（同内容 4 秒内不重复写入历史）。</summary>
    /// <param name="pngBytes">图片字节（PNG/JPEG 均可自动解码构建 24 位 DIB 与无损 PNG）。</param>
    public Task<bool> ApplyRemoteImageAsync(byte[] pngBytes)
    {
        var image = FileClipboardBridge.BuildClipboardImage(pngBytes);
        if (image == null) return Task.FromResult(false);
        var hash = Convert.ToHexString(SHA256.HashData(image.Png));
        return OnWindowThread(() =>
        {
            if (hash == _lastAppliedHash && (DateTime.UtcNow - _lastAppliedUtc) < EchoSuppressWindow)
                return true;
            _lastAppliedHash = hash;
            _lastAppliedUtc = DateTime.UtcNow;
            if (!SetImageFormats(image)) return false;
            _lastAppliedUtc = DateTime.UtcNow;
            return true;
        });
    }

    private void Run(ManualResetEventSlim ready)
    {
        var listening = false;
        var module = GetModuleHandle(null);
        try
        {
            _wndProc = WindowProc;
            var className = $"{ClassName}_{Interlocked.Increment(ref _classSeq)}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = module,
                lpszClassName = className,
            };
            if (RegisterClassEx(ref wc) != 0)
            {
                _windowClassName = className;
                _hwnd = CreateWindowEx(0, className, "Moonlight Hub native clipboard", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, module, IntPtr.Zero);
            }
            _pngFormat = RegisterClipboardFormat("PNG");
            if (_hwnd != IntPtr.Zero) ChangeWindowMessageFilterEx(_hwnd, WM_CLIPBOARDUPDATE, 1, IntPtr.Zero);
            listening = _hwnd != IntPtr.Zero && AddClipboardFormatListener(_hwnd);
        }
        catch (Exception ex)
        {
            Log.Warn("原生剪贴板: 创建监听窗口失败: " + ex.Message);
        }
        finally
        {
            ready.Set();
        }
        try
        {
            if (!listening) return;
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (_hwnd != IntPtr.Zero) { RemoveClipboardFormatListener(_hwnd); DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
            if (_windowClassName != null) { UnregisterClass(_windowClassName, module); _windowClassName = null; }
            GC.KeepAlive(_wndProc);
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_CLIPBOARDUPDATE:
                if (_enabled)
                {
                    try { HandleLocalUpdate(); }
                    catch (Exception ex) { Log.Debug("原生剪贴板读取异常: " + ex.Message); }
                }
                return IntPtr.Zero;
            case WM_RUN_CLIP:
                while (_work.TryDequeue(out var action)) action();
                return IntPtr.Zero;
            case WM_CLOSE_CLIP:
                RemoveClipboardFormatListener(hwnd);
                DestroyWindow(hwnd);
                _hwnd = IntPtr.Zero;
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void HandleLocalUpdate()
    {
        var seq = GetClipboardSequenceNumber();
        if (seq == _ownSequence) return;
        // 含文件列表时交给 FileClipboardBridge（已内置单张图片位图附带与 WeType 缓存过滤），避免重复发两次
        if (IsClipboardFormatAvailable(CF_HDROP)) return;

        if (_pngFormat != 0 && IsClipboardFormatAvailable(_pngFormat) || IsClipboardFormatAvailable(CF_DIBV5) || IsClipboardFormatAvailable(CF_DIB))
        {
            var png = ReadBestImagePng();
            if (png is { Length: > 0 and <= MaxBytes })
            {
                var hash = Convert.ToHexString(SHA256.HashData(png));
                if (hash == _lastAppliedHash && (DateTime.UtcNow - _lastAppliedUtc) < EchoSuppressWindow) return;
                _lastAppliedHash = hash;
                _lastAppliedUtc = DateTime.UtcNow;
                LocalImageCopied?.Invoke(png);
                return;
            }
        }

        if (IsClipboardFormatAvailable(CF_UNICODETEXT))
        {
            var text = ReadUnicodeText();
            if (!string.IsNullOrEmpty(text) && Encoding.UTF8.GetByteCount(text) <= MaxBytes)
            {
                var hash = HashUtf8(text);
                if (hash == _lastAppliedHash && (DateTime.UtcNow - _lastAppliedUtc) < EchoSuppressWindow) return;
                _lastAppliedHash = hash;
                _lastAppliedUtc = DateTime.UtcNow;
                LocalTextCopied?.Invoke(text);
            }
        }
    }

    private byte[]? ReadBestImagePng()
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (!OpenClipboard(_hwnd)) { Thread.Sleep(15); continue; }
            try
            {
                byte[]? pngRaw = _pngFormat != 0 && IsClipboardFormatAvailable(_pngFormat) ? ReadFormatBytes(_pngFormat) : null;
                byte[]? dibRaw = IsClipboardFormatAvailable(CF_DIBV5) ? ReadFormatBytes(CF_DIBV5)
                    : IsClipboardFormatAvailable(CF_DIB) ? ReadFormatBytes(CF_DIB) : null;

                // 与历史清晰度修复一致：同一快照内比较像素面积，保留分辨率更高的一份，同尺寸优先原 PNG
                var (pw, ph) = ReadImageDims(pngRaw);
                var (dw, dh) = ReadDibDims(dibRaw);
                if (pngRaw != null && (long)pw * ph >= (long)dw * dh && pw > 0) return pngRaw;
                if (dibRaw != null) return ConvertDibToPng(dibRaw) ?? pngRaw;
                return pngRaw;
            }
            finally { CloseClipboard(); }
        }
        return null;
    }

    private static (int W, int H) ReadImageDims(byte[]? data)
    {
        if (data == null || data.Length < 24) return (0, 0);
        try
        {
            using var skData = SKData.CreateCopy(data);
            using var codec = SKCodec.Create(skData);
            return codec != null ? (codec.Info.Width, codec.Info.Height) : (0, 0);
        }
        catch { return (0, 0); }
    }

    private static (int W, int H) ReadDibDims(byte[]? dib)
    {
        if (dib == null || dib.Length < 16) return (0, 0);
        var hdr = BitConverter.ToInt32(dib, 0);
        if (hdr < 40 || dib.Length < hdr) return (0, 0);
        return (Math.Abs(BitConverter.ToInt32(dib, 4)), Math.Abs(BitConverter.ToInt32(dib, 8)));
    }

    private static byte[]? ConvertDibToPng(byte[] dib)
    {
        if (dib.Length < 40) return null;
        try
        {
            var headerSize = BitConverter.ToInt32(dib, 0);
            var bpp = BitConverter.ToUInt16(dib, 14);
            var comp = BitConverter.ToUInt32(dib, 16);
            var colors = BitConverter.ToInt32(dib, 32);
            var palette = colors > 0 ? colors : (bpp <= 8 ? 1 << bpp : 0);
            var masks = headerSize == 40 && comp is 3 or 6 ? (comp == 6 ? 16 : 12) : 0;
            var pixelOffset = 14 + headerSize + masks + palette * 4;
            var bmp = new byte[14 + dib.Length];
            bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
            BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
            BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), pixelOffset);
            Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
            using var decoded = SKBitmap.Decode(bmp);
            if (decoded == null) return null;
            using var img = SKImage.FromBitmap(decoded);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
            return encoded?.ToArray();
        }
        catch { return null; }
    }

    private string? ReadUnicodeText()
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (!OpenClipboard(_hwnd)) { Thread.Sleep(15); continue; }
            try
            {
                var handle = GetClipboardData(CF_UNICODETEXT);
                if (handle == IntPtr.Zero) return null;
                var ptr = GlobalLock(handle);
                if (ptr == IntPtr.Zero) return null;
                try { return Marshal.PtrToStringUni(ptr); }
                finally { GlobalUnlock(handle); }
            }
            finally { CloseClipboard(); }
        }
        return null;
    }

    private bool SetUnicodeText(string text)
    {
        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (!OpenClipboard(_hwnd)) { Thread.Sleep(20); continue; }
            var mem = AllocGlobal(bytes);
            try
            {
                if (mem == IntPtr.Zero) return false;
                EmptyClipboard();
                if (SetClipboardData(CF_UNICODETEXT, mem) != IntPtr.Zero) { mem = IntPtr.Zero; return true; }
                return false;
            }
            finally
            {
                if (mem != IntPtr.Zero) GlobalFree(mem);
                CloseClipboard();
                _ownSequence = GetClipboardSequenceNumber();
            }
        }
        return false;
    }

    private bool SetImageFormats(ClipboardImageData image)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (!OpenClipboard(_hwnd)) { Thread.Sleep(20); continue; }
            var dib = AllocGlobal(image.Dib);
            var png = _pngFormat != 0 ? AllocGlobal(image.Png) : IntPtr.Zero;
            try
            {
                EmptyClipboard();
                var ok = false;
                if (dib != IntPtr.Zero && SetClipboardData(CF_DIB, dib) != IntPtr.Zero) { dib = IntPtr.Zero; ok = true; }
                if (png != IntPtr.Zero && _pngFormat != 0 && SetClipboardData(_pngFormat, png) != IntPtr.Zero) { png = IntPtr.Zero; ok = true; }
                return ok;
            }
            finally
            {
                if (dib != IntPtr.Zero) GlobalFree(dib);
                if (png != IntPtr.Zero) GlobalFree(png);
                CloseClipboard();
                _ownSequence = GetClipboardSequenceNumber();
            }
        }
        return false;
    }

    private byte[]? ReadFormatBytes(uint format)
    {
        var h = GetClipboardData(format);
        if (h == IntPtr.Zero) return null;
        var size = (int)GlobalSize(h);
        if (size <= 0 || size > MaxBytes) return null;
        var ptr = GlobalLock(h);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            var data = new byte[size];
            Marshal.Copy(ptr, data, 0, size);
            return data;
        }
        finally { GlobalUnlock(h); }
    }

    private static IntPtr AllocGlobal(byte[] data)
    {
        var h = GlobalAlloc(0x0002, (UIntPtr)data.Length);
        if (h == IntPtr.Zero) return IntPtr.Zero;
        var p = GlobalLock(h);
        if (p == IntPtr.Zero) { GlobalFree(h); return IntPtr.Zero; }
        try { Marshal.Copy(data, 0, p, data.Length); return h; }
        finally { GlobalUnlock(h); }
    }

    private Task<T> OnWindowThread<T>(Func<T> action)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            try { done.TrySetResult(action()); }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        if (_hwnd == IntPtr.Zero || !PostMessage(_hwnd, WM_RUN_CLIP, IntPtr.Zero, IntPtr.Zero))
            done.TrySetResult(default!);
        return done.Task;
    }

    private static string HashUtf8(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public void Dispose()
    {
        _enabled = false;
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_CLOSE_CLIP, IntPtr.Zero, IntPtr.Zero);
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WNDCLASSEX { public uint cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra; public int cbWndExtra; public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor; public IntPtr hbrBackground; public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool UnregisterClass(string className, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr info);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
}
