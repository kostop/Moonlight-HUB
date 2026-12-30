using MoonlightHub.Core;
using MoonlightHub.Native;
using static MoonlightHub.Tests.Program;
using Health = MoonlightHub.Core.ParsecVdd.DeviceHealth;
using Device = MoonlightHub.Core.ParsecVdd.DeviceState;

namespace MoonlightHub.Tests;

internal static class VddRecoveryTests
{
    private const string Id = @"ROOT\DISPLAY\0017";
    private static readonly Device Broken = new(Health.Problem, Id, 0, 43, ParsecVdd.HardwareId);
    private static readonly Device Disabled = Broken with { Health = Health.Disabled, Problem = 22 };
    private static readonly Device Healthy = Broken with { Health = Health.Ok, Problem = 0 };

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    /// <summary>只接受内存中的设备快照，命令通过生产身份校验后也仅记录参数。</summary>
    private sealed class Driver : IVddDriver
    {
        public Device State = Broken;
        public readonly List<(string Action, string Instance)> Commands = [];
        public int ExitCode;
        public int Queries;
        public int Adds;
        public bool IsOpen { get; private set; }
        public bool Faulted { get; set; }
        public bool Elevated { get; set; } = true;
        public bool CanInstall => false;
        public string? LastError => "测试设备未打开";
        public Device Query() { Queries++; return State; }
        public bool Open() => IsOpen = State.Health == Health.Ok;
        public void Close() { IsOpen = false; Faulted = false; }
        public VddResult Install() => throw new InvalidOperationException("测试禁止安装驱动");
        public int AddDisplay()
        {
            Adds++;
            if (!IsOpen || Faulted) throw new InvalidOperationException("测试句柄已失效");
            return 3;
        }

        public VddResult Restart(Device device, bool manual)
        {
            var code = ElevatedOps.RestartParsecAdapter(device.InstanceId, manual, () => State, (action, instance) =>
            {
                Commands.Add((action, instance));
                if (ExitCode == 0) State = Healthy with { InstanceId = instance };
                return ExitCode;
            }, _ => { });
            return ParsecVdd.RestartResult(code);
        }
    }

    public static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("禁用的 Parsec 不因启动、抓取漂移或布局复核被启用", () => CheckPaused(Disabled, true, 0)));
        tests.Add(("1167 保留原始错误，长时间守护和自动应用不重复重启", () => CheckPaused(Broken, true, 1167)));
        tests.Add(("3010 待重启保留原始错误，长时间守护和自动应用不重复重启", () => CheckPaused(Broken, true, 3010)));
        tests.Add(("设备标记 DN_NEED_RESTART 时零重启拦截，重启标记清除后自动恢复", () =>
        {
            var clock = new Clock();
            var needReboot = Broken with { Status = NativeMethods.DN_NEED_RESTART | NativeMethods.DN_HAS_PROBLEM };
            var device = new Driver { State = needReboot };
            var policy = new VddRecovery(new(), device, clock);
            var auto = policy.EnsureReady();
            var manual = policy.RestartManually();
            Assert(!auto.Ok && auto.ExitCode == 3010 && auto.Message == ParsecVdd.PendingRebootMessage, "自动检查未返回待重启提示");
            Assert(!manual.Ok && manual.ExitCode == 3010 && manual.Message == ParsecVdd.PendingRebootMessage, "手动重启未拦截待重启设备");
            Assert(device.Commands.Count == 0, "DN_NEED_RESTART 状态下仍调用了 pnputil 重启");
            clock.Advance(300);
            Assert(policy.EnsureReady().ExitCode == 3010 && device.Commands.Count == 0, "长时间等待后仍尝试重启待重启设备");
            device.State = Healthy;
            clock.Advance(30);
            Assert(policy.EnsureReady().Ok && device.IsOpen && device.Commands.Count == 0, "重启恢复后未直接打开设备");
        }));
        tests.Add(("关闭自动重启时，启动、守护和自动应用均尊重开关", () => CheckPaused(Broken, false, 0)));
        tests.Add(("代码 43 瞬态失败退避后恢复，成功后不遗留退避", () =>
        {
            var clock = new Clock();
            var device = new Driver { ExitCode = 31 };
            var policy = new VddRecovery(new(), device, clock);
            Assert(policy.EnsureReady().ExitCode == 31, "首次错误被改写");
            clock.Advance(19);
            Assert(!policy.EnsureReady().Ok && device.Commands.Count == 1, "退避期间重复执行重启");
            clock.Advance(1);
            Assert(!policy.EnsureReady().Ok && device.Commands.Count == 2, "未在首个重试窗口恢复");
            clock.Advance(30);
            Assert(!policy.EnsureReady().Ok && device.Commands.Count == 2, "只读探测绕过了指数退避");
            device.ExitCode = 0;
            clock.Advance(10);
            Assert(policy.EnsureReady().Ok && device.IsOpen && device.Commands.Count == 3, "瞬态故障未恢复");
            device.Close();
            device.State = Broken;
            Assert(policy.EnsureReady().Ok && device.Commands.Count == 4, "正常恢复后仍使用旧退避");
        }));
        tests.Add(("外部启用无需重启；更换设备后解除 1167 暂停并恢复代码 43", () =>
        {
            var clock = new Clock();
            var device = new Driver { State = Disabled };
            var policy = new VddRecovery(new(), device, clock);
            Assert(!policy.EnsureReady().Ok, "禁用状态不应就绪");
            device.State = Healthy;
            clock.Advance(30);
            Assert(policy.EnsureReady().Ok && device.IsOpen && device.Commands.Count == 0, "外部启用后未直接打开设备");
            device.Close();
            device.State = Broken;
            device.ExitCode = 1167;
            Assert(policy.EnsureReady().ExitCode == 1167, "没有进入断开暂停");
            device.State = Broken with { Status = 123 };
            clock.Advance(300);
            Assert(policy.EnsureReady().ExitCode == 1167 && device.Commands.Count == 1, "无关状态位变化解除了暂停");
            device.State = Broken with { InstanceId = @"ROOT\DISPLAY\0042" };
            device.ExitCode = 0;
            clock.Advance(30);
            Assert(policy.EnsureReady().Ok && device.Commands.Last() == ("/restart-device", device.State.InstanceId), "新实例仍被旧故障阻挡");
        }));
        tests.Add(("显式手动重启可以启用已核实的设备并解除自动恢复暂停", () =>
        {
            var device = new Driver { State = Disabled };
            var policy = new VddRecovery(new() { AutoRestartAdapter = false }, device, new Clock());
            Assert(!policy.EnsureReady().Ok && device.Commands.Count == 0, "非手动路径启用了设备");
            Assert(policy.RestartManually().Ok && device.Commands.Single() == ("/enable-device", Id), "手动启用没有生效");
            Assert(policy.EnsureReady().Ok && device.Commands.Count == 1, "手动恢复后仍重复发命令");
        }));
        tests.Add(("添加屏幕失效句柄沿用开关和暂停，正常重启后只重试一次添加", () =>
        {
            foreach (var (enabled, code) in new[] { (false, 0), (true, 1167), (true, 0) })
            {
                var device = new Driver { State = Healthy, ExitCode = code };
                var policy = new VddRecovery(new() { AutoRestartAdapter = enabled }, device, new Clock());
                Assert(policy.EnsureReady().Ok, "正常设备无法打开");
                device.State = Broken;
                device.Faulted = true;
                if (enabled && code == 0)
                {
                    Assert(policy.AddDisplay() == 3 && device.Adds == 2, "恢复后未重试失败的添加");
                }
                else
                {
                    try { policy.AddDisplay(); throw new Exception("失效句柄添加被误报为成功"); }
                    catch (InvalidOperationException ex) when (ex.InnerException is InvalidOperationException) { }
                    Assert(!policy.EnsureReady().Ok && device.Adds == 1, "暂停时仍在添加屏幕");
                }
                Assert(device.Commands.Count == (enabled ? 1 : 0), "添加异常绕开恢复策略");
            }
        }));
        tests.Add(("空实例、未知状态、其他硬件或提权后换号均拒绝操作", () =>
        {
            foreach (var invalid in new[]
            {
                Broken with { InstanceId = "" }, Broken with { InstanceId = "  " }, Broken with { InstanceId = "unknown" },
                Broken with { Health = Health.Missing }, Broken with { Health = Health.Unknown },
                Broken with { MatchedHardwareId = null }, Broken with { MatchedHardwareId = @"Root\Other\VDA" },
                Disabled with { MatchedHardwareId = @"Root\Other\VDA", InstanceId = @"ROOT\DISPLAY\0000" }
            })
            {
                var device = new Driver { State = invalid };
                var policy = new VddRecovery(new(), device, new Clock());
                Assert(!policy.EnsureReady().Ok && !policy.RestartManually().Ok && device.Commands.Count == 0, "对未核实的实例发出了命令");
                var code = ElevatedOps.RestartParsecAdapter(invalid.InstanceId, true, () => invalid,
                    (_, _) => throw new Exception("提权助手误操作了其他适配器"), _ => { });
                Assert(code == 1168, "未报告设备身份错误");
            }
            var changed = ElevatedOps.RestartParsecAdapter(Id, true, () => Broken with { InstanceId = @"ROOT\DISPLAY\0000" },
                (_, _) => throw new Exception("提权时设备已被替换"), _ => { });
            Assert(changed == 1168, "提权前后设备身份变化时没有拒绝命令");
        }));
        tests.Add(("重启后、禁用后分别重新核实身份，不对被复用的编号执行下一条命令", () =>
        {
            foreach (var replaceAfter in new[] { 1, 2 })
            {
                var actions = new List<string>();
                var code = ElevatedOps.RestartParsecAdapter(Id, true,
                    () => actions.Count < replaceAfter ? Broken : Disabled with { MatchedHardwareId = @"Root\Other\VDA" },
                    (action, _) => { actions.Add(action); return 0; }, _ => { });
                Assert(code == 1168 && actions.SequenceEqual(new[] { "/restart-device", "/disable-device" }.Take(replaceAfter)), "热插拔后仍执行后续命令");
            }
        }));
        tests.Add(("禁用、启用或重启返回 1167 时立即停止，不继续禁启", () =>
        {
            foreach (var failedAction in new[] { "/restart-device", "/disable-device", "/enable-device" })
            {
                var actions = new List<string>();
                var code = ElevatedOps.RestartParsecAdapter(Id, false, () => Broken, (action, _) =>
                {
                    actions.Add(action);
                    return action == failedAction ? 1167 : 0;
                }, _ => { });
                Assert(code == 1167 && actions.Last() == failedAction, "错误码丢失或继续操作断开的设备");
            }
        }));
    }

    /// <param name="state">故障快照。</param>
    /// <param name="enabled">是否允许自动重启。</param>
    /// <param name="code">模拟 pnputil 退出码。</param>
    private static void CheckPaused(Device state, bool enabled, int code)
    {
        var profile = new Profile { Id = "extend", VirtualDisplays = [new VirtualDisplaySpec { WindowsScalePercent = 0 }] };
        var settings = new HubSettings { Profiles = [profile], AutoRestartAdapter = enabled };
        var saved = new HubState { LastApplySucceeded = true, ActiveProfileId = profile.Id, ExpectedVirtualDisplays = 1 };
        var device = new Driver { State = state, ExitCode = code };
        var clock = new Clock();
        var policy = new VddRecovery(settings, device, clock);
        var startup = policy.EnsureReady();
        Assert(!startup.Ok && (code is not (1167 or 3010) || startup.ExitCode == code), "启动时没有保留驱动故障");
        var instances = new SunshineInstanceManager(settings);
        using var vdd = new ParsecVdd();
        var engine = new ProfileEngine(settings, saved, vdd, instances, policy);
        using var watchdog = new Watchdog(settings, saved, vdd, instances, engine, subscribeSystemEvents: false);
        var polls = 0;
        var applied = 0;
        engine.Applied += () => applied++;
        for (var i = 0; i < 240; i++)
        {
            clock.Advance(5);
            var verify = i % 2 == 0;
            watchdog.TickCore(() => polls++, () => new(false, 0, 0, 1, [], verify ? [] : [1], [], false), verify);
        }
        saved.LastApplySucceeded = false;
        saved.ExpectedVirtualDisplays = 0;
        saved.ActiveProfileId = "";
        watchdog.DeferStartup(profile);
        clock.Advance(30);
        var before = device.Queries;
        watchdog.TickCore(() => polls++, () => new(true, 0, 0, 0, [], [], [], false), false);
        Assert(device.Queries > before, "首次启动尚无应用记录时没有等待驱动恢复");
        Assert(polls == 241, "暂停虚拟屏恢复时跳过了 Sunshine 健康检查");
        Assert(applied == 0 && !engine.IsBusy && !policy.CanApply(profile), "抓取漂移或复核反复触发了自动应用");
        Assert(policy.CanApply(new Profile { Mode = ProfileMode.MainOnly }), "仅主屏被驱动暂停挡住");
        var result = engine.ApplyAsync(profile, automatic: true).GetAwaiter().GetResult();
        Assert(!result.Success && result.Summary == startup.Message, "自动应用未沿用启动时的恢复策略");
        Assert(device.Commands.Count == (code is 1167 or 3010 ? 1 : 0), "启动、守护、应用发生重复或越权重启");
        Assert(device.Queries is > 1 and < 100, "暂停时没有低频只读探测，或每轮都在遍历设备");
    }
}
