using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MoonlightHub.Core;

/// <summary>
/// Windows 原生零延迟键鼠采集器（Raw Input + 低级钩子双层协作）：
/// - 鼠标移动走 Raw Input (WM_INPUT / RIM_TYPEMOUSE) 直接读取硬件相对位移 (lLastX, lLastY)，支持 1000Hz+ 回报率且在屏幕边缘绝不卡死；
/// - WH_MOUSE_LL / WH_KEYBOARD_LL 回调零锁、零堆分配、零网络 I/O，远端接管时纳秒级直接拦截；
/// - 直接读取 Sunshine 触摸路由共享内存与 MI_WP_SIGNATURE 实现原生平板触摸隔离，并支持 F24 一键拉回；
/// - 运行期间自动开启 timeBeginPeriod(1) 将系统调度粒度压低至 1ms。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsInputHook : IDisposable
{
    public static readonly UIntPtr InjectedTag = new(0x4D485542); // "MHUB"
    private const string WindowClassName = "MoonlightHubRawMouseWindow";
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const uint WM_XBUTTONUP = 0x020C;
    private const uint WM_MOUSEHWHEEL = 0x020E;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const ushort VK_F24 = 0x87;
    private const ulong PointerSignatureMask = 0xFFFFFF00UL;
    private const ulong PointerSignature = 0xFF515700UL;
    private const ulong TouchFlag = 0x80UL;

    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIM_TYPEMOUSE = 0;
    private const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;
    private const uint PM_REMOVE = 0x0001;
    private static readonly int RawHeaderSize = Marshal.SizeOf<RAWINPUTHEADER>();

    /// <summary>标记本进程唯一的鼠标 Raw Input 目标窗口是否正由原生 KVM 持有，防止 TabletCursorStreamer 覆写抢占。</summary>
    internal static volatile bool IsRawInputOwner;
    /// <summary>鼠标处于本机（未控对端）时，每次收到 Raw Input 鼠标包触发一次轻量回调，供平板硬件光标零争用复用。</summary>
    internal static Action? RawMouseLocalTick;
    /// <summary>原生 KVM 获取或释放鼠标 Raw Input 归属权时通知平板光标通道。</summary>
    internal static Action<bool>? RawInputOwnerChanged;
    /// <summary>低级鼠标钩子确认本次移动留在本机后触发一次零阻塞通知（传入 win32k 已提交的物理坐标 info.pt）。</summary>
    internal static Action<int, int>? LocalMouseMoved;

    private readonly Func<bool> _isControllingRemote;
    private readonly Func<int, int, int, int, bool> _onLocalEdgeCheck;
    private readonly Action<int, int> _onRawMouseDelta;
    private readonly Func<KvmMouseButtons, bool, bool> _onMouseButton;
    private readonly Func<short, short, bool> _onMouseWheel;
    private readonly Func<KvmKeyPacket, bool> _onKey;
    private readonly Action _onForceReturn;
    private readonly Func<bool> _touchIsolationEnabled;

    private static int _classSeq;

    private Thread? _thread;
    private Thread? _rawThread;
    private uint _threadId;
    private uint _rawThreadId;
    private IntPtr _hwnd;
    private string? _windowClassName;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private WndProc? _wndProc;
    private LowLevelProc? _mouseProc;
    private LowLevelProc? _keyboardProc;
    private MemoryMappedFile? _touchRouteMap;
    private MemoryMappedViewAccessor? _touchRouteView;
    private readonly byte[] _rawBuf = new byte[128];
    private volatile bool _rawInputRegistered;
    private long _lastRawInputTick;
    private int _missedRawMoves;
    private bool _hasParkPos;
    private int _parkX;
    private int _parkY;
    private bool _timerBoosted;
    private volatile bool _disposed;

    /// <param name="isControllingRemote">当前是否正由远端电脑接管光标。</param>
    /// <param name="onLocalEdgeCheck">本机模式下检测光标触边穿屏；返回 true 表示立即切往对端并拦截本帧。</param>
    /// <param name="onRawMouseDelta">远端控制模式下接收 Raw Input 硬件相对位移 (dx, dy)。</param>
    /// <param name="onMouseButton">返回 true 表示拦截本机鼠标按键并转发到对端。</param>
    /// <param name="onMouseWheel">返回 true 表示拦截本机滚轮并转发到对端。</param>
    /// <param name="onKey">返回 true 表示拦截本机键盘按键并转发到对端。</param>
    /// <param name="onForceReturn">收到 F24 拉回热键时回调。</param>
    /// <param name="touchIsolationEnabled">是否启用原生平板触摸隔离。</param>
    public WindowsInputHook(
        Func<bool> isControllingRemote,
        Func<int, int, int, int, bool> onLocalEdgeCheck,
        Action<int, int> onRawMouseDelta,
        Func<KvmMouseButtons, bool, bool> onMouseButton,
        Func<short, short, bool> onMouseWheel,
        Func<KvmKeyPacket, bool> onKey,
        Action onForceReturn,
        Func<bool> touchIsolationEnabled)
    {
        _isControllingRemote = isControllingRemote;
        _onLocalEdgeCheck = onLocalEdgeCheck;
        _onRawMouseDelta = onRawMouseDelta;
        _onMouseButton = onMouseButton;
        _onMouseWheel = onMouseWheel;
        _onKey = onKey;
        _onForceReturn = onForceReturn;
        _touchIsolationEnabled = touchIsolationEnabled;
    }

    public bool Running => _thread is { IsAlive: true } && _mouseHook != IntPtr.Zero && _keyboardHook != IntPtr.Zero;

    public void Start()
    {
        if (_thread != null) return;
        using var rawReady = new ManualResetEventSlim();
        using var hookReady = new ManualResetEventSlim();
        // Raw Input 独占独立 Highest 线程 + 批量排空 WM_INPUT，彻底与 WH_MOUSE_LL/WH_KEYBOARD_LL 隔离，
        // 避免 1000Hz+ 鼠标高速滑动时低级钩子抢占或单包分发导致内核 Raw Input 队列溢出丢位移。
        _rawThread = new Thread(() => RunRawInputLoop(rawReady))
        {
            IsBackground = true,
            Name = "NativeKvmRawMouse",
            Priority = ThreadPriority.Highest
        };
        _rawThread.SetApartmentState(ApartmentState.STA);
        _rawThread.Start();
        rawReady.Wait(TimeSpan.FromSeconds(3));

        _thread = new Thread(() => RunHookLoop(hookReady))
        {
            IsBackground = true,
            Name = "NativeKvmHook",
            Priority = ThreadPriority.Highest
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        hookReady.Wait(TimeSpan.FromSeconds(3));
    }

    public static void SetCursorPosition(int x, int y) => SetCursorPos(x, y);

    private void RunRawInputLoop(ManualResetEventSlim ready)
    {
        _rawThreadId = GetCurrentThreadId();
        var module = GetModuleHandle(null);
        try
        {
            try
            {
                RegisterRawMouseWindow(module);
            }
            finally
            {
                ready.Set();
            }

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_INPUT)
                {
                    DrainRawInputBatch(msg);
                    continue;
                }
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (_rawInputRegistered)
            {
                var removeRid = new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x02, dwFlags = RIDEV_REMOVE, hwndTarget = IntPtr.Zero };
                RegisterRawInputDevices([removeRid], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
                _rawInputRegistered = false;
            }
            if (IsRawInputOwner)
            {
                IsRawInputOwner = false;
                try { RawInputOwnerChanged?.Invoke(false); } catch { }
            }
            if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
            if (_windowClassName != null) { UnregisterClass(_windowClassName, module); _windowClassName = null; }
            GC.KeepAlive(_wndProc);
        }
    }

    private void RunHookLoop(ManualResetEventSlim ready)
    {
        _threadId = GetCurrentThreadId();
        TryOpenTouchRoute();
        if (TimeBeginPeriod(1) == 0) _timerBoosted = true;
        var module = GetModuleHandle(null);
        try
        {
            try
            {
                _mouseProc = MouseHookCallback;
                _keyboardProc = KeyboardHookCallback;
                _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
                _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
                if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
                    Log.Warn($"原生 KVM 钩子安装不完整: mouse={_mouseHook != IntPtr.Zero}, kbd={_keyboardHook != IntPtr.Zero}");
            }
            finally
            {
                ready.Set();
            }

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            GC.KeepAlive(_mouseProc);
            GC.KeepAlive(_keyboardProc);
            _touchRouteView?.Dispose();
            _touchRouteMap?.Dispose();
            if (_timerBoosted) { TimeEndPeriod(1); _timerBoosted = false; }
        }
    }

    private void RegisterRawMouseWindow(IntPtr module)
    {
        try
        {
            _wndProc = RawWindowProc;
            var className = $"{WindowClassName}_{Interlocked.Increment(ref _classSeq)}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = module,
                lpszClassName = className
            };
            if (RegisterClassEx(ref wc) == 0)
            {
                Log.Warn($"原生 KVM: 注册 Raw Input 窗口类失败（Win32 {Marshal.GetLastWin32Error()}）");
                return;
            }
            _windowClassName = className;
            _hwnd = CreateWindowEx(0, className, "Moonlight Hub RawMouse", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, module, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;
            var rid = new RAWINPUTDEVICE
            {
                usUsagePage = 0x01, // Generic Desktop Controls
                usUsage = 0x02,     // Mouse
                dwFlags = RIDEV_INPUTSINK,
                hwndTarget = _hwnd
            };
            if (RegisterRawInputDevices([rid], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
            {
                _rawInputRegistered = true;
                IsRawInputOwner = true;
                try { RawInputOwnerChanged?.Invoke(true); } catch { }
            }
            else
            {
                Log.Warn($"原生 KVM: 注册 Raw Input 鼠标失败（Win32 {Marshal.GetLastWin32Error()}）");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("原生 KVM: 创建 Raw Input 窗口异常: " + ex.Message);
        }
    }

    private void DrainRawInputBatch(MSG first)
    {
        var remoteDx = 0;
        var remoteDy = 0;
        var hasLocal = false;
        ConsumeSingleRawMessage(first, ref remoteDx, ref remoteDy, ref hasLocal);

        // 连续排空队列中全部已积压的 WM_INPUT，消除 1000Hz+ 回报率下逐条 DispatchMessage 造成的队列丢包
        var hwnd = _hwnd;
        if (hwnd != IntPtr.Zero)
        {
            while (!_disposed && PeekMessage(out var extra, hwnd, WM_INPUT, WM_INPUT, PM_REMOVE))
                ConsumeSingleRawMessage(extra, ref remoteDx, ref remoteDy, ref hasLocal);
        }

        if (remoteDx != 0 || remoteDy != 0)
        {
            Volatile.Write(ref _lastRawInputTick, Environment.TickCount64);
            Volatile.Write(ref _missedRawMoves, 0);
            _onRawMouseDelta(remoteDx, remoteDy);
        }
        else if (hasLocal)
        {
            RawMouseLocalTick?.Invoke();
        }
    }

    private void ConsumeSingleRawMessage(in MSG msg, ref int remoteDx, ref int remoteDy, ref bool hasLocal)
    {
        if (!_disposed)
        {
            if (_isControllingRemote())
            {
                var size = (uint)_rawBuf.Length;
                var copied = GetRawInputData(msg.lParam, RID_INPUT, _rawBuf, ref size, (uint)RawHeaderSize);
                if (copied != uint.MaxValue && copied >= (uint)(RawHeaderSize + 20) && BitConverter.ToUInt32(_rawBuf, 0) == RIM_TYPEMOUSE)
                {
                    var usFlags = BitConverter.ToUInt16(_rawBuf, RawHeaderSize);
                    // 仅采集相对鼠标位移（自动跳过触摸屏/绝对指针注入）
                    if ((usFlags & MOUSE_MOVE_ABSOLUTE) == 0)
                    {
                        remoteDx += BitConverter.ToInt32(_rawBuf, RawHeaderSize + 12);
                        remoteDy += BitConverter.ToInt32(_rawBuf, RawHeaderSize + 16);
                    }
                }
            }
            else
            {
                hasLocal = true;
            }
        }
        DefWindowProc(msg.hwnd, msg.message, msg.wParam, msg.lParam);
    }

    private IntPtr RawWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_INPUT && !_disposed)
        {
            var dx = 0;
            var dy = 0;
            var local = false;
            ConsumeSingleRawMessage(new MSG { hwnd = hwnd, message = msg, wParam = wParam, lParam = lParam }, ref dx, ref dy, ref local);
            if (dx != 0 || dy != 0)
            {
                Volatile.Write(ref _lastRawInputTick, Environment.TickCount64);
                Volatile.Write(ref _missedRawMoves, 0);
                _onRawMouseDelta(dx, dy);
            }
            else if (local)
            {
                RawMouseLocalTick?.Invoke();
            }
            return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if (info.dwExtraInfo == InjectedTag)
                return CallNextHookEx(_mouseHook, nCode, wParam, lParam);

            // 原生平板触摸隔离：平板经 Sunshine 注入的触摸事件直接放行给本机，不触发跨电脑
            if (_touchIsolationEnabled() && IsTouchSynthesized(info.dwExtraInfo))
                return CallNextHookEx(_mouseHook, nCode, wParam, lParam);

            var msg = (uint)wParam;
            if (msg == WM_MOUSEMOVE)
            {
                if (_isControllingRemote())
                {
                    // 兜底防卡死：仅在 Raw Input 未就绪、失去归属权，或连续超过 12 次低级钩子移动且 >150ms 无 Raw Input 时才接管，
                    // 避免用户正常停顿后再移动时触发双倍位移抖动。
                    var rawMissing = !_rawInputRegistered || !IsRawInputOwner;
                    if (!rawMissing && Interlocked.Increment(ref _missedRawMoves) > 12
                        && (Environment.TickCount64 - Volatile.Read(ref _lastRawInputTick)) > 150)
                        rawMissing = true;

                    if (rawMissing)
                    {
                        if (_hasParkPos)
                        {
                            var fdx = info.pt.X - _parkX;
                            var fdy = info.pt.Y - _parkY;
                            if (fdx != 0 || fdy != 0) _onRawMouseDelta(fdx, fdy);
                        }
                        else if (GetCursorPos(out var curPt))
                        {
                            _parkX = curPt.X;
                            _parkY = curPt.Y;
                            _hasParkPos = true;
                        }
                    }
                    return new IntPtr(1);
                }
                _hasParkPos = false;
                var hasOld = GetCursorPos(out var oldPt);
                var oldX = hasOld ? oldPt.X : info.pt.X;
                var oldY = hasOld ? oldPt.Y : info.pt.Y;
                if (_onLocalEdgeCheck(oldX, oldY, info.pt.X, info.pt.Y))
                {
                    _parkX = oldX;
                    _parkY = oldY;
                    _hasParkPos = true;
                    Volatile.Write(ref _lastRawInputTick, Environment.TickCount64);
                    Volatile.Write(ref _missedRawMoves, 0);
                    return new IntPtr(1);
                }
                LocalMouseMoved?.Invoke(info.pt.X, info.pt.Y);
                return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }

            var suppress = msg switch
            {
                WM_LBUTTONDOWN => _onMouseButton(KvmMouseButtons.Left, true),
                WM_LBUTTONUP => _onMouseButton(KvmMouseButtons.Left, false),
                WM_RBUTTONDOWN => _onMouseButton(KvmMouseButtons.Right, true),
                WM_RBUTTONUP => _onMouseButton(KvmMouseButtons.Right, false),
                WM_MBUTTONDOWN => _onMouseButton(KvmMouseButtons.Middle, true),
                WM_MBUTTONUP => _onMouseButton(KvmMouseButtons.Middle, false),
                WM_XBUTTONDOWN => _onMouseButton(HighWord(info.mouseData) == 1 ? KvmMouseButtons.X1 : KvmMouseButtons.X2, true),
                WM_XBUTTONUP => _onMouseButton(HighWord(info.mouseData) == 1 ? KvmMouseButtons.X1 : KvmMouseButtons.X2, false),
                WM_MOUSEWHEEL => _onMouseWheel(0, unchecked((short)HighWord(info.mouseData))),
                WM_MOUSEHWHEEL => _onMouseWheel(unchecked((short)HighWord(info.mouseData)), 0),
                _ => false
            };
            if (suppress) return new IntPtr(1);
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (info.dwExtraInfo == InjectedTag)
                return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);

            var msg = (uint)wParam;
            var down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            var up = msg is WM_KEYUP or WM_SYSKEYUP;
            if (down || up)
            {
                var vk = (ushort)info.vkCode;
                if (vk == VK_F24 && down)
                {
                    _onForceReturn();
                    return new IntPtr(1);
                }
                var packet = new KvmKeyPacket(vk, (ushort)info.scanCode, (info.flags & 0x01) != 0, down);
                if (_onKey(packet)) return new IntPtr(1);
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private bool IsTouchSynthesized(UIntPtr extraInfo)
    {
        var raw = extraInfo.ToUInt64();
        if ((raw & PointerSignatureMask) == PointerSignature && (raw & TouchFlag) != 0)
            return true;
        if (_touchRouteView != null)
        {
            try
            {
                var version = _touchRouteView.ReadUInt32(0);
                var tick = _touchRouteView.ReadInt64(16);
                if (version == 1 && tick > 0)
                {
                    var now = Environment.TickCount64;
                    if (now >= tick && now - tick <= 120) return true;
                }
            }
            catch { }
        }
        return false;
    }

    private void TryOpenTouchRoute()
    {
        try
        {
            _touchRouteMap = MemoryMappedFile.OpenExisting(@"Local\MoonlightTouchInjection.Route", MemoryMappedFileRights.Read);
            _touchRouteView = _touchRouteMap.CreateViewAccessor(0, 32, MemoryMappedFileAccess.Read);
        }
        catch { }
    }

    private static ushort HighWord(uint value) => (ushort)((value >> 16) & 0xFFFF);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (_rawThreadId != 0) PostThreadMessage(_rawThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try { _thread?.Join(1500); } catch { }
        try { _rawThread?.Join(1500); } catch { }
        _thread = null;
        _rawThread = null;
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra; public int cbWndExtra;
        public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor; public IntPtr hbrBackground;
        public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort usUsagePage; public ushort usUsage; public uint dwFlags; public IntPtr hwndTarget; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTHEADER { public uint dwType; public uint dwSize; public IntPtr hDevice; public IntPtr wParam; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public UIntPtr dwExtraInfo; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool UnregisterClass(string className, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, byte[] pData, ref uint pcbSize, uint cbSizeHeader);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max, uint removeMsg);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint uPeriod);
}
