using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace MoonlightHub.Core;

/// <summary>顶层窗口资格筛选快照（纯数据结构，便于无 Win32 单元测试）。</summary>
internal readonly record struct ShowDesktopWindowCandidate(
    IntPtr Hwnd,
    IntPtr Monitor,
    uint ProcessId,
    bool IsVisible,
    bool IsMinimized,
    bool HasOwner,
    bool IsShellOrDesktop,
    long ExStyle,
    string ClassName,
    int Width,
    int Height,
    bool IsCloaked);

/// <summary>单屏显示桌面窗口筛选规则（纯逻辑，零 P/Invoke）。</summary>
internal static class PerMonitorShowDesktopFilter
{
    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_APPWINDOW = 0x00040000L;
    public const long WS_EX_NOACTIVATE = 0x08000000L;

    private static readonly HashSet<string> SkippedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "DV2ControlHost",
        "TaskListThumbnailWnd",
        "TopLevelWindowForOverflowXamlIsland",
        "XamlExplorerHostIslandWindow",
        "Windows.UI.Core.CoreWindow",
        "MsgrIMEWindowClass",
        "SysShadow",
        "IME",
        "Default IME"
    };

    /// <summary>判断候选窗口是否应参与指定显示器的单屏最小化。</summary>
    /// <param name="candidate">顶层窗口属性快照。</param>
    /// <param name="targetMonitor">光标所在显示器句柄。</param>
    /// <param name="currentProcessId">MoonlightHub 自身进程 ID（跳过自有窗口）。</param>
    public static bool IsEligible(ShowDesktopWindowCandidate candidate, IntPtr targetMonitor, uint currentProcessId)
    {
        if (candidate.Hwnd == IntPtr.Zero || targetMonitor == IntPtr.Zero) return false;
        if (candidate.Monitor != targetMonitor) return false;
        if (candidate.ProcessId == currentProcessId) return false;
        if (candidate.IsShellOrDesktop) return false;
        if (!candidate.IsVisible || candidate.IsMinimized || candidate.IsCloaked) return false;
        if (candidate.Width <= 0 || candidate.Height <= 0) return false;
        if (!string.IsNullOrEmpty(candidate.ClassName) && SkippedClasses.Contains(candidate.ClassName)) return false;

        if ((candidate.ExStyle & WS_EX_TOOLWINDOW) != 0) return false;

        var isExplicitAppWindow = (candidate.ExStyle & WS_EX_APPWINDOW) != 0;
        if ((candidate.ExStyle & WS_EX_NOACTIVATE) != 0 && !isExplicitAppWindow) return false;
        if (candidate.HasOwner && !isExplicitAppWindow) return false;

        return true;
    }
}

/// <summary>单次单屏显示桌面切换动作。</summary>
internal enum ShowDesktopToggleKind
{
    None,
    Minimize,
    Restore
}

internal readonly record struct ShowDesktopToggleAction(ShowDesktopToggleKind Kind, IReadOnlyList<IntPtr> Windows);

/// <summary>
/// 按显示器独立维护 Win+D 切换状态（纯内存无 P/Invoke）：
/// - 若目标显示器存在任意可见且符合条件的未最小化窗口，则重置旧记录并执行最小化（按 Z 序从顶到底记录）；
/// - 否则若该显示器仍有上次最小化的存活且仍最小化的窗口，则按 Z 序从底到顶恢复并清空记录；
/// - 不同显示器的状态完全隔离，互不影响，并自动丢弃已关闭/失效的 HWND。
/// </summary>
internal sealed class PerMonitorShowDesktopState
{
    private readonly Dictionary<string, List<IntPtr>> _minimizedByMonitor = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>计算本次在指定显示器上的切换动作。</summary>
    /// <param name="monitorKey">显示器标识（优先 GDI 设备名）。</param>
    /// <param name="eligibleTopToBottom">当前该显示器上符合条件的未最小化窗口（按 Z 序从顶到底）。</param>
    /// <param name="canRestore">判断历史 HWND 是否仍存活且处于最小化状态。</param>
    public ShowDesktopToggleAction Decide(
        string monitorKey,
        IReadOnlyList<IntPtr> eligibleTopToBottom,
        Func<IntPtr, bool> canRestore)
    {
        if (eligibleTopToBottom.Count > 0)
        {
            var snapshot = new List<IntPtr>(eligibleTopToBottom.Count);
            foreach (var hwnd in eligibleTopToBottom)
            {
                if (hwnd != IntPtr.Zero && !snapshot.Contains(hwnd)) snapshot.Add(hwnd);
            }
            if (snapshot.Count == 0) return new(ShowDesktopToggleKind.None, []);
            _minimizedByMonitor[monitorKey] = snapshot;
            return new(ShowDesktopToggleKind.Minimize, snapshot);
        }

        if (!_minimizedByMonitor.TryGetValue(monitorKey, out var stored) || stored.Count == 0)
            return new(ShowDesktopToggleKind.None, []);

        _minimizedByMonitor.Remove(monitorKey);
        var toRestore = new List<IntPtr>(stored.Count);
        // 逆序恢复（先底后顶），使此前最上层的窗口恢复后仍位于最前
        for (var i = stored.Count - 1; i >= 0; i--)
        {
            var hwnd = stored[i];
            if (hwnd != IntPtr.Zero && canRestore(hwnd)) toRestore.Add(hwnd);
        }
        return toRestore.Count > 0
            ? new(ShowDesktopToggleKind.Restore, toRestore)
            : new(ShowDesktopToggleKind.None, []);
    }

    public int TrackedMonitorCount => _minimizedByMonitor.Count;

    public void Clear() => _minimizedByMonitor.Clear();
}

/// <summary>单屏 Win+D 键盘钩子判定结果。</summary>
internal enum WinDKeyAction
{
    PassThrough,
    Swallow,
    SwallowAndToggle
}

/// <summary>Win+D 按键去重与吞键配对状态机（纯内存无 P/Invoke）。</summary>
internal sealed class PerMonitorShowDesktopKeyState
{
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;
    private const ushort VK_D = 0x44;

    private bool _dSwallowed;

    /// <summary>处理一条非注入、本地聚焦状态下的键盘事件。</summary>
    /// <param name="vk">虚拟键码。</param>
    /// <param name="down">按下为 true，松开为 false。</param>
    /// <param name="winDown">当前任意 Win 键（左/右）是否处于按下状态。</param>
    /// <param name="otherModifierDown">当前 Ctrl/Alt/Shift 是否处于按下状态。</param>
    /// <param name="onRemotePeer">当前键鼠是否位于对端电脑（为 true 时无条件放行）。</param>
    public WinDKeyAction ProcessKey(ushort vk, bool down, bool winDown, bool otherModifierDown, bool onRemotePeer)
    {
        if (onRemotePeer)
        {
            _dSwallowed = false;
            return WinDKeyAction.PassThrough;
        }

        // 全新的 Win 按下时清除可能因 UAC/锁屏丢失 key-up 而残留的标志
        if (vk is VK_LWIN or VK_RWIN && down && !winDown)
        {
            _dSwallowed = false;
            return WinDKeyAction.PassThrough;
        }

        if (vk != VK_D) return WinDKeyAction.PassThrough;

        if (!down)
        {
            if (!_dSwallowed) return WinDKeyAction.PassThrough;
            _dSwallowed = false;
            return WinDKeyAction.Swallow;
        }

        if (winDown && !otherModifierDown)
        {
            if (_dSwallowed) return WinDKeyAction.Swallow; // 自动连发：继续吞掉，避免反复切换
            _dSwallowed = true;
            return WinDKeyAction.SwallowAndToggle;
        }

        _dSwallowed = false;
        return WinDKeyAction.PassThrough;
    }

    public void Reset() => _dSwallowed = false;
}

/// <summary>
/// 单屏 Win+D（Windows）：
/// - 通过低级键盘钩子（WH_KEYBOARD_LL）仅拦截裸 Win+D（兼容左/右 Win，放行 Win+Ctrl/Alt/Shift+D）；
/// - 吞掉 D 前立即注入带自有 dwExtraInfo 标记的 0xE8 菜单掩码，阻止松开 Win 时弹出开始菜单；
/// - 键鼠处于对端电脑（原生 KVM 或兼容 Deskflow）时直接放行，绝不干扰跨机转发；
/// - 窗口枚举与非阻塞最小化/恢复（ShowWindowAsync）全部放在独立后台线程，钩子回调零阻塞。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PerMonitorShowDesktop : IDisposable
{
    public static readonly UIntPtr MaskTag = new(0x4D485744); // "MHWD"

    private const int WH_KEYBOARD_LL = 13;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint PM_NOREMOVE = 0x0000;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const uint LLKHF_INJECTED = 0x10;

    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const int DWMWA_CLOAKED = 14;
    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;
    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    private readonly Func<bool> _isOnRemotePeer;
    private readonly uint _currentProcessId;
    private readonly object _lifecycleGate = new();
    private readonly PerMonitorShowDesktopState _state = new();
    private readonly PerMonitorShowDesktopKeyState _keyState = new();
    private readonly ConcurrentQueue<POINT> _pendingPoints = new();
    private readonly AutoResetEvent _wake = new(false);

    private Thread? _hookThread;
    private Thread? _workerThread;
    private uint _hookThreadId;
    private IntPtr _hook;
    private LowLevelProc? _hookProc;
    private volatile bool _running;
    private volatile bool _stopping;

    /// <param name="isOnRemotePeer">当前键鼠是否正位于对端电脑（复用 Hub 共享判定）。</param>
    public PerMonitorShowDesktop(Func<bool> isOnRemotePeer)
    {
        _isOnRemotePeer = isOnRemotePeer;
        _currentProcessId = (uint)Environment.ProcessId;
    }

    public bool IsRunning => _running && _hook != IntPtr.Zero;

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_running) return;
            _stopping = false;
            _keyState.Reset();
            while (_pendingPoints.TryDequeue(out _)) { }

            _workerThread = new Thread(RunWorkerLoop)
            {
                IsBackground = true,
                Name = "PerMonitorShowDesktopWorker"
            };
            _workerThread.Start();

            using var ready = new ManualResetEventSlim();
            _hookThread = new Thread(() => RunHookLoop(ready))
            {
                IsBackground = true,
                Name = "PerMonitorShowDesktopHook",
                Priority = ThreadPriority.AboveNormal
            };
            _hookThread.Start();
            ready.Wait(TimeSpan.FromSeconds(3));

            if (_hook != IntPtr.Zero)
            {
                _running = true;
                Log.Info("单屏显示桌面 (Win+D) 已启用");
            }
            else
            {
                StopLocked(logStopped: false);
                Log.Warn("单屏显示桌面 (Win+D) 启动失败：低级键盘钩子安装失败");
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            if (!_running && _hookThread == null && _workerThread == null) return;
            StopLocked(logStopped: true);
        }
    }

    private void StopLocked(bool logStopped)
    {
        _stopping = true;
        _running = false;
        _wake.Set();
        if (_hookThreadId != 0) PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try { _hookThread?.Join(1500); } catch { }
        try { _workerThread?.Join(1500); } catch { }
        _hookThread = null;
        _workerThread = null;
        _hookThreadId = 0;
        _hook = IntPtr.Zero;
        _state.Clear();
        _keyState.Reset();
        while (_pendingPoints.TryDequeue(out _)) { }
        if (logStopped) Log.Info("单屏显示桌面 (Win+D) 已停用");
    }

    public void Dispose() => Stop();

    private void RunHookLoop(ManualResetEventSlim ready)
    {
        _hookThreadId = GetCurrentThreadId();
        var module = GetModuleHandle(null);
        try
        {
            try
            {
                // 提前创建线程消息队列，避免 Stop() 在 GetMessage 首次调用前发送 WM_QUIT 丢失
                PeekMessage(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE);
                _hookProc = KeyboardHookCallback;
                _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, module, 0);
            }
            finally
            {
                ready.Set();
            }

            if (_hook == IntPtr.Zero) return;

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
            GC.KeepAlive(_hookProc);
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_stopping)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (info.dwExtraInfo == MaskTag || (info.flags & LLKHF_INJECTED) != 0)
                return CallNextHookEx(_hook, nCode, wParam, lParam);

            var msg = (uint)wParam;
            var down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            var up = msg is WM_KEYUP or WM_SYSKEYUP;
            if (down || up)
            {
                var onRemote = _isOnRemotePeer();
                if (onRemote)
                {
                    _keyState.Reset();
                    return CallNextHookEx(_hook, nCode, wParam, lParam);
                }

                var vk = (ushort)info.vkCode;
                var winDown = IsKeyDown(VK_LWIN) || IsKeyDown(VK_RWIN);
                var otherMod = IsKeyDown(VK_CONTROL) || IsKeyDown(VK_MENU) || IsKeyDown(VK_SHIFT);
                var action = _keyState.ProcessKey(vk, down, winDown, otherMod, onRemotePeer: false);
                if (action == WinDKeyAction.SwallowAndToggle)
                {
                    SendMenuMaskTap();
                    if (GetCursorPos(out var pt))
                    {
                        _pendingPoints.Enqueue(pt);
                        _wake.Set();
                    }
                    return new IntPtr(1);
                }
                if (action == WinDKeyAction.Swallow)
                    return new IntPtr(1);
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private void RunWorkerLoop()
    {
        while (!_stopping)
        {
            _wake.WaitOne(250);
            while (!_stopping && _pendingPoints.TryDequeue(out var pt))
            {
                try
                {
                    ToggleMonitorAt(pt);
                }
                catch (Exception ex)
                {
                    Log.Warn("单屏显示桌面切换失败: " + ex.Message);
                }
            }
        }
    }

    private void ToggleMonitorAt(POINT pt)
    {
        var hMonitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        if (hMonitor == IntPtr.Zero) return;

        var mi = MONITORINFOEXW.Create();
        var hasInfo = GetMonitorInfoW(hMonitor, ref mi);
        var deviceName = hasInfo && !string.IsNullOrWhiteSpace(mi.szDevice)
            ? mi.szDevice
            : $"0x{hMonitor.ToInt64():X}";
        var boundsText = hasInfo
            ? $"{mi.rcMonitor.Left},{mi.rcMonitor.Top} {mi.rcMonitor.Right - mi.rcMonitor.Left}×{mi.rcMonitor.Bottom - mi.rcMonitor.Top}"
            : "未知范围";

        var eligible = EnumerateEligibleWindows(hMonitor);
        var action = _state.Decide(deviceName, eligible, static hwnd => IsWindow(hwnd) && IsIconic(hwnd));
        if (action.Kind == ShowDesktopToggleKind.Minimize)
        {
            foreach (var hwnd in action.Windows) ShowWindowAsync(hwnd, SW_MINIMIZE);
            Log.Info($"单屏显示桌面: {deviceName} ({boundsText}) 最小化 {action.Windows.Count} 个窗口");
        }
        else if (action.Kind == ShowDesktopToggleKind.Restore)
        {
            foreach (var hwnd in action.Windows) ShowWindowAsync(hwnd, SW_RESTORE);
            Log.Info($"单屏显示桌面: {deviceName} ({boundsText}) 恢复 {action.Windows.Count} 个窗口");
        }
        else
        {
            Log.Info($"单屏显示桌面: {deviceName} ({boundsText}) 无可切换窗口");
        }
    }

    private List<IntPtr> EnumerateEligibleWindows(IntPtr targetMonitor)
    {
        var result = new List<IntPtr>();
        var shellWindow = GetShellWindow();
        var desktopWindow = GetDesktopWindow();
        var classBuf = new StringBuilder(128);

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero || hwnd == shellWindow || hwnd == desktopWindow) return true;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;

            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor != targetMonitor) return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == _currentProcessId) return true;

            classBuf.Clear();
            GetClassNameW(hwnd, classBuf, classBuf.Capacity);

            var hasRect = GetWindowRect(hwnd, out var rect);
            var cloaked = 0;
            var isCloaked = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0;
            var exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64();
            var hasOwner = GetWindow(hwnd, GW_OWNER) != IntPtr.Zero;

            var candidate = new ShowDesktopWindowCandidate(
                hwnd,
                monitor,
                pid,
                IsVisible: true,
                IsMinimized: false,
                HasOwner: hasOwner,
                IsShellOrDesktop: false,
                ExStyle: exStyle,
                ClassName: classBuf.ToString(),
                Width: hasRect ? rect.Right - rect.Left : 0,
                Height: hasRect ? rect.Bottom - rect.Top : 0,
                IsCloaked: isCloaked);

            if (PerMonitorShowDesktopFilter.IsEligible(candidate, targetMonitor, _currentProcessId))
                result.Add(hwnd);

            return true;
        }, IntPtr.Zero);

        return result;
    }

    private static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static void SendMenuMaskTap()
    {
        var inputs = new INPUT[2];
        inputs[0] = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion { ki = new KEYBDINPUT { wVk = KvmRouter.MenuMaskVirtualKey, dwExtraInfo = MaskTag } }
        };
        inputs[1] = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion { ki = new KEYBDINPUT { wVk = KvmRouter.MenuMaskVirtualKey, dwFlags = KEYEVENTF_KEYUP, dwExtraInfo = MaskTag } }
        };
        SendInput(2, inputs, InputSize);
    }

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion u; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public UIntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;

        public static MONITORINFOEXW Create() => new()
        {
            cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>(),
            szDevice = string.Empty
        };
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max, uint removeMsg);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
