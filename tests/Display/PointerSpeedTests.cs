using System.Reflection;
using MoonlightHub.Core;

namespace MoonlightHub.Tests;

internal static class PointerSpeedTests
{
    private static readonly MethodInfo FollowLogMethod = typeof(PointerSpeedManager).GetMethod(
        "FollowDeskflowLog", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("找不到 Deskflow 鼠标所在屏幕跟踪方法");

    /// <param name="tests">接收不调用系统鼠标接口的日志状态回归用例。</param>
    internal static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("正常跨机后使用远端速度", () => Expect(null, "switch from \"Desktop-Lin\" to \"qingxian\" at 50,10", "qingxian")));
        tests.Add(("远端断线强制跳回后恢复本机屏幕速度", () => Expect("qingxian", "INFO: jump from \"qingxian\" to \"Desktop-Lin\" at 1000,600", null)));
        tests.Add(("远端断线通知清除残留速度", () => Expect("qingxian", "IPC: client \"qingxian\" has disconnected", null)));
        tests.Add(("远端心跳超时清除残留速度", () => Expect("qingxian", "IPC: client \"qingxian\" is dead", null)));
        tests.Add(("主动断开远端清除残留速度", () => Expect("qingxian", "NOTE: disconnecting client \"qingxian\"", null)));
        tests.Add(("强制断开远端清除残留速度", () => Expect("qingxian", "NOTE: forced disconnection of client \"qingxian\"", null)));
        tests.Add(("无关客户端断线不会清除正在控制的远端", () => Expect("qingxian", "IPC: client \"other-pc\" has disconnected", "qingxian")));
        tests.Add(("服务端重启后同批次的新切换仍按日志顺序生效", () => Expect("old-peer", "started server, waiting for clients\nswitch from \"Desktop-Lin\" to \"qingxian\" at 50,10\n", "qingxian")));
        tests.Add(("切换后服务端停止恢复本机速度", () => Expect(null, "switch from \"Desktop-Lin\" to \"qingxian\" at 50,10\nstopped server\n", null)));
        tests.Add(("同批次断线重连后使用新的远端速度", () => Expect("qingxian", "client \"qingxian\" has disconnected\nswitch from \"Desktop-Lin\" to \"qingxian\" at 50,10\n", "qingxian")));
        tests.Add(("强制跳回忽略本机名称大小写", () => Expect("qingxian", "jump from \"qingxian\" to \"desktop-lin\" at 1000,600", null)));
        tests.Add(("热重载后仅凭修饰键路由日志也能恢复远端屏幕", () => Expect(null, "INFO: modifier route target=\"qingxian\" down=1 id=0xefe3 scan=0x01d mask=0x2002", "qingxian")));
        tests.Add(("本机修饰键路由日志恢复本机屏幕", () => Expect("qingxian", "INFO: modifier route target=\"Desktop-Lin\" down=1 id=0xefe9 scan=0x038 mask=0x2004", null)));
        tests.Add(("分屏鼠标速度矩形包含与跨屏立即唤醒判定正确", MonitorCrossingWakeDecision));
    }

    private static void MonitorCrossingWakeDecision()
    {
        // 主屏 2560x1440 [0, 2560) x [0, 1440)
        Program.Assert(PointerSpeedManager.IsPointInsideRect(0, 0, 0, 0, 2560, 1440), "左上角应在矩形内");
        Program.Assert(PointerSpeedManager.IsPointInsideRect(2559, 1439, 0, 0, 2560, 1440), "右下内像素应在矩形内");
        Program.Assert(!PointerSpeedManager.IsPointInsideRect(2560, 100, 0, 0, 2560, 1440), "右边界外侧应判定离开");
        Program.Assert(!PointerSpeedManager.IsPointInsideRect(500, 1440, 0, 0, 2560, 1440), "下边界外侧应判定离开");

        // 停留在同一显示器内不唤醒
        Program.Assert(!PointerSpeedManager.ShouldWakeForMonitorCrossing(true, false, true, 1200, 800, 0, 0, 2560, 1440),
            "同屏内移动不应唤醒切速线程");
        // 跨入平板虚拟副屏 (288,1440) 立即唤醒
        Program.Assert(PointerSpeedManager.ShouldWakeForMonitorCrossing(true, false, true, 288, 1440, 0, 0, 2560, 1440),
            "跨出主屏边界应立即唤醒切速线程");
        // 禁用、对端控制中或尚未缓存矩形时不唤醒
        Program.Assert(!PointerSpeedManager.ShouldWakeForMonitorCrossing(false, false, true, 288, 1440, 0, 0, 2560, 1440),
            "禁用自动切速时不应唤醒");
        Program.Assert(!PointerSpeedManager.ShouldWakeForMonitorCrossing(true, true, true, 288, 1440, 0, 0, 2560, 1440),
            "远端控制中不应唤醒");
        Program.Assert(!PointerSpeedManager.ShouldWakeForMonitorCrossing(true, false, false, 288, 1440, 0, 0, 2560, 1440),
            "无缓存矩形时不应唤醒");

        // 坐标无损打包/解包（含左侧/上方负坐标副屏与边界值）
        foreach (var (tx, ty) in new[] { (0, 0), (288, 1440), (-2560, -1440), (-1, -1), (int.MinValue, int.MaxValue), (int.MaxValue, int.MinValue) })
        {
            var packed = PointerSpeedManager.PackPoint(tx, ty);
            var (ux, uy) = PointerSpeedManager.UnpackPoint(packed);
            Program.Assert(ux == tx && uy == ty, $"坐标打包解包不一致: ({tx},{ty}) -> ({ux},{uy})");
        }
    }

    /// <param name="before">处理日志前正在控制的远端屏幕。</param>
    /// <param name="log">完整日志片段。</param>
    /// <param name="expected">处理后预期的远端屏幕；null 表示回到本机。</param>
    private static void Expect(string? before, string log, string? expected)
    {
        var actual = (string?)FollowLogMethod.Invoke(null, [before, "Desktop-Lin", log]);
        Program.Assert(actual == expected, $"预期屏幕 {expected ?? "本机"}，实际 {actual ?? "本机"}");
    }
}
