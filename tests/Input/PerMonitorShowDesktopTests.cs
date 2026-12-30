using MoonlightHub.Core;

namespace MoonlightHub.Tests;

internal static class PerMonitorShowDesktopTests
{
    /// <summary>注册单屏 Win+D 的纯内存单元测试（零原生调用）。</summary>
    /// <param name="tests">全局测试列表。</param>
    internal static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("单屏 Win+D 仅允许目标显示器的可见未最小化顶层应用窗口", FilterAcceptsNormalAppWindowsOnly));
        tests.Add(("单屏 Win+D 跳过壳/任务栏/桌面与特殊系统窗口类", FilterSkipsShellAndSystemClasses));
        tests.Add(("单屏 Win+D 跳过工具窗、无激活浮层、附属弹窗及自有进程窗口", FilterSkipsToolNoActivateOwnedAndSelf));
        tests.Add(("单屏 Win+D 状态机按显示器独立切换并按逆 Z 序恢复", ToggleStateIsolatesMonitorsAndRestoresReverseZOrder));
        tests.Add(("单屏 Win+D 在用户重开或恢复窗口后重置该屏状态再次最小化", ToggleStateResetsWhenEligibleWindowAppears));
        tests.Add(("单屏 Win+D 恢复时丢弃已关闭或不再最小化的 HWND", ToggleStateDropsDeadOrAlreadyRestoredHwnds));
        tests.Add(("单屏 Win+D 键盘状态机兼容左右 Win、吞连发、配对释放并放行组合键与远端", KeyStateMachineHandlesAllCases));
    }

    private static ShowDesktopWindowCandidate BaseWindow(IntPtr hwnd, IntPtr monitor, uint pid = 1000) => new(
        Hwnd: hwnd,
        Monitor: monitor,
        ProcessId: pid,
        IsVisible: true,
        IsMinimized: false,
        HasOwner: false,
        IsShellOrDesktop: false,
        ExStyle: 0,
        ClassName: "Chrome_WidgetWin_1",
        Width: 1200,
        Height: 800,
        IsCloaked: false);

    private static void FilterAcceptsNormalAppWindowsOnly()
    {
        var m1 = new IntPtr(1);
        var m2 = new IntPtr(2);
        const uint selfPid = 9999;

        Program.Assert(PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(10), m1), m1, selfPid), "普通应用窗口应入选");
        Program.Assert(PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(11), m1) with { ClassName = "ApplicationFrameWindow" }, m1, selfPid), "UWP 应用窗口框架应入选");
        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(12), m2), m1, selfPid), "其他显示器窗口必须跳过");
        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(13), m1) with { IsVisible = false }, m1, selfPid), "不可见窗口必须跳过");
        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(14), m1) with { IsMinimized = true }, m1, selfPid), "已最小化窗口必须跳过");
        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(15), m1) with { IsCloaked = true }, m1, selfPid), "被遮蔽/其他虚拟桌面窗口必须跳过");
        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(16), m1) with { Width = 0 }, m1, selfPid), "零宽窗口必须跳过");
        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(17), m1) with { Height = 0 }, m1, selfPid), "零高窗口必须跳过");
        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(BaseWindow(IntPtr.Zero, m1), m1, selfPid), "空句柄必须跳过");
    }

    private static void FilterSkipsShellAndSystemClasses()
    {
        var m1 = new IntPtr(1);
        const uint selfPid = 9999;
        string[] skipped =
        [
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd",
            "Progman",
            "WorkerW",
            "XamlExplorerHostIslandWindow",
            "Windows.UI.Core.CoreWindow",
            "DV2ControlHost"
        ];
        foreach (var cls in skipped)
        {
            Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(20), m1) with { ClassName = cls }, m1, selfPid),
                $"系统窗口类 {cls} 必须跳过");
        }
        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(BaseWindow(new(21), m1) with { IsShellOrDesktop = true }, m1, selfPid),
            "标记为 Shell/Desktop 的句柄必须跳过");
    }

    private static void FilterSkipsToolNoActivateOwnedAndSelf()
    {
        var m1 = new IntPtr(1);
        const uint selfPid = 9999;

        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(
            BaseWindow(new(30), m1) with { ProcessId = selfPid }, m1, selfPid), "Hub 自身窗口必须跳过");

        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(
            BaseWindow(new(31), m1) with { ExStyle = PerMonitorShowDesktopFilter.WS_EX_TOOLWINDOW }, m1, selfPid), "工具窗必须跳过");

        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(
            BaseWindow(new(32), m1) with { ExStyle = PerMonitorShowDesktopFilter.WS_EX_NOACTIVATE }, m1, selfPid), "无激活浮层必须跳过");

        Program.Assert(PerMonitorShowDesktopFilter.IsEligible(
            BaseWindow(new(33), m1) with { ExStyle = PerMonitorShowDesktopFilter.WS_EX_NOACTIVATE | PerMonitorShowDesktopFilter.WS_EX_APPWINDOW }, m1, selfPid),
            "显式 WS_EX_APPWINDOW 的窗口允许入选");

        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(
            BaseWindow(new(34), m1) with { HasOwner = true }, m1, selfPid), "附属窗口（有 Owner）必须跳过");

        Program.Assert(PerMonitorShowDesktopFilter.IsEligible(
            BaseWindow(new(35), m1) with { HasOwner = true, ExStyle = PerMonitorShowDesktopFilter.WS_EX_APPWINDOW }, m1, selfPid),
            "显式 WS_EX_APPWINDOW 的附属独立窗口允许入选");

        Program.Assert(!PerMonitorShowDesktopFilter.IsEligible(
            BaseWindow(new(36), m1) with { ExStyle = PerMonitorShowDesktopFilter.WS_EX_TOOLWINDOW | PerMonitorShowDesktopFilter.WS_EX_APPWINDOW }, m1, selfPid),
            "工具窗即使带 APPWINDOW 也应跳过");
    }

    private static void ToggleStateIsolatesMonitorsAndRestoresReverseZOrder()
    {
        var state = new PerMonitorShowDesktopState();
        var a = new IntPtr(101);
        var b = new IntPtr(102);
        var x = new IntPtr(201);
        var y = new IntPtr(202);

        // 显示器 1 最小化 [a(顶), b(底)]
        var min1 = state.Decide(@"\\.\DISPLAY1", [a, b, a], _ => true);
        Program.Assert(min1.Kind == ShowDesktopToggleKind.Minimize && min1.Windows.SequenceEqual([a, b]),
            "显示器 1 应去重并按顶到底记录最小化窗口");

        // 显示器 2 最小化 [x(顶), y(底)]，不影响显示器 1
        var min2 = state.Decide(@"\\.\DISPLAY2", [x, y], _ => true);
        Program.Assert(min2.Kind == ShowDesktopToggleKind.Minimize && min2.Windows.SequenceEqual([x, y]),
            "显示器 2 应独立最小化自身窗口");
        Program.Assert(state.TrackedMonitorCount == 2, "两块显示器应各自独立保留记录");

        // 显示器 1 再次按 Win+D：逆序恢复 [b(底), a(顶)]
        var res1 = state.Decide(@"\\.\DISPLAY1", [], _ => true);
        Program.Assert(res1.Kind == ShowDesktopToggleKind.Restore && res1.Windows.SequenceEqual([b, a]),
            "显示器 1 应按逆 Z 序恢复，使原顶层窗口最后恢复保持最前");
        Program.Assert(state.TrackedMonitorCount == 1, "恢复后显示器 1 记录应清空且不影响显示器 2");

        // 显示器 2 再次按 Win+D：仍可恢复 [y, x]
        var res2 = state.Decide(@"\\.\DISPLAY2", [], _ => true);
        Program.Assert(res2.Kind == ShowDesktopToggleKind.Restore && res2.Windows.SequenceEqual([y, x]),
            "显示器 2 恢复列表不应受显示器 1 操作影响");
        Program.Assert(state.TrackedMonitorCount == 0, "两块屏都恢复后记录应为空");
    }

    private static void ToggleStateResetsWhenEligibleWindowAppears()
    {
        var state = new PerMonitorShowDesktopState();
        var a = new IntPtr(101);
        var b = new IntPtr(102);
        var c = new IntPtr(103);

        state.Decide(@"\\.\DISPLAY1", [a, b], _ => true);

        // 用户之后在显示器 1 打开或手动恢复了窗口 c
        var secondMin = state.Decide(@"\\.\DISPLAY1", [c], _ => true);
        Program.Assert(secondMin.Kind == ShowDesktopToggleKind.Minimize && secondMin.Windows.SequenceEqual([c]),
            "出现新可见窗口后必须重置旧状态并重新最小化");

        // 再次按 Win+D 仅恢复最新最小化的 c
        var restore = state.Decide(@"\\.\DISPLAY1", [], _ => true);
        Program.Assert(restore.Kind == ShowDesktopToggleKind.Restore && restore.Windows.SequenceEqual([c]),
            "应仅恢复重置后最小化的窗口集合");
    }

    private static void ToggleStateDropsDeadOrAlreadyRestoredHwnds()
    {
        var state = new PerMonitorShowDesktopState();
        var alive = new IntPtr(1);
        var dead = new IntPtr(2);
        var restored = new IntPtr(3);

        state.Decide(@"\\.\DISPLAY1", [alive, dead, restored], _ => true);
        var res = state.Decide(@"\\.\DISPLAY1", [], h => h == alive);
        Program.Assert(res.Kind == ShowDesktopToggleKind.Restore && res.Windows.SequenceEqual([alive]),
            "恢复时应丢弃已关闭或非最小化的窗口");

        state.Decide(@"\\.\DISPLAY1", [dead], _ => true);
        var none = state.Decide(@"\\.\DISPLAY1", [], _ => false);
        Program.Assert(none.Kind == ShowDesktopToggleKind.None && none.Windows.Count == 0,
            "历史窗口全部失效时应返回 None 并清空记录");
        Program.Assert(state.TrackedMonitorCount == 0, "失效记录应被清理");

        var empty = state.Decide(@"\\.\DISPLAY3", [], _ => true);
        Program.Assert(empty.Kind == ShowDesktopToggleKind.None, "无窗口且无历史记录的显示器应返回 None");
    }

    private static void KeyStateMachineHandlesAllCases()
    {
        const ushort vkLWin = 0x5B;
        const ushort vkRWin = 0x5C;
        const ushort vkD = 0x44;
        var ks = new PerMonitorShowDesktopKeyState();

        // 远端电脑：无条件放行
        Program.Assert(ks.ProcessKey(vkD, true, winDown: true, otherModifierDown: false, onRemotePeer: true) == WinDKeyAction.PassThrough,
            "光标在远端电脑时必须放行 Win+D");

        // 普通按键 D：放行
        Program.Assert(ks.ProcessKey(vkD, true, winDown: false, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.PassThrough,
            "未按 Win 时必须放行 D");

        // Win+Ctrl+D / Win+Alt+D / Win+Shift+D：放行
        Program.Assert(ks.ProcessKey(vkD, true, winDown: true, otherModifierDown: true, onRemotePeer: false) == WinDKeyAction.PassThrough,
            "带 Ctrl/Alt/Shift 修饰键的 Win+D 必须放行");

        // 正常 LWin+D -> 连发 -> D 松开
        Program.Assert(ks.ProcessKey(vkLWin, true, winDown: false, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.PassThrough,
            "Win 键本身应放行");
        Program.Assert(ks.ProcessKey(vkD, true, winDown: true, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.SwallowAndToggle,
            "首次裸 Win+D 应吞键并触发切换");
        Program.Assert(ks.ProcessKey(vkD, true, winDown: true, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.Swallow,
            "按住不放的自动连发 D 应吞键但不重复触发");
        Program.Assert(ks.ProcessKey(vkD, false, winDown: true, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.Swallow,
            "对应的 D key-up 应被吞掉");
        Program.Assert(ks.ProcessKey(vkD, false, winDown: false, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.PassThrough,
            "未吞过按下事件的普通 D key-up 应放行");

        // RWin+D -> 先松 RWin 再松 D
        Program.Assert(ks.ProcessKey(vkRWin, true, winDown: false, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.PassThrough,
            "右 Win 键本身应放行");
        Program.Assert(ks.ProcessKey(vkD, true, winDown: true, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.SwallowAndToggle,
            "右 Win+D 应吞键并触发切换");
        Program.Assert(ks.ProcessKey(vkD, false, winDown: false, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.Swallow,
            "先松 Win 后松 D 时仍应配对吞掉 D key-up");

        // 模拟 UAC 吃掉 D key-up：下一次全新 Win 按下应自动复位，不卡连发吞键
        Program.Assert(ks.ProcessKey(vkD, true, winDown: true, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.SwallowAndToggle,
            "触发吞键");
        ks.ProcessKey(vkLWin, true, winDown: false, otherModifierDown: false, onRemotePeer: false);
        Program.Assert(ks.ProcessKey(vkD, true, winDown: true, otherModifierDown: false, onRemotePeer: false) == WinDKeyAction.SwallowAndToggle,
            "全新 Win 按下后即使之前丢失 key-up 也必须恢复正常触发");
    }
}
