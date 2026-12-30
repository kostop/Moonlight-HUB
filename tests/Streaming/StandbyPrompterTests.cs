using MoonlightHub.Core;

namespace MoonlightHub.Tests;

internal static class StandbyPrompterTests
{
    /// <summary>注册「保留副屏」弹窗防误触的纯内存单元测试（零系统调用）。</summary>
    internal static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("3.5s 内重连使旧断开检查代数失效并阻止弹窗", ReconnectInvalidatesPendingCheck));
        tests.Add(("USB 热切换抑制窗口内阻止弹出保留副屏确认窗", SuppressionWindowBlocksPrompt));
        tests.Add(("平板硬件光标回执存活时阻止弹出保留副屏确认窗", TransportAliveBlocksPrompt));
        tests.Add(("真正断开且无抑制/无回执存活时允许弹出保留副屏确认窗", GenuineDisconnectPrompts));
        tests.Add(("TabletCursorStreamer.TryParseControlPacket 正确区分 4B/5B MHCD 息屏与 MHCA", ParseControlPackets));
        tests.Add(("快速息屏待机决策拒绝非息屏、未开启 IdleOff、主屏模式、回执存活及重复包", FastScreenOffDecision));
        tests.Add(("快速息屏 3x 冗余 MHCD 去重与重连中止重置", FastScreenOffDedupAndAbortReset));
        tests.Add(("StandbyPrompter.IsSuppressed 正确区分实例抑制与全局抑制", IsSuppressedCheck));
        tests.Add(("常规断开总超时为 60s（6s+54s）且热切换抑制窗口内 Watchdog 不停用副屏", OneMinuteIdleOffAndSuppression));
        tests.Add(("默认禁用断连弹窗且 Extend 方案仍保持 Sunshine 不断开还原", DefaultNoPopupAndExtendComputeDd));
        tests.Add(("客户端连接后仅在待机状态下触发虚拟屏自动唤醒判定", AutoWakeStandbyDecision));
    }

    private static void ReconnectInvalidatesPendingCheck()
    {
        // 断开时 gen=1，1.9s 后重连 gen 变为 2 且 isCurrentlyConnected=true；即使状态后来又变 false，旧 gen=1 也必须丢弃
        Program.Assert(!StandbyPrompter.ShouldPromptForDisconnect(
            scheduledGen: 1, currentGen: 2, isCurrentlyConnected: true, isSuppressed: false, isTransportAlive: false),
            "重连后旧断开检查必须被阻止");
        Program.Assert(!StandbyPrompter.ShouldPromptForDisconnect(
            scheduledGen: 1, currentGen: 3, isCurrentlyConnected: false, isSuppressed: false, isTransportAlive: false),
            "代数过期的旧断开检查必须被阻止");
    }

    private static void SuppressionWindowBlocksPrompt()
    {
        Program.Assert(!StandbyPrompter.ShouldPromptForDisconnect(
            scheduledGen: 5, currentGen: 5, isCurrentlyConnected: false, isSuppressed: true, isTransportAlive: false),
            "处于 USB↔Wi-Fi 抑制窗口内时不应弹窗");
    }

    private static void TransportAliveBlocksPrompt()
    {
        Program.Assert(!StandbyPrompter.ShouldPromptForDisconnect(
            scheduledGen: 5, currentGen: 5, isCurrentlyConnected: false, isSuppressed: false, isTransportAlive: true),
            "平板硬件光标 MHCA 回执仍存活时不应弹窗");
    }

    private static void GenuineDisconnectPrompts()
    {
        Program.Assert(StandbyPrompter.ShouldPromptForDisconnect(
            scheduledGen: 5, currentGen: 5, isCurrentlyConnected: false, isSuppressed: false, isTransportAlive: false),
            "代数匹配、已断开、无抑制且无回执存活时应允许弹窗");
    }

    private static StandbyPrompter CreatePrompter(out HubSettings settings, out SunshineInstanceManager instances, out ProfileEngine engine, out PairingMonitor pairing, out ParsecVdd vdd)
    {
        settings = new HubSettings { Instances = [new InstanceSpec { Id = 1, Port = 47989 }, new InstanceSpec { Id = 2, Port = 48009 }] };
        var state = new HubState();
        vdd = new ParsecVdd();
        instances = new SunshineInstanceManager(settings);
        engine = new ProfileEngine(settings, state, vdd, instances);
        pairing = new PairingMonitor(settings, instances);
        return new StandbyPrompter(settings, instances, engine, pairing, () => null);
    }

    private static void ParseControlPackets()
    {
        if (!OperatingSystem.IsWindows()) return;

        // < 4 字节拒绝
        Program.Assert(!TabletCursorStreamer.TryParseControlPacket([(byte)'M', (byte)'H', (byte)'C'], out var magic, out var screenOff),
            "不足 4 字节的控制包应返回 false");
        Program.Assert(magic == 0 && !screenOff, "失败解析应清零输出参数");

        // 旧版 4B MHCD -> screenOff=false
        Program.Assert(TabletCursorStreamer.TryParseControlPacket([(byte)'M', (byte)'H', (byte)'C', (byte)'D'], out magic, out screenOff),
            "4B MHCD 应解析成功");
        Program.Assert(magic == TabletCursorStreamer.MagicDetach && !screenOff,
            "旧版 4B MHCD 不应视为平板息屏");

        // 5B MHCD + 0x01 -> screenOff=true
        Program.Assert(TabletCursorStreamer.TryParseControlPacket([(byte)'M', (byte)'H', (byte)'C', (byte)'D', 1], out magic, out screenOff),
            "5B MHCD+0x01 应解析成功");
        Program.Assert(magic == TabletCursorStreamer.MagicDetach && screenOff,
            "5B MHCD+0x01 应识别为平板息屏");

        // 5B MHCD + 0x00 -> screenOff=false
        Program.Assert(TabletCursorStreamer.TryParseControlPacket([(byte)'M', (byte)'H', (byte)'C', (byte)'D', 0], out magic, out screenOff),
            "5B MHCD+0x00 应解析成功");
        Program.Assert(magic == TabletCursorStreamer.MagicDetach && !screenOff,
            "5B MHCD+0x00 不应识别为平板息屏");

        // 5B MHCA + 0x01 -> screenOff=false（非 MHCD 忽略第 5 字节）
        Program.Assert(TabletCursorStreamer.TryParseControlPacket([(byte)'M', (byte)'H', (byte)'C', (byte)'A', 1], out magic, out screenOff),
            "5B MHCA 应解析成功");
        Program.Assert(magic == TabletCursorStreamer.MagicAck && !screenOff,
            "MHCA 携带额外字节时 screenOff 必须为 false");

        // 4B MHCA
        Program.Assert(TabletCursorStreamer.TryParseControlPacket([(byte)'M', (byte)'H', (byte)'C', (byte)'A'], out magic, out screenOff),
            "4B MHCA 应解析成功");
        Program.Assert(magic == TabletCursorStreamer.MagicAck && !screenOff,
            "4B MHCA 不应标记息屏");
    }

    private static void FastScreenOffDecision()
    {
        Program.Assert(StandbyPrompter.ShouldTriggerFastScreenOffStandby(
            screenOff: true, idleOff: true, mode: ProfileMode.Extend, isTransportAlive: false, isDuplicateOrInFlight: false),
            "Extend + IdleOff + 息屏 + 无回执 + 非重复应触发快关");
        Program.Assert(StandbyPrompter.ShouldTriggerFastScreenOffStandby(
            screenOff: true, idleOff: true, mode: ProfileMode.VirtualOnly, isTransportAlive: false, isDuplicateOrInFlight: false),
            "VirtualOnly + IdleOff + 息屏应触发快关");
        Program.Assert(!StandbyPrompter.ShouldTriggerFastScreenOffStandby(
            screenOff: false, idleOff: true, mode: ProfileMode.Extend, isTransportAlive: false, isDuplicateOrInFlight: false),
            "非息屏断开不应自动快关副屏");
        Program.Assert(!StandbyPrompter.ShouldTriggerFastScreenOffStandby(
            screenOff: true, idleOff: false, mode: ProfileMode.Extend, isTransportAlive: false, isDuplicateOrInFlight: false),
            "IdleOff=false 不应自动快关副屏");
        Program.Assert(!StandbyPrompter.ShouldTriggerFastScreenOffStandby(
            screenOff: true, idleOff: true, mode: ProfileMode.MainOnly, isTransportAlive: false, isDuplicateOrInFlight: false),
            "MainOnly 模式不应触发快关");
        Program.Assert(!StandbyPrompter.ShouldTriggerFastScreenOffStandby(
            screenOff: true, idleOff: true, mode: ProfileMode.Clone, isTransportAlive: false, isDuplicateOrInFlight: false),
            "Clone 模式不应触发快关");
        Program.Assert(!StandbyPrompter.ShouldTriggerFastScreenOffStandby(
            screenOff: true, idleOff: true, mode: ProfileMode.Extend, isTransportAlive: true, isDuplicateOrInFlight: false),
            "光标回执存活（已重连 MHCA）时必须中止快关");
        Program.Assert(!StandbyPrompter.ShouldTriggerFastScreenOffStandby(
            screenOff: true, idleOff: true, mode: ProfileMode.Extend, isTransportAlive: false, isDuplicateOrInFlight: true),
            "去重窗口内或在途任务必须被忽略");
    }

    private static void FastScreenOffDedupAndAbortReset()
    {
        using var prompter = CreatePrompter(out _, out _, out _, out var pairing, out var vdd);
        using var _p = pairing;
        using var _v = vdd;
        var t0 = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

        Program.Assert(prompter.TryBeginFastScreenOff(1, t0), "第 1 个 MHCD 包应获取执行权");
        Program.Assert(!prompter.TryBeginFastScreenOff(1, t0.AddMilliseconds(2)), "2ms 后第 2 个冗余包应去重");
        Program.Assert(!prompter.TryBeginFastScreenOff(1, t0.AddMilliseconds(4)), "4ms 后第 3 个冗余包应去重");
        Program.Assert(prompter.TryBeginFastScreenOff(2, t0.AddMilliseconds(4)), "不同实例应独立执行");

        // 正常完成后去重窗口内仍忽略尾部冗余包，超时后恢复
        prompter.EndFastScreenOff(1, resetDedup: false);
        Program.Assert(!prompter.TryBeginFastScreenOff(1, t0.AddMilliseconds(900)), "2s 去重窗口内应忽略重复息屏包");
        Program.Assert(prompter.TryBeginFastScreenOff(1, t0.AddSeconds(2.1)), "超过去重窗口后应允许再次触发");

        // 因重连中止时应清除去重时间戳，允许用户很快再次息屏
        prompter.EndFastScreenOff(1, resetDedup: true);
        Program.Assert(prompter.TryBeginFastScreenOff(1, t0.AddSeconds(2.5)), "因重连中止后应立即允许再次息屏触发");
        prompter.EndFastScreenOff(1, resetDedup: true);
        prompter.EndFastScreenOff(2, resetDedup: true);
    }

    private static void IsSuppressedCheck()
    {
        using var prompter = CreatePrompter(out _, out _, out _, out var pairing, out var vdd);
        using var _p = pairing;
        using var _v = vdd;

        Program.Assert(!prompter.IsSuppressed(1) && !prompter.IsSuppressed(2), "初始状态不应抑制");
        prompter.SuppressForInstance(1, TimeSpan.FromSeconds(15));
        Program.Assert(prompter.IsSuppressed(1), "实例 1 抑制后应返回 true");
        Program.Assert(!prompter.IsSuppressed(2), "仅抑制实例 1 时不应影响实例 2");

        prompter.SuppressAll(TimeSpan.FromSeconds(15));
        Program.Assert(prompter.IsSuppressed(1) && prompter.IsSuppressed(2), "全局抑制后所有实例均应返回 true");
    }

    private static void OneMinuteIdleOffAndSuppression()
    {
        Program.Assert(ProfileEngine.DisconnectGraceDuration == TimeSpan.FromSeconds(6),
            $"ProfileEngine 断开缓冲应为 6s，实际 {ProfileEngine.DisconnectGraceDuration}");
        Program.Assert(Watchdog.IdleDetachGrace == TimeSpan.FromSeconds(54),
            $"Watchdog 空闲待机阈值应为 54s，实际 {Watchdog.IdleDetachGrace}");
        Program.Assert(ProfileEngine.DisconnectGraceDuration + Watchdog.IdleDetachGrace == TimeSpan.FromMinutes(1),
            "常规断开总自动关闭时间必须等于 1 分钟（6s + 54s）");

        Program.Assert(!Watchdog.ShouldDetachIdleVirtualDisplay(
            activeFor: TimeSpan.FromSeconds(53), sinceStream: TimeSpan.FromSeconds(60),
            sinceDetachFailure: TimeSpan.FromMinutes(20), settling: false, engineBusy: false, isSuppressed: false),
            "activeFor 未超 54s 时不应待机");
        Program.Assert(!Watchdog.ShouldDetachIdleVirtualDisplay(
            activeFor: TimeSpan.FromSeconds(60), sinceStream: TimeSpan.FromSeconds(53),
            sinceDetachFailure: TimeSpan.FromMinutes(20), settling: false, engineBusy: false, isSuppressed: false),
            "sinceStream 未超 54s 时不应待机");
        Program.Assert(Watchdog.ShouldDetachIdleVirtualDisplay(
            activeFor: TimeSpan.FromSeconds(55), sinceStream: TimeSpan.FromSeconds(55),
            sinceDetachFailure: TimeSpan.FromMinutes(20), settling: false, engineBusy: false, isSuppressed: false),
            "超过 54s 且无抑制/无抖动时应允许待机");
        Program.Assert(!Watchdog.ShouldDetachIdleVirtualDisplay(
            activeFor: TimeSpan.FromSeconds(65), sinceStream: TimeSpan.FromSeconds(65),
            sinceDetachFailure: TimeSpan.FromMinutes(20), settling: false, engineBusy: false, isSuppressed: true),
            "处于 USB↔Wi-Fi 热切换或息屏快关抑制窗口内时 Watchdog 绝不应停用副屏");
        Program.Assert(!Watchdog.ShouldDetachIdleVirtualDisplay(
            activeFor: TimeSpan.FromSeconds(65), sinceStream: TimeSpan.FromSeconds(65),
            sinceDetachFailure: TimeSpan.FromMinutes(20), settling: true, engineBusy: false, isSuppressed: false),
            "显示切换稳定期内不应待机");
        Program.Assert(!Watchdog.ShouldDetachIdleVirtualDisplay(
            activeFor: TimeSpan.FromSeconds(65), sinceStream: TimeSpan.FromSeconds(65),
            sinceDetachFailure: TimeSpan.FromMinutes(20), settling: false, engineBusy: true, isSuppressed: false),
            "Engine 忙碌时不应待机");
        Program.Assert(!Watchdog.ShouldDetachIdleVirtualDisplay(
            activeFor: TimeSpan.FromSeconds(65), sinceStream: TimeSpan.FromSeconds(65),
            sinceDetachFailure: TimeSpan.FromMinutes(5), settling: false, engineBusy: false, isSuppressed: false),
            "待机失败冷却期（10 分钟）内不应重试");
    }

    private static void DefaultNoPopupAndExtendComputeDd()
    {
        var defaults = HubSettings.CreateDefault();
        Program.Assert(!defaults.ConfirmStandbyOnDisconnect,
            "默认设置 ConfirmStandbyOnDisconnect 必须为 false（不再弹出保留副屏确认窗）");

        var spec = new VirtualDisplaySpec { InstanceId = 1, Width = 2000, Height = 1200, RefreshRate = 120 };
        var extendProfile = new Profile
        {
            Id = "extend-1",
            Mode = ProfileMode.Extend,
            IdleOff = true,
            VirtualDisplays = [spec]
        };
        var settings = new HubSettings
        {
            ConfirmStandbyOnDisconnect = false,
            Profiles = [extendProfile],
            Instances = [new InstanceSpec { Id = 1 }]
        };
        var state = new HubState { ActiveProfileId = extendProfile.Id };
        using var vdd = new ParsecVdd();
        var engine = new ProfileEngine(settings, state, vdd, new SunshineInstanceManager(settings));

        var extendDd = engine.ComputeDd(extendProfile, spec, null);
        Program.Assert(extendDd is { Configuration: "ensure_active", RevertOnDisconnect: false, RevertDelayMs: 500 },
            $"Extend + IdleOff 即使关闭弹窗也必须保持 RevertOnDisconnect=false, RevertDelayMs=500，实际 {extendDd}");

        var virtualOnlyProfile = new Profile
        {
            Id = "virtual-1",
            Mode = ProfileMode.VirtualOnly,
            IdleOff = true,
            VirtualDisplays = [spec]
        };
        var virtualDd = engine.ComputeDd(virtualOnlyProfile, spec, null);
        Program.Assert(virtualDd is { Configuration: "ensure_only_display", RevertOnDisconnect: true, RevertDelayMs: 3000 },
            $"VirtualOnly + IdleOff 应保持 RevertOnDisconnect=true, RevertDelayMs=3000，实际 {virtualDd}");
    }

    private static void AutoWakeStandbyDecision()
    {
        Program.Assert(ProfileEngine.ShouldAutoWakeStandbyVirtualDisplay(
            idleOff: true, mode: ProfileMode.Extend, hasVirtualDisplay: true,
            isDisplayActiveAndReady: false, isClientStreamingOrAlive: true),
            "待机中虚拟屏且客户端已连接时必须唤醒");
        Program.Assert(ProfileEngine.ShouldAutoWakeStandbyVirtualDisplay(
            idleOff: true, mode: ProfileMode.VirtualOnly, hasVirtualDisplay: true,
            isDisplayActiveAndReady: false, isClientStreamingOrAlive: true),
            "VirtualOnly 待机中且客户端已连接时必须唤醒");
        Program.Assert(!ProfileEngine.ShouldAutoWakeStandbyVirtualDisplay(
            idleOff: true, mode: ProfileMode.Extend, hasVirtualDisplay: true,
            isDisplayActiveAndReady: true, isClientStreamingOrAlive: true),
            "虚拟屏已激活就绪时不应重复唤醒");
        Program.Assert(!ProfileEngine.ShouldAutoWakeStandbyVirtualDisplay(
            idleOff: true, mode: ProfileMode.Extend, hasVirtualDisplay: true,
            isDisplayActiveAndReady: false, isClientStreamingOrAlive: false),
            "无客户端连接时不应自动唤醒");
        Program.Assert(!ProfileEngine.ShouldAutoWakeStandbyVirtualDisplay(
            idleOff: true, mode: ProfileMode.Extend, hasVirtualDisplay: false,
            isDisplayActiveAndReady: false, isClientStreamingOrAlive: true),
            "不存在虚拟屏时不应唤醒");
        Program.Assert(!ProfileEngine.ShouldAutoWakeStandbyVirtualDisplay(
            idleOff: false, mode: ProfileMode.Extend, hasVirtualDisplay: true,
            isDisplayActiveAndReady: false, isClientStreamingOrAlive: true),
            "IdleOff=false 时不应走自动唤醒逻辑");
        Program.Assert(!ProfileEngine.ShouldAutoWakeStandbyVirtualDisplay(
            idleOff: true, mode: ProfileMode.MainOnly, hasVirtualDisplay: true,
            isDisplayActiveAndReady: false, isClientStreamingOrAlive: true),
            "MainOnly 模式不应唤醒虚拟屏");
    }
}
