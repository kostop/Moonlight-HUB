using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MoonlightHub.Core;

/// <summary>Composition root: settings, driver client, instance manager, profile engine and watchdog.</summary>
public sealed class Hub : IDisposable
{
    public static Hub? Current { get; private set; }

    public HubSettings Settings { get; }
    public HubState State { get; }
    /// <summary>统一身份、主密钥与已信任对端仓库（联动、原生键鼠、剪贴板与内部串流凭据共用同一密钥源）。</summary>
    public HubTrustStore Trust { get; }
    /// <summary>6 位一次性数字码牵手服务与跨通道投屏客户端信任同步。</summary>
    public HandshakeService Handshake { get; }
    public ParsecVdd Vdd { get; }
    /// <summary>驱动无关的虚拟屏管理器（自动优先开源 IddCx，兼容 Parsec，无驱动时优雅降级物理屏直出）。</summary>
    public VirtualDisplayManager VirtualDisplays { get; }
    public SunshineInstanceManager Instances { get; }
    public ProfileEngine Engine { get; }
    public Watchdog Watchdog { get; }
    public PairingMonitor Pairing { get; }
    public DeskflowManager Deskflow { get; }
    /// <summary>统一键鼠与剪贴板中心（内置原生加密引擎优先，兼容旧版 Deskflow 核心）。</summary>
    public InputHub Input { get; }
    /// <summary>Asks before a disconnected tablet's virtual display is switched off (Windows, Extend profiles).</summary>
    public StandbyPrompter Standby { get; }
    /// <summary>Switches the pointer speed per screen (Windows).</summary>
    public PointerSpeedManager PointerSpeed { get; }
    /// <summary>Windows UI hub: copied files reach the other computer as SMB paths (null headless / on Linux).</summary>
    public FileClipboardBridge? FileClipboard { get; }
    /// <summary>平板独立硬件光标零延迟直传引擎（绕过视频编解码管线，毫秒级在平板绘制真实光标）。</summary>
    public TabletCursorStreamer? TabletCursor { get; }
    /// <summary>单屏 Win+D（Windows）：仅最小化/恢复当前鼠标所在显示器的窗口。</summary>
    public PerMonitorShowDesktop? PerMonitorShowDesktop { get; }
    /// <summary>Windows 无线低延迟与 USB RNDIS 默认路由保护。</summary>
    public NetworkLowLatencyGuard? NetworkGuard { get; }
    /// <summary>平板 USB RNDIS/NCM 自动无感有线串流守护。</summary>
    public UsbTabletNetworkGuardian? UsbTabletGuardian { get; }

    public event Action? Changed;
    /// <summary>A Moonlight client started pairing with an instance and Sunshine is waiting for the PIN.</summary>
    public event Action<PairingRequest>? PairingRequested;

    public bool Headless { get; }

    public Hub(bool headless = false)
    {
        Headless = headless;
        Paths.EnsureDataDirs();
        Settings = HubSettings.Load();
        State = HubState.Load();
        Trust = new HubTrustStore();
        Handshake = new HandshakeService(Trust);
        Vdd = new ParsecVdd { PingIntervalMs = Settings.VddPingMs };
        Instances = new SunshineInstanceManager(Settings);
        Engine = new ProfileEngine(Settings, State, Vdd, Instances);
        VirtualDisplays = new VirtualDisplayManager(Settings,
        [
            new IddVirtualDisplayBackend(),
            new ParsecVddBackend(Vdd, () => Engine.Driver)
        ]);
        Engine.AttachVirtualDisplayManager(VirtualDisplays);
        Pairing = new PairingMonitor(Settings, Instances);
        Pairing.PairingRequested += req => { try { PairingRequested?.Invoke(req); } catch { } Changed?.Invoke(); };
        Pairing.PairingFinished += (_, _, ok, _) =>
        {
            if (ok) SyncStreamingTrustSilently();
            Changed?.Invoke();
        };
        Pairing.ClientModeRequested += OnClientModeRequested;
        Pairing.ClientConnectionChanged += (instanceId, connected) =>
        {
            if (OperatingSystem.IsWindows())
            {
                TabletCursor?.InvalidateTarget();
                if (connected) ScheduleAutoWakeVirtualDisplay(instanceId, "Sunshine 客户端连接");
            }
            Changed?.Invoke();
        };
        Deskflow = new DeskflowManager();
        Input = new InputHub(Settings, Trust, Deskflow);
        PointerSpeed = new PointerSpeedManager(Settings, Deskflow);
        Input.Native.RemoteScreenChanged += PointerSpeed.SetNativeRemoteScreen;
        Input.Native.RemoteSpeedMultiplierProvider = PointerSpeed.GetPeerMultiplier;
        Standby = new StandbyPrompter(
            Settings, Instances, Engine, Pairing, () => ActiveProfile,
            isTransportAlive: _ => TabletCursor?.TabletOverlayConfirmed == true);
        Standby.Requested += _ => Changed?.Invoke();
        Standby.Resolved += (_, _) => Changed?.Invoke();
        Watchdog = new Watchdog(
            Settings, State, Vdd, Instances, Engine,
            subscribeSystemEvents: !headless && OperatingSystem.IsWindows(),
            isIdleDetachSuppressed: Standby.IsSuppressed,
            triggerIdleAutoStandby: Standby.TriggerIdleAutoStandby);
        Trust.Changed += () => Changed?.Invoke();
        Handshake.SessionChanged += () => Changed?.Invoke();
        Input.Changed += () => Changed?.Invoke();
        Deskflow.Changed += () => Changed?.Invoke();
        if (!headless && OperatingSystem.IsWindows())
        {
            Func<bool> isOnRemotePeer = () =>
                Input.ActiveEngineMode == InputEngineMode.Native
                    ? Input.Native.IsControllingRemote
                    : PointerSpeed.CurrentKey.StartsWith("peer:", StringComparison.OrdinalIgnoreCase);
            FileClipboard = new FileClipboardBridge(Deskflow);
            TabletCursor = new TabletCursorStreamer(Settings, Instances, isOnRemotePeer);
            Engine.AttachTransportAliveCheck(_ => TabletCursor?.TabletOverlayConfirmed == true);
            TabletCursor.TabletConnected += ip => ScheduleAutoWakeVirtualDisplayForIp(ip, "平板硬件光标握手");
            TabletCursor.TabletDetached += (ip, screenOff) =>
            {
                if (screenOff) Standby.HandleTabletScreenOff(ip);
            };
            PerMonitorShowDesktop = new PerMonitorShowDesktop(isOnRemotePeer);
            Input.Native.RemoteScreenChanged += _ => TabletCursor?.WakeImmediate();
            NetworkGuard = new NetworkLowLatencyGuard();
            UsbTabletGuardian = new UsbTabletNetworkGuardian(
                Settings, Instances, NetworkGuard,
                getCursorLastAckIp: () => TabletCursor?.LastAckIp,
                suppressStandbyPrompt: Standby.SuppressAll);
            // monitors and their scale may have changed: the per-screen pointer speeds are recomputed
            try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged; }
            catch (Exception ex) { Log.Warn("注册显示变化事件失败: " + ex.Message); }
        }

        Vdd.StateChanged += () => Changed?.Invoke();
        Instances.Changed += () => Changed?.Invoke();
        Engine.Applied += () => Changed?.Invoke();
        Watchdog.Ticked += () => Changed?.Invoke();

        // restore what the last apply wrote so that any code path (CLI included) regenerates the same config
        foreach (var rt in Instances.All)
        {
            RestoreInstanceTarget(rt, State, ActiveProfile);
        }
        Current = this;
    }

    public Profile? ActiveProfile => Settings.Profile(State.ActiveProfileId) ?? Settings.Profile(Settings.ActiveProfileId);

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        PointerSpeed.Invalidate();
        VirtualDisplays.InvalidateCache();
        ParsecVdd.InvalidateDeviceStateCache();
        PeerLink.InvalidateMonitorCache();
        if (OperatingSystem.IsWindows()) TabletCursor?.InvalidateTarget();
    }

    /// <summary>恢复实例目标；仅主屏或目标缺失时丢弃历史虚拟屏模式，避免后续重写配置时带回旧分辨率。</summary>
    /// <param name="runtime">需要恢复目标和显示设备配置的实例。</param>
    /// <param name="state">上次保存的实例输出目标及显示设备配置。</param>
    /// <param name="profile">当前方案；仅物理主屏方案禁止恢复虚拟屏模式。</param>
    private static void RestoreInstanceTarget(InstanceRuntime runtime, HubState state, Profile? profile)
    {
        var outputId = state.InstanceOutputIds.GetValueOrDefault(runtime.Spec.Id, string.Empty);
        runtime.DesiredOutputId = profile?.Mode == ProfileMode.MainOnly || string.IsNullOrWhiteSpace(outputId) ? string.Empty : outputId;
        runtime.DesiredDd = profile is { IdleOff: true, Mode: ProfileMode.Extend or ProfileMode.VirtualOnly } && runtime.DesiredOutputId.Length > 0
            ? state.InstanceDd.GetValueOrDefault(runtime.Spec.Id) ?? DdOptions.Disabled
            : DdOptions.Disabled;
    }

    private void ScheduleAutoWakeVirtualDisplayForIp(IPAddress ip, string reason)
    {
        var profile = ActiveProfile;
        if (profile is not { IdleOff: true, Mode: ProfileMode.Extend or ProfileMode.VirtualOnly }) return;
        var candidates = profile.VirtualDisplays.Take(profile.VirtualCount).Where(v => v.InstanceId > 0).ToList();
        if (candidates.Count == 0) return;

        var ipStr = ip.ToString();
        var matching = candidates
            .Where(v =>
            {
                var spec = Settings.Instance(v.InstanceId);
                return spec != null && Instances.StreamingClientAddresses(spec)
                    .Any(a => string.Equals(a, ipStr, StringComparison.OrdinalIgnoreCase));
            })
            .ToList();
        var targets = matching.Count > 0 ? matching : candidates.Count == 1 ? candidates : [];
        foreach (var target in targets)
            ScheduleAutoWakeVirtualDisplay(target.InstanceId, reason);
    }

    private void ScheduleAutoWakeVirtualDisplay(int instanceId, string reason)
    {
        if (!OperatingSystem.IsWindows() || instanceId <= 0) return;
        _ = Task.Run(async () =>
        {
            // 给 Sunshine 原生 ensure_active 1.2s 时间优先唤醒，避免竞态
            await Task.Delay(1200).ConfigureAwait(false);
            try
            {
                await Engine.EnsureVirtualDisplayActiveForInstanceAsync(instanceId, reason).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"实例 {instanceId} 自动唤醒虚拟副屏异常: {ex.Message}");
            }
        });
    }

    /// <summary>React immediately when a client launches a stream with a specific mode (the watchdog also covers this on its 5 s tick).</summary>
    private void OnClientModeRequested(int instanceId, ClientMode mode, bool sops)
    {
        State.LastClientMode[instanceId] = mode;
        State.LastClientFps[instanceId] = mode.Fps;
        State.Save();
        if (Engine.IsBusy) return;
        _ = Task.Run(() =>
        {
            try
            {
                var r = Engine.ApplyClientMode(instanceId, mode);
                if (r == true) Changed?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Warn("按客户端请求调整虚拟屏失败: " + ex.Message);
            }
        });
    }

    /// <summary>Opens the driver, adopts running instances and (optionally) re-applies the active profile.</summary>
    public async Task StartupAsync(bool autoApply)
    {
        if (!OperatingSystem.IsWindows())
        {
            // Linux 端同样启用统一信任与原生/兼容键鼠互通
            Log.Info($"Moonlight Hub 启动 (Linux, exe={Paths.ExePath}, 数据目录={Paths.DataDir}, 指纹={Trust.KeyFingerprint})");
            Paths.PruneLogs();
            if (!Headless) Input.Start();
            Changed?.Invoke();
            return;
        }
        Log.Info($"Moonlight Hub 启动 (exe={Paths.ExePath}, 信任指纹={Trust.KeyFingerprint}, 虚拟屏后端={VirtualDisplays.ActiveBackendName}, 键鼠引擎={Input.EngineMode})");
        var pruned = Paths.PruneLogs();
        if (pruned > 0) Log.Info($"已清理 {pruned} 个超过 14 天的日志文件");
        if (Settings.VirtualDisplayBackend != VirtualDisplayBackendKind.PhysicalOnly &&
            !Engine.UsesOpenIdd &&
            (State.ExpectedVirtualDisplays > 0 || (ActiveProfile?.VirtualCount ?? 0) > 0))
        {
            var driver = Engine.Driver.EnsureReady();
            if (driver.Ok) Log.Info("启动时虚拟屏检查: " + driver.Message);
            else Log.Info("启动时虚拟屏未就绪（将按配置保持物理屏可用）: " + driver.Message);
        }
        else if (Settings.VirtualDisplayBackend != VirtualDisplayBackendKind.PhysicalOnly && !Engine.UsesOpenIdd && ParsecVdd.IsDriverPresent() && !Vdd.Open())
        {
            Log.Warn(Vdd.LastError ?? "兼容虚拟屏驱动打开失败");
        }

        foreach (var rt in Instances.All)
        {
            RestoreInstanceTarget(rt, State, ActiveProfile);
            if (rt.Spec.Enabled && Instances.Adopt(rt.Spec))
            {
                Log.Info($"接管已运行的实例 {rt.Spec.Id} (pid {rt.Pid})");
            }
        }
        await Instances.PollAsync().ConfigureAwait(false);

        if (autoApply && Settings.AutoApplyOnStart)
        {
            var profile = ActiveProfile;
            if (profile != null)
            {
                Log.Info($"启动时自动应用方案「{profile.Name}」(延迟 {Settings.StartupDelaySeconds}s)");
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(Settings.StartupDelaySeconds, 0, 120))).ConfigureAwait(false);
                if (Settings.VirtualDisplayBackend != VirtualDisplayBackendKind.PhysicalOnly && (Engine.UsesOpenIdd || Engine.Driver.CanApply(profile)))
                {
                    await Engine.ApplyAsync(profile, automatic: true).ConfigureAwait(false);
                }
                else if (Settings.AutoFallbackToPhysical)
                {
                    await Engine.ApplyPhysicalFallbackAsync(VirtualDisplays.CurrentSummary().Summary).ConfigureAwait(false);
                }
                else
                {
                    Watchdog.DeferStartup(profile);
                }
            }
        }
        if (Settings.WatchdogEnabled) Watchdog.Start();
        if (!Headless) Pairing.Start();
        if (!Headless) Input.Start();
        if (!Headless) PointerSpeed.Start();
        if (OperatingSystem.IsWindows())
        {
            NetworkGuard?.Start();
            FileClipboard?.Start();
            TabletCursor?.Start();
            UsbTabletGuardian?.Start();
            ApplyPerMonitorShowDesktopSetting();
        }
        Changed?.Invoke();
    }

    /// <summary>根据当前设置实时启停单屏 Win+D 钩子。</summary>
    public void ApplyPerMonitorShowDesktopSetting()
    {
        if (!OperatingSystem.IsWindows() || PerMonitorShowDesktop == null) return;
        if (Settings.PerMonitorShowDesktop) PerMonitorShowDesktop.Start();
        else PerMonitorShowDesktop.Stop();
    }

    /// <summary>根据当前设置立即唤醒平板 USB 有线串流守护。</summary>
    public void ApplyAutoUsbTabletSetting()
    {
        if (!OperatingSystem.IsWindows()) return;
        UsbTabletGuardian?.Wake();
    }

    /// <summary>两台电脑完成 6 位牵手后触发：刷新键鼠引擎与界面状态。</summary>
    /// <param name="remoteHost">新牵手的对端 IP。</param>
    /// <param name="peerName">对端电脑显示名。</param>
    internal void OnPeerHandshaked(string remoteHost, string peerName)
    {
        Log.Info($"统一牵手完成: 已与 {peerName} ({remoteHost}) 共享统一密钥（指纹 {Trust.KeyFingerprint}）");
        if (Input.ActiveEngineMode == InputEngineMode.Native
            && Input.Legacy.Status.MainCores == 0
            && Input.EffectiveRole != DeskflowRole.Off)
            _ = Input.Native.SetRoleAsync(Input.EffectiveRole, remoteHost);
        Changed?.Invoke();
    }

    /// <summary>同步各 Sunshine 通道中已配对的投屏客户端证书。</summary>
    public (int MergedDevices, int UpdatedFiles) SyncStreamingTrustSilently()
    {
        try
        {
            var paths = Instances.All.Select(r => r.StatePath).ToList();
            return HandshakeService.SyncStreamingClientTrust(paths);
        }
        catch (Exception ex)
        {
            Log.Debug("同步多通道投屏客户端信任失败: " + ex.Message);
            return (0, 0);
        }
    }

    /// <summary>Disables the legacy scheduled tasks and takes over their Sunshine process.</summary>
    public async Task<List<string>> TakeOverLegacyAsync()
    {
        var notes = new List<string>();
        foreach (var name in TaskSchedulerHelper.LegacyTaskNames)
        {
            var info = TaskSchedulerHelper.Query(name);
            if (!info.Exists) continue;
            var end = TaskSchedulerHelper.End(name);
            var dis = TaskSchedulerHelper.Disable(name);
            notes.Add($"{name}: 结束={(end.Ok ? "ok" : "跳过")} 禁用={(dis.Ok ? "ok" : dis.Message.Trim())}");
            Log.Info("旧任务处理: " + notes[^1]);
        }
        await Instances.StopAllSunshineProcessesAsync().ConfigureAwait(false);
        Settings.LegacyTasksTakenOver = true;
        Settings.Save();
        Changed?.Invoke();
        return notes;
    }

    /// <summary>Re-enables the legacy tasks and stops the hub-managed instances (rollback path).</summary>
    public async Task<List<string>> RestoreLegacyAsync()
    {
        var notes = new List<string>();
        Watchdog.Stop();
        foreach (var rt in Instances.All)
        {
            if (rt.IsAlive) await Instances.StopAsync(rt.Spec).ConfigureAwait(false);
        }
        foreach (var name in new[] { "Moonlight Parsec Display Controller", "Sunshine Connection Guard", "Sunshine User Session" })
        {
            if (!TaskSchedulerHelper.Query(name).Exists) continue;
            var en = TaskSchedulerHelper.Enable(name);
            notes.Add($"{name}: 启用={(en.Ok ? "ok" : en.Message.Trim())}");
        }
        var run = TaskSchedulerHelper.Run("Sunshine User Session");
        notes.Add("Sunshine User Session: 运行=" + (run.Ok ? "ok" : run.Message.Trim()));
        Settings.LegacyTasksTakenOver = false;
        Settings.Save();
        Log.Info("已恢复旧的自启动任务: " + string.Join("; ", notes));
        Changed?.Invoke();
        return notes;
    }

    /// <summary>IPv4 addresses a Moonlight client could use, most useful first.</summary>
    public static List<(string Address, string Interface)> GetHostAddresses()
    {
        var list = new List<(string, string, int)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = addr.Address.ToString();
                    if (ip.StartsWith("169.254.")) continue;
                    var desc = nic.Description;
                    var rank = desc.Contains("RNDIS", StringComparison.OrdinalIgnoreCase) || desc.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase) || desc.Contains("Samsung", StringComparison.OrdinalIgnoreCase) ? 0
                        : nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1
                        : nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet && !desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) && !desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ? 2
                        : 5;
                    list.Add((ip, nic.Name, rank));
                }
            }
        }
        catch { }
        return list.OrderBy(t => t.Item3).Select(t => (t.Item1, t.Item2)).ToList();
    }

    public void Dispose()
    {
        if (!Headless && OperatingSystem.IsWindows())
        {
            try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        }
        if (OperatingSystem.IsWindows())
        {
            UsbTabletGuardian?.Dispose();
            PerMonitorShowDesktop?.Dispose();
            TabletCursor?.Dispose();
            FileClipboard?.Dispose();
            NetworkGuard?.Dispose();
        }
        Standby.Dispose();
        PointerSpeed.Dispose();
        Input.Dispose();
        Deskflow.Dispose();
        Pairing.Dispose();
        Watchdog.Dispose();
        Vdd.Dispose();
    }
}
