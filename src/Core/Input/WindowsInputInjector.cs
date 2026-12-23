using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace MoonlightHub.Core;

/// <summary>
/// Windows 原生输入注入器（用于原生 KVM 受控端）：
/// 负责把加密通道收到的鼠标绝对坐标、按键、滚轮与键盘事件通过 SendInput 注入本机，
/// 支持在 SYSTEM 助手线程上自动切换活动输入桌面（Default / Winlogon 锁屏与 UAC 安全桌面），
/// 并记录已按下的键，在离屏或断连时自动补发松开，彻底避免卡键与误弹窗口菜单。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsInputInjector : IWindowsInputSink
{
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint DESKTOP_ALL_SWITCH = 0x01FF;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int UOI_NAME = 2;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private readonly bool _switchInputDesktop;
    private readonly object _gate = new();
    private readonly HashSet<(ushort Vk, ushort Scan, bool Extended)> _pressedKeys = [];
    private KvmMouseButtons _pressedButtons;
    private static readonly int InputSize = Marshal.SizeOf<INPUT>();
    private KvmScreenMetrics _cachedBounds;
    private long _cachedBoundsTick;
    private IntPtr _currentDesktop;
    private string _currentDesktopName = string.Empty;
    private readonly byte[] _desktopNameBuf = new byte[256];
    private long _lastDesktopCheckTick;
    private long _lastInputTick;

    public bool SupportsSecureDesktop => _switchInputDesktop;

    public WindowsInputInjector(bool switchInputDesktop = false)
    {
        _switchInputDesktop = switchInputDesktop;
    }

    /// <summary>将当前注入线程附着到系统当前活动输入桌面（支持锁屏 / 密码界面 / UAC Winlogon 桌面）。</summary>
    /// <param name="force">是否跳过节流立即重查。</param>
    public bool EnsureActiveInputDesktop(bool force = false)
    {
        if (!_switchInputDesktop) return false;
        var now = Environment.TickCount64;
        // 连续高速鼠标注入期间降低至 1000ms 复查一次（减少 Win32k 全局桌面锁竞争）；
        // 停顿 >500ms 后首帧或 SendInput 返回 0 时立即强制切换，锁屏/UAC 依然 0ms 生效。
        var idleResumed = _lastInputTick > 0 && now - _lastInputTick > 500;
        if (!force && !idleResumed && _currentDesktop != IntPtr.Zero && now - _lastDesktopCheckTick < 1000)
            return true;
        _lastDesktopCheckTick = now;

        var desk = OpenInputDesktop(0, false, DESKTOP_ALL_SWITCH);
        if (desk == IntPtr.Zero) desk = OpenInputDesktop(0, false, MAXIMUM_ALLOWED);
        if (desk == IntPtr.Zero) return false;
        try
        {
            var name = QueryDesktopName(desk);
            if (_currentDesktop != IntPtr.Zero && !string.IsNullOrEmpty(name)
                && string.Equals(name, _currentDesktopName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (SetThreadDesktop(desk))
            {
                if (_currentDesktop != IntPtr.Zero) CloseDesktop(_currentDesktop);
                _currentDesktop = desk;
                _currentDesktopName = name;
                _cachedBoundsTick = 0; // 切换桌面后立即刷新虚拟屏幕边界
                desk = IntPtr.Zero;
                return true;
            }
            return false;
        }
        finally
        {
            if (desk != IntPtr.Zero) CloseDesktop(desk);
        }
    }

    private void SendSingleInput(in INPUT input)
    {
        if (_switchInputDesktop) EnsureActiveInputDesktop();
        var ok = SendInput(1, in input, InputSize) != 0;
        if (!ok && _switchInputDesktop)
        {
            // 若在节流窗口内刚切到锁屏/UAC 桌面，立即强制切换桌面后重试一次
            EnsureActiveInputDesktop(force: true);
            SendInput(1, in input, InputSize);
        }
        _lastInputTick = Environment.TickCount64;
    }

    private string QueryDesktopName(IntPtr desktop)
    {
        if (!GetUserObjectInformationW(desktop, UOI_NAME, _desktopNameBuf, (uint)_desktopNameBuf.Length, out var needed) || needed < 2)
            return string.Empty;
        var byteLen = (int)Math.Min(needed, (uint)_desktopNameBuf.Length);
        return Encoding.Unicode.GetString(_desktopNameBuf, 0, byteLen).TrimEnd('\0');
    }

    public static KvmScreenMetrics QueryVirtualScreen() => new(
        GetSystemMetrics(SM_XVIRTUALSCREEN),
        GetSystemMetrics(SM_YVIRTUALSCREEN),
        Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)),
        Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN)));

    private KvmScreenMetrics GetCachedVirtualScreen()
    {
        var now = Environment.TickCount64;
        if (_cachedBounds.Width > 0 && now - _cachedBoundsTick < 2000)
            return _cachedBounds;
        _cachedBounds = QueryVirtualScreen();
        _cachedBoundsTick = now;
        return _cachedBounds;
    }

    /// <param name="x">目标虚拟桌面物理像素 X。</param>
    /// <param name="y">目标虚拟桌面物理像素 Y。</param>
    public void MoveMouseAbsolute(int x, int y)
    {
        var bounds = GetCachedVirtualScreen();
        var nx = bounds.Width <= 1 ? 0 : (int)Math.Round((double)(x - bounds.Left) * 65535.0 / (bounds.Width - 1));
        var ny = bounds.Height <= 1 ? 0 : (int)Math.Round((double)(y - bounds.Top) * 65535.0 / (bounds.Height - 1));
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = Math.Clamp(nx, 0, 65535),
                    dy = Math.Clamp(ny, 0, 65535),
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                    dwExtraInfo = WindowsInputHook.InjectedTag
                }
            }
        };
        SendSingleInput(in input);
    }

    /// <param name="packet">鼠标按键与按下/松开状态。</param>
    public void SendMouseButton(KvmMouseButtonPacket packet)
    {
        lock (_gate)
        {
            if (packet.Down) _pressedButtons |= packet.Button;
            else _pressedButtons &= ~packet.Button;
        }
        uint flags = packet.Button switch
        {
            KvmMouseButtons.Left => packet.Down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
            KvmMouseButtons.Right => packet.Down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            KvmMouseButtons.Middle => packet.Down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            KvmMouseButtons.X1 or KvmMouseButtons.X2 => packet.Down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP,
            _ => 0
        };
        if (flags == 0) return;
        uint data = packet.Button == KvmMouseButtons.X1 ? 1u : packet.Button == KvmMouseButtons.X2 ? 2u : 0u;
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT { mouseData = data, dwFlags = flags, dwExtraInfo = WindowsInputHook.InjectedTag }
            }
        };
        SendSingleInput(in input);
    }

    /// <param name="dx">水平滚轮增量。</param>
    /// <param name="dy">垂直滚轮增量。</param>
    public void SendMouseWheel(short dx, short dy)
    {
        if (dy != 0)
        {
            var v = new INPUT
            {
                type = INPUT_MOUSE,
                u = new InputUnion { mi = new MOUSEINPUT { mouseData = unchecked((uint)(int)dy), dwFlags = MOUSEEVENTF_WHEEL, dwExtraInfo = WindowsInputHook.InjectedTag } }
            };
            SendSingleInput(in v);
        }
        if (dx != 0)
        {
            var h = new INPUT
            {
                type = INPUT_MOUSE,
                u = new InputUnion { mi = new MOUSEINPUT { mouseData = unchecked((uint)(int)dx), dwFlags = MOUSEEVENTF_HWHEEL, dwExtraInfo = WindowsInputHook.InjectedTag } }
            };
            SendSingleInput(in h);
        }
    }

    /// <param name="key">键盘按键事件。</param>
    public void SendKey(KvmKeyPacket key)
    {
        lock (_gate)
        {
            var entry = (key.VirtualKey, key.ScanCode, key.Extended);
            if (key.Down) _pressedKeys.Add(entry);
            else _pressedKeys.Remove(entry);
        }
        var flags = (key.Extended ? KEYEVENTF_EXTENDEDKEY : 0u) | (key.Down ? 0u : KEYEVENTF_KEYUP);
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = key.VirtualKey,
                    wScan = key.ScanCode,
                    dwFlags = flags,
                    dwExtraInfo = WindowsInputHook.InjectedTag
                }
            }
        };
        SendSingleInput(in input);
    }

    /// <summary>在离屏或断连时释放所有本端曾注入的键盘键与鼠标键，确保绝不留卡键。</summary>
    public void ReleaseAll()
    {
        List<(ushort Vk, ushort Scan, bool Extended)> keys;
        KvmMouseButtons buttons;
        lock (_gate)
        {
            keys = [.. _pressedKeys];
            _pressedKeys.Clear();
            buttons = _pressedButtons;
            _pressedButtons = KvmMouseButtons.None;
        }
        if (keys.Any(k => k.Vk is 0x12 or 0xA4 or 0xA5 or 0x5B or 0x5C))
        {
            SendKey(new(KvmRouter.MenuMaskVirtualKey, 0, false, true));
            SendKey(new(KvmRouter.MenuMaskVirtualKey, 0, false, false));
        }
        foreach (var k in keys) SendKey(new(k.Vk, k.Scan, k.Extended, false));
        foreach (var b in new[] { KvmMouseButtons.Left, KvmMouseButtons.Right, KvmMouseButtons.Middle, KvmMouseButtons.X1, KvmMouseButtons.X2 })
            if ((buttons & b) != 0) SendMouseButton(new(b, false));
    }

    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion u; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public UIntPtr dwExtraInfo; }

    public void Dispose()
    {
        if (_currentDesktop != IntPtr.Zero)
        {
            CloseDesktop(_currentDesktop);
            _currentDesktop = IntPtr.Zero;
        }
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, in INPUT pInputs, int cbSize);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr hDesktop);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseDesktop(IntPtr hDesktop);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, byte[] pvInfo, uint nLength, out uint lpnLengthNeeded);
}
