using System.Diagnostics;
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
    private readonly INPUT[] _moveAndBtnBuf = new INPUT[2];

    private readonly object _deskStatsGate = new();
    private long _deskCheckCount;
    private long _deskCheckIdleCount;
    private long _deskCheckTotalTicks;
    private long _deskCheckMaxTicks;
    private long _deskCheckOver1Ms;
    private long _lastSlowDeskLogTick;
    private int _suppressedSlowDeskLogs;
    private long _lastDeskErrorLogTick;
    private string? _helperLogDir;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;

    internal readonly record struct DesktopCheckStats(long Count, long IdleCount, double AvgMs, double MaxMs, long Over1Ms);

    public bool SupportsSecureDesktop => _switchInputDesktop;

    /// <summary>设置可选日志目录（供 SYSTEM 注入助手直接记录 EnsureActiveInputDesktop 耗时采样）。</summary>
    internal void SetHelperLogDir(string? logDir) => _helperLogDir = string.IsNullOrWhiteSpace(logDir) ? null : logDir;

    internal DesktopCheckStats ConsumeDesktopCheckStats()
    {
        lock (_deskStatsGate)
        {
            var count = _deskCheckCount;
            var idle = _deskCheckIdleCount;
            var total = _deskCheckTotalTicks;
            var max = _deskCheckMaxTicks;
            var over1 = _deskCheckOver1Ms;
            _deskCheckCount = 0;
            _deskCheckIdleCount = 0;
            _deskCheckTotalTicks = 0;
            _deskCheckMaxTicks = 0;
            _deskCheckOver1Ms = 0;
            if (count == 0) return default;
            var toMs = 1000.0 / Stopwatch.Frequency;
            return new(count, idle, (total / (double)count) * toMs, max * toMs, over1);
        }
    }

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
        // 1000ms 节流复查，避免停顿恢复首帧因 OpenInputDesktop 产生 ~1.8ms 抖动；
        // 若节流窗内切到锁屏/UAC 桌面，SendInput 返回 0 时会立即以 force: true 重试切换（0ms 生效）。
        if (!force && _currentDesktop != IntPtr.Zero && now - _lastDesktopCheckTick < 1000)
            return true;
        _lastDesktopCheckTick = now;
        var swStart = Stopwatch.GetTimestamp();

        var desk = OpenInputDesktop(0, false, DESKTOP_ALL_SWITCH);
        if (desk == IntPtr.Zero) desk = OpenInputDesktop(0, false, MAXIMUM_ALLOWED);
        if (desk == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            LogDesktopFailureThrottled($"OpenInputDesktop 失败 (Win32={err}, force={force}, cur={_currentDesktopName})");
            RecordDesktopCheck(Stopwatch.GetTimestamp() - swStart, idleResumed: false, force, switched: false);
            return false;
        }
        var switched = false;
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
                var prevName = _currentDesktopName;
                if (_currentDesktop != IntPtr.Zero) CloseDesktop(_currentDesktop);
                _currentDesktop = desk;
                _currentDesktopName = name;
                _cachedBoundsTick = 0; // 切换桌面后立即刷新虚拟屏幕边界
                desk = IntPtr.Zero;
                switched = true;
                if (!string.IsNullOrEmpty(prevName) && !string.Equals(prevName, name, StringComparison.OrdinalIgnoreCase))
                    AppendHelperOrHubLog($"活动输入桌面切换: {prevName} → {name}");
                return true;
            }
            var setErr = Marshal.GetLastWin32Error();
            LogDesktopFailureThrottled($"SetThreadDesktop({name}) 失败 (Win32={setErr}, cur={_currentDesktopName})");
            return false;
        }
        finally
        {
            if (desk != IntPtr.Zero) CloseDesktop(desk);
            RecordDesktopCheck(Stopwatch.GetTimestamp() - swStart, idleResumed: false, force, switched);
        }
    }

    private void RecordDesktopCheck(long elapsedTicks, bool idleResumed, bool force, bool switched)
    {
        var elapsedMs = elapsedTicks * 1000.0 / Stopwatch.Frequency;
        var over1Ms = elapsedMs >= 1.0;
        var shouldLog = false;
        var suppressed = 0;
        lock (_deskStatsGate)
        {
            _deskCheckCount++;
            if (idleResumed) _deskCheckIdleCount++;
            _deskCheckTotalTicks += elapsedTicks;
            if (elapsedTicks > _deskCheckMaxTicks) _deskCheckMaxTicks = elapsedTicks;
            if (over1Ms)
            {
                _deskCheckOver1Ms++;
                var now = Environment.TickCount64;
                if (now - _lastSlowDeskLogTick >= 1000)
                {
                    _lastSlowDeskLogTick = now;
                    suppressed = _suppressedSlowDeskLogs;
                    _suppressedSlowDeskLogs = 0;
                    shouldLog = true;
                }
                else
                {
                    _suppressedSlowDeskLogs++;
                }
            }
        }
        if (shouldLog)
        {
            var msg = $"原生键鼠桌面检查耗时: {elapsedMs:0.00}ms (idleResumed={idleResumed}, force={force}, switched={switched}"
                      + (suppressed > 0 ? $", 期间省略={suppressed}" : string.Empty) + ")";
            AppendHelperOrHubLog(msg);
        }
    }

    internal void AppendHelperOrHubLog(string message)
    {
        if (_helperLogDir != null)
        {
            try
            {
                var file = Path.Combine(_helperLogDir, $"hub-{DateTime.Now:yyyyMMdd}.log");
                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [Info] [{Environment.ProcessId}] [KvmHelper] {message}{Environment.NewLine}";
                using var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                var bytes = Encoding.UTF8.GetBytes(line);
                fs.Write(bytes, 0, bytes.Length);
            }
            catch { }
        }
        else
        {
            Log.Info(message);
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

    private void SendInputBatch(INPUT[] inputs)
    {
        if (_switchInputDesktop) EnsureActiveInputDesktop();
        var sent = SendInput((uint)inputs.Length, inputs, InputSize);
        if (sent == 0 && _switchInputDesktop)
        {
            EnsureActiveInputDesktop(force: true);
            SendInput((uint)inputs.Length, inputs, InputSize);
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

    private void LogDesktopFailureThrottled(string message)
    {
        var now = Environment.TickCount64;
        if (now - _lastDeskErrorLogTick < 5000) return;
        _lastDeskErrorLogTick = now;
        AppendHelperOrHubLog(message);
    }

    /// <summary>跨屏进入本机时调用：强制切到当前活动桌面（支持 Winlogon 锁屏）、唤醒休眠显示器并定位光标。</summary>
    public void OnScreenEnter(int x, int y)
    {
        if (_switchInputDesktop) EnsureActiveInputDesktop(force: true);
        // 唤醒可能处于息屏/锁屏休眠状态的显示器，并通过 1px 相对位移激活锁屏光标显示
        try { SetThreadExecutionState(ES_DISPLAY_REQUIRED); } catch { }
        var wakeMove = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT { dx = 1, dy = 0, dwFlags = MOUSEEVENTF_MOVE, dwExtraInfo = WindowsInputHook.InjectedTag }
            }
        };
        SendSingleInput(in wakeMove);
        MoveMouseAbsolute(x, y);
    }

    /// <param name="x">目标虚拟桌面物理像素 X。</param>
    /// <param name="y">目标虚拟桌面物理像素 Y。</param>
    public void MoveMouseAbsolute(int x, int y)
    {
        if (_switchInputDesktop) EnsureActiveInputDesktop();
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

    /// <summary>在单次 SendInput(2) 原子调用中同时完成定位与按键，避免 UDP 移动插队到定位与点击之间。</summary>
    public void MoveAndMouseButton(int x, int y, KvmMouseButtonPacket packet)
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
        if (flags == 0)
        {
            MoveMouseAbsolute(x, y);
            return;
        }
        if (_switchInputDesktop) EnsureActiveInputDesktop();
        var bounds = GetCachedVirtualScreen();
        var nx = bounds.Width <= 1 ? 0 : (int)Math.Round((double)(x - bounds.Left) * 65535.0 / (bounds.Width - 1));
        var ny = bounds.Height <= 1 ? 0 : (int)Math.Round((double)(y - bounds.Top) * 65535.0 / (bounds.Height - 1));
        uint data = packet.Button == KvmMouseButtons.X1 ? 1u : packet.Button == KvmMouseButtons.X2 ? 2u : 0u;
        _moveAndBtnBuf[0] = new INPUT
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
        _moveAndBtnBuf[1] = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    mouseData = data,
                    dwFlags = flags,
                    dwExtraInfo = WindowsInputHook.InjectedTag
                }
            }
        };
        SendInputBatch(_moveAndBtnBuf);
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
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr hDesktop);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseDesktop(IntPtr hDesktop);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, byte[] pvInfo, uint nLength, out uint lpnLengthNeeded);
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint esFlags);
}
