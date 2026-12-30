using MoonlightHub.Native;

namespace MoonlightHub.Core;

public sealed class ApplyResult
{
    public bool Success { get; set; } = true;
    public List<string> Steps { get; } = new();
    public string Summary { get; set; } = string.Empty;
    public List<DisplayInfo> Displays { get; set; } = new();
}

/// <summary>
/// Turns a <see cref="Profile"/> into reality: virtual displays (Parsec VDD), Windows display layout, and one
/// Sunshine instance per streamed display. Only one apply/repair runs at a time.
/// </summary>
public sealed class ProfileEngine
{
    private readonly HubSettings _settings;
    private readonly HubState _state;
    private readonly ParsecVdd _vdd;
    private readonly SunshineInstanceManager _instances;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly SemaphoreSlim _contentScaleChanges = new(1, 1);
    private VirtualDisplayManager? _virtualDisplays;
    private Func<int, bool>? _isTransportAlive;

    internal VddRecovery Driver { get; }

    /// <summary>挂载驱动无关虚拟屏管理器，使开源 IddCx (MttVDD) 成为与 Parsec 对等的第一公民后端。</summary>
    /// <param name="manager">虚拟屏管理器。</param>
    public void AttachVirtualDisplayManager(VirtualDisplayManager manager) => _virtualDisplays = manager;

    /// <summary>注入独立传输层存活检测（如平板硬件光标回执），防止日志噪音误判空闲而停用正在串流的虚拟副屏。</summary>
    /// <param name="isTransportAlive">传入实例编号，返回该实例关联的客户端传输通道是否仍存活。</param>
    public void AttachTransportAliveCheck(Func<int, bool> isTransportAlive) => _isTransportAlive = isTransportAlive;

    /// <summary>当前生效的虚拟屏后端是否为内置开源 IddCx (MttVDD，无需 Parsec / 无需保活)。</summary>
    public bool UsesOpenIdd => _virtualDisplays?.SelectActiveBackend() is IddVirtualDisplayBackend;

    private IddVirtualDisplayBackend? ActiveOpenIdd => _virtualDisplays?.SelectActiveBackend() as IddVirtualDisplayBackend;

    private bool IsManagedVirtual(DisplayInfo d) => UsesOpenIdd ? d.IsOpenIddVirtual : d.IsParsec;

    public ProfileEngine(HubSettings settings, HubState state, ParsecVdd vdd, SunshineInstanceManager instances)
        : this(settings, state, vdd, instances, new VddRecovery(settings, vdd, TimeProvider.System)) { }

    internal ProfileEngine(HubSettings settings, HubState state, ParsecVdd vdd, SunshineInstanceManager instances, VddRecovery driver)
    {
        _settings = settings;
        _state = state;
        _vdd = vdd;
        _instances = instances;
        Driver = driver;
    }

    public bool IsBusy => _busy.CurrentCount == 0;
    public DateTime LastExplicitApplyUtc { get; private set; }
    public string CurrentStep { get; private set; } = string.Empty;
    public event Action<string>? Progress;
    public event Action? Applied;

    /// <summary>True when the instance's Sunshine config rotates the stream for portrait clients (windows_client_pre_rotation != 0).</summary>
    private bool PreRotationEnabled(int instanceId)
    {
        var spec = _settings.Instance(instanceId);
        if (spec == null) return false;
        try
        {
            var cfg = _instances.ReadConfig(spec);
            return cfg.TryGetValue("windows_client_pre_rotation", out var v) && v.Trim() != "0";
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Host-side resolution for a client request: portrait requests become landscape when Sunshine pre-rotates.</summary>
    public (int Width, int Height) HostResolutionFor(int instanceId, ClientMode mode)
    {
        if (mode.Height > mode.Width && PreRotationEnabled(instanceId)) return (mode.Height, mode.Width);
        return (mode.Width, mode.Height);
    }

    /// <summary>Resolution for a virtual display: the client's requested size (if that mode exists on the display) else the profile value.</summary>
    private (int Width, int Height) ResolveResolution(Profile profile, VirtualDisplaySpec spec, string? gdiName)
        => ResolveOutputResolution(profile, spec, gdiName);

    /// <summary>串流输出尺寸与渲染尺寸分开，重连不会把自定义画面大小覆盖。</summary>
    private (int Width, int Height) ResolveOutputResolution(Profile profile, VirtualDisplaySpec spec, string? gdiName)
    {
        if (profile.AutoMatchClientResolution && spec.InstanceId > 0 && _state.LastClientMode.TryGetValue(spec.InstanceId, out var mode) && mode.Width > 0 && mode.Height > 0)
        {
            var (w, h) = HostResolutionFor(spec.InstanceId, mode);
            if (string.IsNullOrWhiteSpace(gdiName) || DisplayManager.GetModes(gdiName, w, h).Any(m => m.Orientation == 0)) return (w, h);
        }
        return (spec.Width, spec.Height);
    }

    /// <param name="profile">正在应用的方案。</param>
    /// <param name="spec">独立虚拟屏设置。</param>
    /// <param name="display">当前显示器快照，可为空。</param>
    public (int Width, int Height) TargetResolution(Profile profile, VirtualDisplaySpec spec, DisplayInfo? display)
        => ResolveResolution(profile, spec, display?.GdiName);

    /// <summary>
    /// Target refresh rate for a virtual display. The profile value is the floor, "follow client fps" raises it to the
    /// client's frame rate and the compose override raises it further; the result is snapped to a rate the driver has
    /// (registered in the registry or exposed by Windows right now): the exact rate, else the smallest multiple of it,
    /// else the next higher rate, else the highest one available.
    /// </summary>
    private int ResolveHz(Profile profile, VirtualDisplaySpec spec, string? gdiName, int width, int height)
        => SnapHz(DesiredHz(profile, spec), KnownRates(spec.Slot, gdiName, width, height));

    /// <summary>The rate the user configured themselves (profile value raised by the compose override), independent of any client.</summary>
    private static int ExplicitHz(Profile profile, VirtualDisplaySpec spec)
        => profile.ComposeRefreshRate > 0 ? Math.Max(profile.ComposeRefreshRate, spec.RefreshRate) : Math.Max(1, spec.RefreshRate);

    /// <summary>
    /// Refresh rates the driver really publishes for a slot at a resolution. Read from Windows while the display is on;
    /// remembered in the state file so a stand-by display can be configured without switching it on; before the first
    /// observation the registry table is the best guess. Registered-but-unpublished rates are deliberately excluded:
    /// asking Windows or Sunshine for one of those fails (a failed Sunshine display config lands the session on the
    /// primary display) — they become usable after the re-plug that NeedsReplug() schedules.
    /// </summary>
    private List<int> KnownRates(int slot, string? gdiName, int width, int height)
    {
        var key = $"{slot}:{width}x{height}";
        if (!string.IsNullOrEmpty(gdiName))
        {
            var rates = ParsecModes.ExposedRates(gdiName, width, height);
            if (rates.Count > 0)
            {
                lock (_state)
                {
                    if (!_state.ExposedRates.TryGetValue(key, out var old) || !old.SequenceEqual(rates))
                    {
                        _state.ExposedRates[key] = rates;
                        _state.Save();
                    }
                }
                return rates;
            }
        }
        lock (_state)
        {
            if (_state.ExposedRates.TryGetValue(key, out var cached) && cached.Count > 0) return cached.ToList();
        }
        return ParsecModes.RegisteredRates(width, height);
    }

    private int DesiredHz(Profile profile, VirtualDisplaySpec spec)
    {
        var hz = Math.Max(1, spec.RefreshRate);
        var clientFps = ClientFps(spec);
        if (profile.MatchClientFps && clientFps > 0) hz = Math.Max(hz, clientFps);
        if (profile.ComposeRefreshRate > 0) hz = Math.Max(profile.ComposeRefreshRate, hz);
        return hz;
    }

    /// <summary>Frame rate the client of this display's instance asked for last (0 = unknown).</summary>
    private int ClientFps(VirtualDisplaySpec spec)
    {
        if (spec.InstanceId <= 0) return 0;
        if (_state.LastClientMode.TryGetValue(spec.InstanceId, out var mode) && mode.Fps > 0) return mode.Fps;
        if (_state.LastClientFps.TryGetValue(spec.InstanceId, out var f) && f > 0) return f;
        return 0;
    }

    public static int SnapHz(int desired, IReadOnlyCollection<int> available)
    {
        if (available.Count == 0 || available.Contains(desired)) return desired;
        var multiple = available.Where(r => r > desired && r % desired == 0).OrderBy(r => r).FirstOrDefault();
        if (multiple > 0) return multiple;
        var higher = available.Where(r => r > desired).OrderBy(r => r).FirstOrDefault();
        return higher > 0 ? higher : available.Max();
    }

    /// <summary>Refresh rate the engine will set for this spec (used by the watchdog's layout check and the UI).</summary>
    public int TargetHz(Profile profile, VirtualDisplaySpec spec, DisplayInfo? display)
    {
        var (w, h) = ResolveResolution(profile, spec, display?.GdiName);
        return ResolveHz(profile, spec, display?.GdiName, w, h);
    }

    private int ResolveHz(Profile profile, VirtualDisplaySpec spec, string? gdiName)
    {
        var (w, h) = ResolveResolution(profile, spec, gdiName);
        return ResolveHz(profile, spec, gdiName, w, h);
    }

    /// <summary>
    /// Applies the client's requested stream mode to the virtual display an instance streams (resolution + refresh rate).
    /// Returns null when nothing had to change, false when the required mode is not available on the display.
    /// </summary>
    /// <param name="instanceId">请求串流的 Sunshine 实例编号。</param>
    /// <param name="mode">客户端请求的分辨率及帧率。</param>
    public bool? ApplyClientMode(int instanceId, ClientMode mode)
    {
        // 与方案切换/重新插拔互斥，避免检查完目标后又被另一个操作移除。
        if (!_busy.Wait(0)) return null;
        try { return ApplyClientModeCore(instanceId, mode); }
        finally { _busy.Release(); }
    }

    /// <summary>在持有方案锁时匹配客户端模式，仅修改独立的虚拟屏。</summary>
    /// <param name="instanceId">请求串流的 Sunshine 实例编号。</param>
    /// <param name="mode">客户端请求的分辨率及帧率。</param>
    private bool? ApplyClientModeCore(int instanceId, ClientMode mode)
    {
        if (!_state.InstanceOutputIds.TryGetValue(instanceId, out var outputId) || string.IsNullOrWhiteSpace(outputId)) return null;
        var profile = _settings.Profile(_state.ActiveProfileId);
        if (profile == null || profile.Mode is ProfileMode.MainOnly or ProfileMode.Clone || (!profile.MatchClientFps && !profile.AutoMatchClientResolution)) return null;
        var spec = profile.VirtualDisplays.FirstOrDefault(v => v.InstanceId == instanceId);
        if (spec == null) return null;
        var displays = DisplayManager.Enumerate();
        var display = displays.FirstOrDefault(d => d.Active && d.SunshineDeviceId.Equals(outputId, StringComparison.OrdinalIgnoreCase));
        if (display == null || !IsManagedVirtual(display) || !display.IsReady) return null;
        if (DisplayManager.ValidateLayoutTargets(new[] { new LayoutItem(display) }, displays) is { } targetError)
        {
            Log.Warn("拒绝匹配客户端显示模式: " + targetError);
            return false;
        }

        var (w, h) = ResolveResolution(profile, spec, display.GdiName);
        var hz = ResolveHz(profile, spec, display.GdiName, w, h);
        if (display.Width == w && display.Height == h && Math.Abs(display.RefreshRate - hz) <= 1) return null;

        if (profile.IdleOff && profile.Mode is ProfileMode.Extend or ProfileMode.VirtualOnly)
        {
            // Sunshine's display-device module owns the mode while a session runs; only keep its manual resolution current.
            var dd = ComputeDd(profile, spec, display.GdiName);
            var rt = _instances.Get(_settings.Instance(instanceId)!);
            if (rt.DesiredDd != dd)
            {
                _instances.EnsureConfig(_settings.Instance(instanceId)!, outputId, dd, out _);
                _state.InstanceDd[instanceId] = dd;
                _state.Save();
                Log.Info($"实例 {instanceId} 的 Sunshine 显示设备配置改为 {dd}，将在实例空闲时重启生效");
            }
            return null;
        }

        if (!DisplayManager.HasMode(display.GdiName, w, h, hz))
        {
            if (ParsecModes.RegisteredRates(w, h).Contains(hz))
            {
                // registered but not published yet: the driver needs a re-plug, which must wait until nobody streams
                RequestReplug(display.ParsecSlot, $"模式 {w}x{h}@{hz} 已注册但驱动尚未发布");
                return false;
            }
            var (cw, ch) = HostResolutionFor(instanceId, mode);
            Log.Info($"客户端请求 {mode}（虚拟屏应为 {cw}x{ch}@{mode.Fps}），但 {display.GdiName} 没有这个模式。可在“虚拟屏”页注册自定义模式 {cw}x{ch}@{mode.Fps}");
            return false;
        }
        var r = DisplayManager.ApplyLayout(new[] { new LayoutItem(display) { Width = w, Height = h, RefreshRate = hz } });
        Log.Info($"客户端请求 {mode}，虚拟屏 {display.GdiName} 从 {display.ModeText} 切换到 {w}x{h}@{hz}Hz{(r.Success ? "成功" : "失败")}: {r}");
        return r.Success;
    }

    /// <summary>Refresh-rate-only variant kept for logs without the mode line (older Sunshine builds).</summary>
    public bool? ApplyClientFps(int instanceId, int fps)
    {
        var known = _state.LastClientMode.GetValueOrDefault(instanceId);
        var mode = known != null ? known with { Fps = fps } : new ClientMode(0, 0, fps);
        if (mode.Width == 0)
        {
            // no resolution knowledge: fall back to the profile resolution
            _state.LastClientFps[instanceId] = fps;
            var profile = _settings.Profile(_state.ActiveProfileId);
            var spec = profile?.VirtualDisplays.FirstOrDefault(v => v.InstanceId == instanceId);
            if (spec == null) return null;
            mode = new ClientMode(spec.Width, spec.Height, fps);
        }
        return ApplyClientMode(instanceId, mode);
    }

    /// <summary>Display-device options for the Sunshine instance streaming <paramref name="spec"/> under <paramref name="profile"/>.</summary>
    public DdOptions ComputeDd(Profile profile, VirtualDisplaySpec spec, string? gdiName)
    {
        if (!profile.IdleOff || profile.Mode is ProfileMode.Clone or ProfileMode.MainOnly) return DdOptions.Disabled;
        var (w, h) = ResolveResolution(profile, spec, gdiName);
        // 新模式尚未发布时继续使用已发布的输出尺寸，避免 Sunshine 回退到物理主屏。
        if (spec.ContentScalePercent != 100 && !string.IsNullOrEmpty(gdiName) &&
            !DisplayManager.GetModes(gdiName, w, h).Any(m => m.Orientation == 0))
        {
            var current = DisplayManager.Enumerate().FirstOrDefault(d => d.GdiName == gdiName && IsManagedVirtual(d) && d.IsReady);
            (w, h) = current != null ? (current.Width, current.Height) : ResolveOutputResolution(profile, spec, gdiName);
        }
        var hz = ResolveHz(profile, spec, gdiName, w, h);
        // "automatic" makes Sunshine ask the driver for the client's fps itself; that is only safe when the rate we
        // resolved is exactly that fps (the mode exists and nothing raises it). Otherwise pin the resolved rate so the
        // driver is never asked for a mode it does not have (the session would start on the primary display).
        var clientFps = ClientFps(spec);
        int? manualHz = profile.MatchClientFps && clientFps > 0 && hz == clientFps ? null : hz;
        var configuration = profile.Mode == ProfileMode.VirtualOnly ? "ensure_only_display" : "ensure_active";
        // Extend: always keep the session and display on disconnect so MoonlightHub owns the exact timeout
        // (1-minute auto-close on regular disconnect, ~1s fast-close on explicit screen-off MHCD reason=1).
        // VirtualOnly keeps reverting on disconnect because physical displays are off there.
        var keepOnDisconnect = profile.Mode == ProfileMode.Extend;
        return new DdOptions(configuration, w, h, manualHz, RevertOnDisconnect: !keepOnDisconnect, RevertDelayMs: keepOnDisconnect ? 500 : 3000);
    }

    /// <summary>Switches an idle virtual display off (keeps it connected). Returns true when something was detached.</summary>
    public bool DetachIdleVirtualDisplay(DisplayInfo display, string reason)
    {
        if (!display.Active || !display.IsVirtual) return false;
        var r = DisplayManager.ApplyLayout(new[] { new LayoutItem(display) { Attached = false } });
        Log.Info($"副屏待机: 停用 {display.GdiName}{(r.Success ? "成功" : "失败")}（{reason}）: {r}");
        return r.Success;
    }

    /// <summary>纯内存判定：平板连接后是否应由 Hub 兜底唤醒处于待机状态的虚拟副屏（供单元测试验证）。</summary>
    internal static bool ShouldAutoWakeStandbyVirtualDisplay(
        bool idleOff,
        ProfileMode mode,
        bool hasVirtualDisplay,
        bool isDisplayActiveAndReady,
        bool isClientStreamingOrAlive)
        => idleOff
            && mode is ProfileMode.Extend or ProfileMode.VirtualOnly
            && hasVirtualDisplay
            && !isDisplayActiveAndReady
            && isClientStreamingOrAlive;

    /// <summary>
    /// 客户端连接后的双保险自动唤醒：若对应虚拟副屏仍处于待机（未激活），则立即启用并恢复布局与 DPI；
    /// 若已处于激活就绪状态则直接返回 true（零闪烁、零干扰）。
    /// </summary>
    /// <param name="instanceId">已连接的 Sunshine 实例编号。</param>
    /// <param name="reason">触发来源说明（用于日志）。</param>
    public async Task<bool> EnsureVirtualDisplayActiveForInstanceAsync(int instanceId, string reason)
    {
        var profile = _settings.Profile(_state.ActiveProfileId);
        if (profile is not { IdleOff: true, Mode: ProfileMode.Extend or ProfileMode.VirtualOnly }) return false;
        var spec = profile.VirtualDisplays.Take(profile.VirtualCount).FirstOrDefault(v => v.InstanceId == instanceId);
        if (spec == null) return false;

        var displays = DisplayManager.Enumerate();
        var d = displays.FirstOrDefault(x => IsManagedVirtual(x) && x.ParsecSlot == spec.Slot);
        if (d is { Active: true, IsReady: true }) return true;
        if (!ShouldAutoWakeStandbyVirtualDisplay(
                profile.IdleOff,
                profile.Mode,
                hasVirtualDisplay: d != null,
                isDisplayActiveAndReady: d is { Active: true, IsReady: true },
                isClientStreamingOrAlive: IsInstanceStreaming(instanceId)))
            return false;

        if (!await _busy.WaitAsync(0).ConfigureAwait(false)) return false;
        try
        {
            displays = DisplayManager.Enumerate();
            d = displays.FirstOrDefault(x => IsManagedVirtual(x) && x.ParsecSlot == spec.Slot);
            if (d is { Active: true, IsReady: true }) return true;
            if (!ShouldAutoWakeStandbyVirtualDisplay(
                    profile.IdleOff,
                    profile.Mode,
                    hasVirtualDisplay: d != null,
                    isDisplayActiveAndReady: d is { Active: true, IsReady: true },
                    isClientStreamingOrAlive: IsInstanceStreaming(instanceId)))
                return false;

            var code = DisplayManager.ActivateDisplays([d!], displays);
            if (code != 0)
            {
                Log.Warn($"自动打开虚拟屏 #{spec.Slot + 1} 失败 ({code})（{reason}）");
                return false;
            }
            displays = DisplayManager.WaitFor(
                l => l.Any(x => IsManagedVirtual(x) && x.ParsecSlot == spec.Slot && x.IsReady),
                TimeSpan.FromSeconds(8));
            var ready = displays.FirstOrDefault(x => IsManagedVirtual(x) && x.ParsecSlot == spec.Slot && x.IsReady);
            if (ready == null)
            {
                Log.Warn($"自动打开虚拟屏 #{spec.Slot + 1} 超时未就绪（{reason}）");
                return false;
            }

            var result = new ApplyResult();
            if (profile.Mode == ProfileMode.Extend)
            {
                var primary = displays.FirstOrDefault(x => !x.IsVirtual && x.Active && x.Primary)
                    ?? displays.FirstOrDefault(x => !x.IsVirtual && x.Active);
                ApplyExtendLayout(result, profile, [spec], [ready], primary, displays);
            }
            else
            {
                var (rw, rh) = ResolveResolution(profile, spec, ready.GdiName);
                var hz = ResolveHz(profile, spec, ready.GdiName, rw, rh);
                var mode = PendingOrTargetMode(ready, rw, rh, hz, result, spec);
                var lr = DisplayManager.ApplyLayout([new LayoutItem(ready)
                {
                    Attached = true,
                    Primary = true,
                    Width = mode.Width,
                    Height = mode.Height,
                    RefreshRate = mode.RefreshRate,
                    Orientation = 0,
                    X = 0,
                    Y = 0
                }]);
                result.Success = lr.Success;
            }

            if (spec.WindowsScalePercent > 0)
            {
                var after = DisplayManager.Enumerate().FirstOrDefault(x => IsManagedVirtual(x) && x.ParsecSlot == spec.Slot && x.IsReady);
                if (after != null && PointerSpeedManager.GetWindowsScalePercent(after.GdiName) != spec.WindowsScalePercent)
                {
                    var dpi = DisplayDpiScale.TrySet(after, spec.WindowsScalePercent);
                    if (dpi.Ok) spec.ContentScaleCurrentDpiPercent = spec.WindowsScalePercent;
                }
            }

            Log.Info($"客户端已连接，自动打开待机中的虚拟屏 #{spec.Slot + 1}（{reason}，布局={(result.Success ? "ok" : "失败")}）");
            return result.Success;
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>
    /// Stores the current arrangement (virtual display positions into the active profile, physical display positions
    /// into the state) after the user rearranged displays in Windows settings. Refuses snapshots taken while Windows
    /// is mid-reconfiguration: a monitor hot-plug briefly leaves the virtual display alone at (0,0) as the primary,
    /// and remembering that is how the layout used to get "forgotten". Rules: a physical display must be active and
    /// primary, virtual displays must not overlap physical ones, and — unless <paramref name="force"/> (the user pressed
    /// "apply layout" in the hub) — the set of active displays must be the one the last apply produced.
    /// </summary>
    public bool RememberLayout(List<DisplayInfo> displays, bool force = false)
    {
        var profile = _settings.Profile(_state.ActiveProfileId);
        if (profile == null || !profile.RememberManualPosition || profile.Mode != ProfileMode.Extend) return false;
        var active = displays.Where(d => d.Active && d.IsReady).ToList();
        var physical = active.Where(d => !d.IsVirtual).ToList();
        if (physical.Count == 0 || !physical.Any(d => d.Primary))
        {
            Log.Info("忽略当前布局快照：没有激活的物理主屏（显示器可能正在重新连接）");
            return false;
        }
        if (!force)
        {
            // the physical displays must be the ones the apply saw (a monitor that dropped off the DP link changes the
            // set); virtual displays come and go with stand-by, so they are not part of this comparison
            var expected = _state.LastAppliedActiveIds;
            var current = physical.Select(d => d.SunshineDeviceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (expected.Count > 0 && !current.SetEquals(expected))
            {
                Log.Info($"忽略当前布局快照：激活的物理显示器与方案生效时不同（{string.Join(",", physical.Select(d => d.Label))}）");
                return false;
            }
        }
        foreach (var v in active.Where(d => IsManagedVirtual(d)))
        {
            if (physical.Any(p => Overlaps(v, p)))
            {
                Log.Info($"忽略当前布局快照：{v.GdiName} 与物理显示器重叠 ({v.PositionX},{v.PositionY})");
                return false;
            }
        }

        var changed = false;
        foreach (var spec in profile.VirtualDisplays)
        {
            var d = active.FirstOrDefault(x => IsManagedVirtual(x) && x.ParsecSlot == spec.Slot);
            if (d == null) continue;
            if (spec.Placement == Placement.Custom && spec.X == d.PositionX && spec.Y == d.PositionY) continue;
            spec.Placement = Placement.Custom;
            spec.X = d.PositionX;
            spec.Y = d.PositionY;
            changed = true;
            Log.Info($"记住虚拟屏 #{spec.Slot + 1} 的手动位置 ({d.PositionX},{d.PositionY})（方案「{profile.Name}」）");
        }
        foreach (var p in physical)
        {
            var key = p.SunshineDeviceId;
            if (string.IsNullOrEmpty(key)) continue;
            if (_state.PhysicalLayout.TryGetValue(key, out var old) && old.X == p.PositionX && old.Y == p.PositionY && old.Primary == p.Primary && old.Width == p.Width && old.Height == p.Height) continue;
            _state.PhysicalLayout[key] = new DisplayPlacement { X = p.PositionX, Y = p.PositionY, Width = p.Width, Height = p.Height, Primary = p.Primary, Label = p.Label };
            changed = true;
            Log.Info($"记住物理显示器 {p.Label} 的位置 ({p.PositionX},{p.PositionY}){(p.Primary ? " 主屏" : string.Empty)}");
        }
        if (changed)
        {
            _settings.Save();
            _state.Save();
        }
        return changed;
    }

    private static bool Overlaps(DisplayInfo a, DisplayInfo b)
        => a.PositionX < b.PositionX + b.Width && b.PositionX < a.PositionX + a.Width && a.PositionY < b.PositionY + b.Height && b.PositionY < a.PositionY + a.Height;

    /// <summary>热插拔稳定后只恢复记忆的坐标和主屏，不切换模式或重启串流实例。</summary>
    /// <param name="profile">提供虚拟屏位置记忆的当前扩展方案。</param>
    /// <param name="expectedIds">断开前的完整物理屏集合，子集期间不能覆盖它。</param>
    public LayoutResult RestoreRememberedPositions(Profile profile, IReadOnlyCollection<string> expectedIds)
    {
        var result = new LayoutResult();
        if (!_busy.Wait(0))
        {
            result.Messages.Add("等待正在进行的显示操作结束后恢复布局");
            return result;
        }
        try
        {
            var displays = DisplayManager.Enumerate();
            var specs = profile.VirtualDisplays.OrderBy(v => v.Slot).Take(profile.VirtualCount).ToList();
            var plan = DisplayReconnectLayout.Build(displays, expectedIds, _state.PhysicalLayout, specs);
            if (!plan.Ready) { result.Messages.Add(plan.Reason); return result; }
            if (plan.Changed)
            {
                result = DisplayManager.ApplyLayout(plan.Items);
                if (!result.Success) return result;
                Thread.Sleep(300);
                displays = DisplayManager.Enumerate();
                var verified = DisplayReconnectLayout.Build(displays, expectedIds, _state.PhysicalLayout, specs);
                if (!verified.Ready || verified.Changed)
                {
                    result.Success = false;
                    result.Messages.Add("显示器重连布局尚未稳定，稍后重试恢复");
                    return result;
                }
            }
            _state.LastAppliedActiveIds = displays.Where(d => d.IsReady && !d.IsVirtual).Select(d => d.SunshineDeviceId).ToList();
            _state.Save();
            result.Success = true;
            result.Messages.Add("已恢复显示器重连前的位置和主屏");
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Messages.Add("恢复显示器位置失败: " + ex.Message);
            return result;
        }
        finally { _busy.Release(); }
    }

    private void Step(ApplyResult result, string text)
    {
        CurrentStep = text;
        result.Steps.Add(text);
        Log.Info("[apply] " + text);
        try { Progress?.Invoke(text); } catch { }
    }

    /// <param name="profile">要应用的显示方案。</param>
    /// <param name="ct">用户取消操作的通知。</param>
    /// <param name="automatic">启动或守护自动修复，不能以缺屏子集覆盖重连前的完整目标。</param>
    public async Task<ApplyResult> ApplyAsync(Profile profile, CancellationToken ct = default, bool automatic = false)
    {
        if (!await _busy.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return new ApplyResult { Success = false, Summary = "另一个操作正在进行，请稍候" };
        }
        try
        {
            var result = await Task.Run(() => ApplyCore(profile, ct, automatic), ct).ConfigureAwait(false);
            if (result.Success && !automatic) LastExplicitApplyUtc = _state.LastAppliedUtc;
            return result;
        }
        finally
        {
            CurrentStep = string.Empty;
            _busy.Release();
            try { Applied?.Invoke(); } catch { }
        }
    }

    /// <summary>
    /// 虚拟屏驱动未安装或被禁用时的优雅降级：不触碰虚拟屏驱动，直接确保实例 1 以物理主屏直出运行，
    /// 保证投屏与键鼠互通开箱可用。
    /// </summary>
    /// <param name="reason">触发物理直出降级的原因说明。</param>
    public async Task<ApplyResult> ApplyPhysicalFallbackAsync(string reason)
    {
        var fallback = _settings.Profile("main-only")?.Clone() ?? new Profile
        {
            Id = "main-only",
            Name = "仅主屏",
            Mode = ProfileMode.MainOnly,
            KeepMainInstance = true
        };
        Log.Info($"虚拟屏不可用（{reason}），自动以物理主屏直出模式启动串流实例");
        var result = await ApplyAsync(fallback, automatic: true).ConfigureAwait(false);
        if (result.Success) result.Summary = $"已自动切入物理主屏直出（{reason}）";
        return result;
    }

    private ApplyResult ApplyCore(Profile profile, CancellationToken ct, bool automatic)
    {
        var result = new ApplyResult();
        try
        {
            var want = profile.VirtualCount;
            var openIdd = ActiveOpenIdd;
            if (want > 0 && openIdd == null)
            {
                var driver = Driver.EnsureReady();
                if (!driver.Ok) return new ApplyResult { Success = false, Summary = driver.Message };
            }
            Step(result, $"开始应用方案「{profile.Name}」({profile.ModeText})");
            var specs = profile.VirtualDisplays.OrderBy(v => v.Slot).Take(want).ToList();
            for (var i = 0; i < specs.Count; i++) specs[i].Slot = i; // slots are always contiguous 0..N-1
            // the physical displays as they are before anything gets plugged (see RestorePhysicalDisplays)
            var connected = DisplayManager.Enumerate();
            var physicalBefore = connected.Where(d => !d.IsVirtual && d.IsReady).ToList();

            // ---------------------------------------------------------------- 1. driver
            if (openIdd != null)
            {
                Step(result, $"使用内置开源虚拟屏驱动 ({openIdd.DisplayName}，免保活、零 Parsec)");
            }
            else
            {
                // 仅主屏只需清理仍存在的虚拟屏；驱动不可用时不应强行启用或重启它。
                if (want == 0 && connected.Any(d => d.IsParsec)) _vdd.Open();
                if (_vdd.IsOpen)
                {
                    _vdd.PingIntervalMs = _settings.VddPingMs;
                    Step(result, $"Parsec VDD 已连接 (驱动版本 0.{_vdd.Version}), keep-alive 每 {_vdd.PingIntervalMs}ms");
                }
            }

            // ---------------------------------------------------------------- 2. reconcile virtual display count
            var standBy = profile.IdleOff && profile.Mode is ProfileMode.Extend or ProfileMode.VirtualOnly;
            var displays = ReconcileVirtualDisplays(result, want, ct, standBy);
            if (displays == null)
            {
                result.Success = false;
                return result;
            }

            // ---------------------------------------------------------------- 3. modes
            var parsec = displays.Where(IsManagedVirtual).OrderBy(d => d.ParsecSlot).ToList();
            foreach (var spec in specs)
            {
                var d = parsec.FirstOrDefault(p => p.ParsecSlot == spec.Slot);
                if (d == null)
                {
                    Step(result, $"✗ 找不到虚拟屏槽位 {spec.Slot}");
                    result.Success = false;
                    return result;
                }
                var (mw, mh) = ResolveResolution(profile, spec, d.GdiName);
                var wanted = ExplicitHz(profile, spec);
                if (openIdd != null)
                {
                    if (!DisplayManager.HasMode(d.GdiName, mw, mh, wanted))
                    {
                        var (ok, msg) = openIdd.EnsureResolutionMode(mw, mh, wanted);
                        Step(result, (ok ? "✓ " : "⚠ ") + msg);
                    }
                    continue;
                }
                // 待机副屏同样要先登记新渲染模式，再重新创建，让下次连接即可生效。
                if (!DisplayManager.HasMode(d.GdiName, mw, mh, wanted) && !ParsecModes.RegisteredRates(mw, mh).Contains(wanted))
                {
                    var (ok, msg) = EnsureContentScaleMode(profile, spec, mw, mh, wanted);
                    Step(result, (ok ? "✓ " : "✗ ") + msg);
                    if (!ok) { result.Success = false; result.Summary = msg; return result; }
                }
                if (!d.IsReady && spec.ContentScalePercent != 100 && !DisplayManager.HasMode(d.GdiName, mw, mh, wanted))
                {
                    if (IsSpecStreaming(spec)) { RequestReplug(spec.Slot, "画面大小模式已更新"); continue; }
                    displays = ReplugCore(spec.Slot, result);
                    d = displays.FirstOrDefault(x => x.IsParsec && x.ParsecSlot == spec.Slot) ?? d;
                }
                if (!d.IsReady)
                {
                    displays = DisplayManager.WaitFor(l => l.Any(x => x.IsParsec && x.ParsecSlot == spec.Slot && x.IsReady), TimeSpan.FromSeconds(8));
                    d = displays.FirstOrDefault(x => x.IsParsec && x.ParsecSlot == spec.Slot) ?? d;
                }
                if (!d.IsReady) continue;
                // the rate the user asked for must exist in the driver table (client-fps rates are only used when present)
                if (!DisplayManager.HasMode(d.GdiName, mw, mh, wanted) && !ParsecModes.RegisteredRates(mw, mh).Contains(wanted))
                {
                    Step(result, $"虚拟屏 #{spec.Slot + 1} 缺少模式 {mw}x{mh}@{wanted}，注册 Parsec 自定义模式…");
                    var (ok, msg) = EnsureContentScaleMode(profile, spec, mw, mh, wanted);
                    Step(result, (ok ? "✓ " : "✗ ") + msg);
                    if (!ok) { result.Success = false; result.Summary = msg; return result; }
                }
                var hz = ResolveHz(profile, spec, d.GdiName, mw, mh);
                if (!NeedsReplug(d, mw, mh)) continue; // the table Windows sees already matches the registry
                if (IsSpecStreaming(spec))
                {
                    RequestReplug(spec.Slot, "驱动模式表已更新");
                    Step(result, $"虚拟屏 #{spec.Slot + 1} 正在串流，等客户端断开后再重新插拔以刷新模式表");
                    continue;
                }
                // The driver only publishes the registry modes for a freshly plugged monitor.
                Step(result, $"重新插拔虚拟屏 #{spec.Slot + 1} 以刷新驱动模式表");
                displays = ReplugCore(spec.Slot, result);
                d = displays.FirstOrDefault(x => x.IsParsec && x.ParsecSlot == spec.Slot);
                if (d == null || !d.IsReady)
                {
                    Step(result, $"⚠ 虚拟屏 #{spec.Slot + 1} 重新插拔后尚未就绪");
                    continue;
                }
                hz = ResolveHz(profile, spec, d.GdiName, mw, mh);
                Step(result, DisplayManager.HasMode(d.GdiName, mw, mh, wanted)
                    ? $"✓ 虚拟屏 #{spec.Slot + 1} 模式表已更新: {string.Join(", ", ParsecModes.ExposedRates(d.GdiName, mw, mh).Select(r => r + "Hz"))}，使用 {hz}Hz"
                    : $"⚠ 虚拟屏 #{spec.Slot + 1} 仍然没有 {mw}x{mh}@{wanted}，改用 {hz}Hz");
            }

            // ---------------------------------------------------------------- 4. layout
            displays = DisplayManager.Enumerate();
            displays = EnsureParsecEnabled(result, displays);
            if (displays.Any(d => IsManagedVirtual(d) && !d.IsReady))
            {
                displays = DisplayManager.WaitFor(l => l.Where(IsManagedVirtual).All(d => d.IsReady), TimeSpan.FromSeconds(8));
            }
            // "virtual only" switches the physical displays off on purpose; every other mode keeps them as they were
            if (profile.Mode != ProfileMode.VirtualOnly || profile.IdleOff)
            {
                displays = RestorePhysicalDisplays(result, physicalBefore, displays);
            }
            parsec = displays.Where(IsManagedVirtual).OrderBy(d => d.ParsecSlot).ToList();
            if (specs.Any(spec => !parsec.Any(d => d.ParsecSlot == spec.Slot &&
                    (d.IsReady || standBy && !d.Active))))
            {
                result.Success = false;
                result.Summary = "虚拟屏已断开或尚未就绪，已停止应用显示配置";
                Step(result, "✗ " + result.Summary);
                return result;
            }
            var physicalActive = displays.Where(d => !d.IsVirtual && d.Active).ToList();
            var primaryPhysical = physicalActive.FirstOrDefault(d => d.Primary) ?? physicalActive.FirstOrDefault();

            switch (profile.Mode)
            {
                case ProfileMode.MainOnly:
                    Step(result, "仅主屏：虚拟屏已全部移除");
                    if (!physicalActive.Any())
                    {
                        Step(result, "没有激活的物理显示器，恢复扩展拓扑");
                        DisplayManager.SetTopology(NativeMethods.SDC_TOPOLOGY_EXTEND);
                    }
                    break;

                case ProfileMode.Extend:
                    ApplyExtendLayout(result, profile, specs, parsec, primaryPhysical, displays);
                    break;

                case ProfileMode.VirtualOnly when profile.IdleOff:
                    // idle state = physical displays; Sunshine switches to "only this display" for the session
                    ApplyExtendLayout(result, profile, specs, parsec, primaryPhysical, displays);
                    Step(result, "仅副屏（待机模式）：串流时由 Sunshine 切换为只保留虚拟屏，断开后自动还原");
                    break;

                case ProfileMode.VirtualOnly:
                    ApplyVirtualOnlyLayout(result, profile, specs[0], parsec[0], displays);
                    break;

                case ProfileMode.Clone:
                    ApplyCloneLayout(result, profile, specs[0], parsec[0], primaryPhysical);
                    break;
            }
            if (!result.Success)
            {
                result.Summary = "显示布局未能安全应用，已停止更新串流配置，请待屏幕连接稳定后重试";
                Step(result, "✗ " + result.Summary);
                return result;
            }

            foreach (var spec in specs.Where(v => v.WindowsScalePercent > 0))
            {
                var target = DisplayManager.Enumerate().FirstOrDefault(d => IsManagedVirtual(d) && d.ParsecSlot == spec.Slot && d.IsReady);
                if (target == null || PointerSpeedManager.GetWindowsScalePercent(target.GdiName) == spec.WindowsScalePercent) continue;
                var dpi = DisplayDpiScale.TrySet(target, spec.WindowsScalePercent);
                Step(result, (dpi.Ok ? "✓ " : "⚠ ") + dpi.Message);
                if (dpi.Ok) spec.ContentScaleCurrentDpiPercent = spec.WindowsScalePercent;
            }

            // ---------------------------------------------------------------- 5. Sunshine instances
            displays = DisplayManager.Enumerate();
            // present (active or stand-by) displays all have a stable device id; never drop an instance because its
            // display happens to be switched off at this moment
            parsec = displays.Where(IsManagedVirtual).OrderBy(d => d.ParsecSlot).ToList();
            var mapping = new Dictionary<int, string>();
            var ddMap = new Dictionary<int, DdOptions>();
            var slotOfInstance = new Dictionary<int, int>();
            if (profile.Mode == ProfileMode.MainOnly)
            {
                if (profile.KeepMainInstance) mapping[1] = string.Empty; // primary display
            }
            else
            {
                foreach (var spec in specs)
                {
                    if (spec.InstanceId <= 0) continue;
                    var d = parsec.FirstOrDefault(p => p.ParsecSlot == spec.Slot);
                    if (d == null || string.IsNullOrWhiteSpace(d.SunshineDeviceId) ||
                        profile.Mode != ProfileMode.Clone && d.Active &&
                        DisplayManager.ValidateLayoutTargets(new[] { new LayoutItem(d) }, displays) != null)
                    {
                        result.Success = false;
                        result.Summary = $"虚拟屏 #{spec.Slot + 1} 的抓取目标不可用，已停止更新实例";
                        Step(result, "✗ " + result.Summary);
                        return result;
                    }
                    mapping[spec.InstanceId] = d.SunshineDeviceId;
                    ddMap[spec.InstanceId] = ComputeDd(profile, spec, d.GdiName);
                    slotOfInstance[spec.InstanceId] = spec.Slot;
                }
            }
            ReconcileInstances(result, mapping, ddMap, ct);
            // 替换整张映射，避免“仅主屏”或减少副屏后残留旧的手动分辨率。
            _state.InstanceDd = mapping.Keys.ToDictionary(id => id, id => ddMap.GetValueOrDefault(id) ?? DdOptions.Disabled);

            // ---------------------------------------------------------------- 5b. idle stand-by: switch virtual displays off until a client connects
            if (profile.IdleOff && profile.Mode is ProfileMode.Extend or ProfileMode.VirtualOnly)
            {
                _instances.PollAsync(ct).GetAwaiter().GetResult();
                var current = DisplayManager.Enumerate();
                foreach (var (id, slot) in slotOfInstance)
                {
                    var rt = _instances.Get(_settings.Instance(id)!);
                    var d = current.FirstOrDefault(x => IsManagedVirtual(x) && x.ParsecSlot == slot);
                    if (d == null) continue;
                    if (rt.State == InstanceState.Streaming)
                    {
                        Step(result, $"虚拟屏 #{slot + 1} 正在被实例 {id} 串流，保持启用");
                        continue;
                    }
                    if (DetachIdleVirtualDisplay(d, "当前没有客户端连接")) Step(result, $"✓ 虚拟屏 #{slot + 1} 已进入待机（连接时自动启用）");
                }
            }

            // ---------------------------------------------------------------- 6. persist
            _state.ActiveProfileId = profile.Id;
            _state.LastAppliedUtc = DateTime.UtcNow;
            _state.LastApplySucceeded = result.Success;
            _state.ExpectedVirtualDisplays = want;
            _state.ExpectedInstances = mapping.Keys.OrderBy(k => k).ToList();
            _state.InstanceOutputIds = mapping;
            // 自动修复和失败的应用不能把临时缺屏子集写成新目标，进程重启后仍需等待原屏回归。
            var activePhysicalIds = DisplayManager.Enumerate().Where(d => d.Active && d.IsReady && !d.IsVirtual).Select(d => d.SunshineDeviceId);
            _state.LastAppliedActiveIds = DisplayReconnectLayout.ExpectedIdsAfterApply(_state.LastAppliedActiveIds,
                activePhysicalIds, automatic || !result.Success);
            _state.Save();
            _settings.ActiveProfileId = profile.Id;
            _settings.Save();

            result.Displays = DisplayManager.Enumerate();
            result.Summary = result.Success ? $"方案「{profile.Name}」已生效" : $"方案「{profile.Name}」部分步骤失败，请查看日志";
            Step(result, (result.Success ? "✓ " : "⚠ ") + result.Summary);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Success = false;
            result.Summary = "已取消";
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Summary = ex.Message;
            Log.Error("应用方案失败", ex);
            Step(result, "✗ " + ex.Message);
            return result;
        }
    }

    // ------------------------------------------------------------------ virtual displays
    private List<DisplayInfo>? ReconcileVirtualDisplays(ApplyResult result, int want, CancellationToken ct, bool standBy = false)
    {
        var openIdd = ActiveOpenIdd;
        var displays = DisplayManager.Enumerate();

        if (openIdd != null)
        {
            var currentOpen = displays.Where(d => d.IsOpenIddVirtual).ToList();
            Step(result, $"当前内置开源虚拟屏: {currentOpen.Count} 块 (需要 {want})");
            if (currentOpen.Count != want)
            {
                openIdd.SetDisplayCount(want);
                displays = DisplayManager.WaitFor(
                    l => l.Count(d => d.IsOpenIddVirtual) == want && (want == 0 || l.Where(d => d.IsOpenIddVirtual).All(d => d.IsReady || !d.Active)),
                    TimeSpan.FromSeconds(20));
            }
            if (want == 0) return displays;
            displays = EnsureParsecEnabled(result, displays);
            if (displays.Any(d => d.IsOpenIddVirtual && !d.IsReady))
                displays = DisplayManager.WaitFor(l => l.Where(d => d.IsOpenIddVirtual).All(d => d.IsReady), TimeSpan.FromSeconds(8));
            if (displays.Count(d => d.IsOpenIddVirtual) < want)
            {
                Step(result, "✗ Windows 尚未枚举出期望数量的内置开源虚拟屏");
                result.Summary = "内置虚拟屏创建失败";
                return null;
            }
            Step(result, $"✓ 内置开源虚拟屏就绪: {string.Join(", ", displays.Where(d => d.IsOpenIddVirtual).OrderBy(d => d.ParsecSlot).Select(d => $"#{d.ParsecSlot + 1}={d.GdiName} {d.ModeText}"))}");
            return displays;
        }

        var parsec = displays.Where(d => d.IsParsec).ToList();
        Step(result, $"当前 Parsec 虚拟屏: {parsec.Count} 块 (需要 {want})");

        if (want == 0)
        {
            if (parsec.Count > 0 && _vdd.IsOpen)
            {
                _vdd.RemoveAll();
                displays = DisplayManager.WaitFor(l => !l.Any(d => d.IsParsec), TimeSpan.FromSeconds(12));
                Step(result, displays.Any(d => d.IsParsec) ? "⚠ 部分虚拟屏没有及时消失" : "✓ 虚拟屏已全部移除");
            }
            return displays;
        }

        bool SlotsOk(List<DisplayInfo> list)
        {
            var slots = list.Where(d => d.IsParsec).Select(d => d.ParsecSlot).OrderBy(s => s).ToList();
            return slots.Count == want && slots.SequenceEqual(Enumerable.Range(0, want));
        }

        if (!SlotsOk(displays))
        {
            if (parsec.Count > want)
            {
                foreach (var extra in parsec.Where(p => p.ParsecSlot >= want || p.ParsecSlot < 0))
                {
                    Step(result, $"移除多余虚拟屏 (UID {extra.Uid})");
                    if (extra.ParsecSlot >= 0) _vdd.RemoveDisplay(extra.ParsecSlot);
                }
                displays = DisplayManager.WaitFor(l => l.Count(d => d.IsParsec) <= want, TimeSpan.FromSeconds(10));
            }

            var missing = want - displays.Count(d => d.IsParsec);
            for (var i = 0; i < missing; i++)
            {
                ct.ThrowIfCancellationRequested();
                var index = Driver.AddDisplay();
                Step(result, $"已请求添加虚拟屏 (驱动返回槽位 {index})");
                Thread.Sleep(300);
            }
            displays = DisplayManager.WaitFor(l => l.Count(d => d.IsParsec) >= want && l.Where(d => d.IsParsec).All(d => d.IsReady || !d.Active), TimeSpan.FromSeconds(25));

            if (!SlotsOk(displays))
            {
                Step(result, "槽位不连续，重建全部虚拟屏");
                _vdd.RemoveAll();
                DisplayManager.WaitFor(l => !l.Any(d => d.IsParsec), TimeSpan.FromSeconds(12));
                for (var i = 0; i < want; i++)
                {
                    Driver.AddDisplay();
                    Thread.Sleep(300);
                }
                displays = DisplayManager.WaitFor(SlotsOk, TimeSpan.FromSeconds(25));
                if (!SlotsOk(displays))
                {
                    Step(result, "✗ Windows 没有枚举出期望数量的 Parsec 虚拟屏");
                    result.Summary = "虚拟屏创建失败";
                    return null;
                }
            }
        }

        // make sure every virtual display is attached to the desktop (stand-by displays are re-enabled for configuration)
        displays = EnsureParsecEnabled(result, displays);
        // Windows may report an active path before the GDI name/mode is populated: settle before touching modes
        if (displays.Any(d => d.IsParsec && !d.IsReady))
        {
            displays = DisplayManager.WaitFor(l => l.Where(d => d.IsParsec).All(d => d.IsReady), TimeSpan.FromSeconds(8));
        }
        if (displays.Any(d => d.IsParsec && !d.IsReady))
        {
            if (standBy && displays.Where(d => d.IsParsec).All(d => !d.Active || d.IsReady))
            {
                // Sunshine enables the display itself when a client connects; keep going so its config gets updated
                Step(result, "⚠ 待机中的虚拟屏暂时无法启用，跳过模式/布局步骤，只更新 Sunshine 配置（连接时由 Sunshine 启用）");
                return displays;
            }
            Step(result, "✗ 虚拟屏已激活但 Windows 尚未完成枚举（无设备名/模式）");
            result.Summary = "虚拟屏枚举未完成";
            return null;
        }
        Step(result, $"✓ 虚拟屏就绪: {string.Join(", ", displays.Where(d => d.IsParsec).OrderBy(d => d.ParsecSlot).Select(d => $"#{d.ParsecSlot + 1}={d.GdiName} {d.ModeText}"))}");
        return displays;
    }

    /// <summary>
    /// Plugging a virtual display makes Windows replay the topology it saved for the new monitor set, and that entry can
    /// switch a physical display off or give it another mode (2026-10-01, laptop without the Dell: the panel went dark when
    /// the virtual display appeared, Sunshine's "enable all displays" fallback brought it back at 1024x768, and Windows
    /// saved that — after every boot). Puts the physical displays seen before this apply back: switched-off ones are
    /// re-activated, and a mode that got smaller (fewer pixels, or the same size at a lower rate) is restored. A mode
    /// that got bigger is left alone: that is a monitor recovering from a hot-plug, not a downgrade.
    /// </summary>
    private List<DisplayInfo> RestorePhysicalDisplays(ApplyResult result, List<DisplayInfo> before, List<DisplayInfo> displays)
    {
        if (before.Count == 0) return displays;
        static bool Same(DisplayInfo a, DisplayInfo b) => !string.IsNullOrEmpty(b.SunshineDeviceId)
            ? a.SunshineDeviceId.Equals(b.SunshineDeviceId, StringComparison.OrdinalIgnoreCase)
            : a.AdapterId.Same(b.AdapterId) && a.TargetId == b.TargetId;

        var off = before.Where(b => !displays.Any(d => !d.IsVirtual && d.Active && Same(d, b))).ToList();
        // 合盖/省电时 Windows 会关闭笔记本内屏；它不是主屏时不要为了“恢复”它反复改拓扑，
        // 否则 Parsec 虚拟屏会在拓扑切换中再次被驱动移除。
        var keepOff = off.Where(b => b.IsInternalPanel && !b.Primary).ToList();
        if (keepOff.Count > 0)
        {
            Step(result, $"插入虚拟屏后 Windows 关闭了 {string.Join("、", keepOff.Select(d => d.Label))}，保持关闭（笔记本内屏）");
            off = off.Where(b => !keepOff.Contains(b)).ToList();
        }
        if (off.Count > 0)
        {
            Step(result, $"插入虚拟屏后 Windows 关闭了 {string.Join("、", off.Select(d => d.Label))}，重新启用");
            var code = DisplayManager.ActivateDisplays(off, displays);
            if (code != 0)
            {
                Step(result, $"⚠ 重新启用物理显示器失败 ({code})，改用扩展拓扑");
                var extend = DisplayManager.SetTopology(NativeMethods.SDC_TOPOLOGY_EXTEND);
                Step(result, $"扩展拓扑: {extend}");
            }
            displays = DisplayManager.WaitFor(l => off.All(b => l.Any(d => !d.IsVirtual && d.IsReady && Same(d, b))), TimeSpan.FromSeconds(10));
        }

        var items = new List<LayoutItem>();
        foreach (var b in before)
        {
            var d = displays.FirstOrDefault(x => !x.IsVirtual && x.IsReady && Same(x, b));
            if (d == null) continue;
            long now = (long)d.Width * d.Height, was = (long)b.Width * b.Height;
            var downgraded = now < was || now == was && d.RefreshRate < b.RefreshRate - 1;
            if (!downgraded) continue;
            if (!DisplayManager.HasMode(d.GdiName, b.Width, b.Height, b.RefreshRate)) continue;
            Step(result, $"{d.Label} 被改成了 {d.ModeText}，恢复为 {b.ModeText}");
            items.Add(new LayoutItem(d) { Width = b.Width, Height = b.Height, RefreshRate = b.RefreshRate });
        }
        if (items.Count == 0) return displays;
        var r = DisplayManager.ApplyLayout(items);
        if (!r.Success) Step(result, "⚠ 恢复物理显示器分辨率失败: " + r);
        return DisplayManager.Enumerate();
    }

    /// <summary>Switches connected-but-inactive Parsec displays on (explicit topology) and waits until they are enumerated.</summary>
    private List<DisplayInfo> EnsureParsecEnabled(ApplyResult result, List<DisplayInfo> displays)
    {
        var inactive = displays.Where(d => IsManagedVirtual(d) && !d.Active).ToList();
        var sharedSource = DisplayManager.SharesPhysicalSource(displays);
        if (inactive.Count == 0 && !sharedSource) return displays;
        Step(result, sharedSource ? "虚拟屏与物理屏共用显示源，先切换为独立扩展显示再配置" : $"有 {inactive.Count} 块虚拟屏处于待机（停用），临时启用以便配置");
        var code = DisplayManager.ActivateDisplays(inactive, displays);
        if (code != 0)
        {
            Step(result, $"⚠ 显式启用失败 ({code})，改用扩展拓扑");
            DisplayManager.SetTopology(NativeMethods.SDC_TOPOLOGY_EXTEND);
        }
        var slots = displays.Where(IsManagedVirtual).Select(d => d.ParsecSlot).ToList();
        bool AllReady(List<DisplayInfo> current) => !DisplayManager.SharesPhysicalSource(current) &&
            slots.All(slot => current.Any(d => IsManagedVirtual(d) && d.ParsecSlot == slot && d.IsReady));
        var ready = DisplayManager.WaitFor(AllReady, TimeSpan.FromSeconds(15));
        if (AllReady(ready)) Step(result, "✓ 虚拟屏已启用");
        return ready;
    }

    // ------------------------------------------------------------------ driver mode table (re-plug)
    private readonly Dictionary<int, string> _replugDone = new();
    private readonly Dictionary<int, DateTime> _lastLiveStreamUtc = new();

    /// <summary>True when the display should be re-plugged for the current registry table (and that was not already tried).</summary>
    private bool NeedsReplug(DisplayInfo d, int width, int height)
        => ParsecModes.NeedsReplug(d, width, height) && _replugDone.GetValueOrDefault(d.ParsecSlot) != ParsecModes.Signature();

    public bool NeedsReplug(Profile profile, VirtualDisplaySpec spec, DisplayInfo d)
    {
        if (UsesOpenIdd) return false;
        var (w, h) = ResolveResolution(profile, spec, d.GdiName);
        return NeedsReplug(d, w, h);
    }

    /// <summary>
    /// True when the Sunshine instance assigned to this spec currently has a real streaming session.
    /// Sunshine can keep reporting "busy" after a client vanished (HTTP 400 on stop, no RTSP connection);
    /// that stale state used to block the re-plug that publishes newly registered display modes.
    /// </summary>
    /// <param name="spec">需要检查的虚拟屏设置。</param>
    public bool IsSpecStreaming(VirtualDisplaySpec spec) => spec.InstanceId > 0 && IsInstanceStreaming(spec.InstanceId);

    /// <summary>日志记录 CLIENT DISCONNECTED 后保留短暂缓冲，避免瞬时重连被误判空闲。</summary>
    internal static readonly TimeSpan DisconnectGraceDuration = TimeSpan.FromSeconds(6);

    /// <summary>检查 Sunshine 实例是否仍有真实客户端连接；只有 /serverinfo 忙碌但没有 RTSP 连接时按空闲处理。</summary>
    /// <param name="instanceId">Sunshine 实例编号。</param>
    public bool IsInstanceStreaming(int instanceId)
    {
        var inst = _settings.Instance(instanceId);
        if (inst == null) return false;
        // 独立硬件光标回执存活说明平板仍在实时串流，即使 Sunshine 日志被刷屏或状态瞬时抖动也绝不停用副屏。
        if (_isTransportAlive?.Invoke(instanceId) == true)
        {
            lock (_lastLiveStreamUtc) _lastLiveStreamUtc[inst.Id] = DateTime.UtcNow;
            return true;
        }
        if (_instances.Get(inst).State != InstanceState.Streaming) return false;

        // RTSP 端口并不始终保有 TCP 连接；以 Sunshine 日志里的客户端连接事件为准。
        var connected = _instances.LoggedClientConnected(inst);
        lock (_lastLiveStreamUtc)
        {
            if (connected == true)
            {
                _lastLiveStreamUtc[inst.Id] = DateTime.UtcNow;
                return true;
            }
            if (connected == false)
            {
                // 日志已记录断开时再等一小段时间，避免客户端重连瞬间被切走。
                if (!_lastLiveStreamUtc.TryGetValue(inst.Id, out var since)) _lastLiveStreamUtc[inst.Id] = since = DateTime.UtcNow;
                return (DateTime.UtcNow - since) < DisconnectGraceDuration;
            }
            // 日志还没写出连接事件时按仍在串流处理，宁可多等也不要停用正在用的虚拟屏。
            return true;
        }
    }

    public bool IsSlotStreaming(int slot)
    {
        var profile = _settings.Profile(_state.ActiveProfileId);
        var spec = profile?.VirtualDisplays.FirstOrDefault(v => v.Slot == slot);
        return spec != null && IsSpecStreaming(spec);
    }

    public bool IsReplugPending(int slot)
    {
        lock (_state) return _state.PendingReplugSlots.Contains(slot);
    }

    /// <summary>Remember that a display must be re-plugged once its client disconnects (the watchdog does it).</summary>
    public void RequestReplug(int slot, string reason)
    {
        lock (_state)
        {
            if (_state.PendingReplugSlots.Contains(slot)) return;
            _state.PendingReplugSlots.Add(slot);
            _state.Save();
        }
        Log.Info($"虚拟屏 #{slot + 1} 需要重新插拔（{reason}），将在没有客户端串流时进行");
    }

    private void ClearPendingReplug(int slot)
    {
        lock (_state)
        {
            if (_state.PendingReplugSlots.Remove(slot)) _state.Save();
        }
    }

    /// <summary>Removes and re-adds one virtual display so the driver rebuilds its mode table from the registry. Caller holds the busy lock.</summary>
    private List<DisplayInfo> ReplugCore(int slot, ApplyResult? result)
    {
        var before = DisplayManager.Enumerate().FirstOrDefault(d => d.IsParsec && d.ParsecSlot == slot);
        var wasActive = before?.Active == true;
        _vdd.RemoveDisplay(slot);
        DisplayManager.WaitFor(l => !l.Any(x => x.IsParsec && x.ParsecSlot == slot), TimeSpan.FromSeconds(8));
        var index = _vdd.AddDisplay();
        if (index != slot) Log.Warn($"重新插拔: 驱动把虚拟屏放到了槽位 {index}（原槽位 {slot}），下次应用方案时会整理槽位");
        var displays = DisplayManager.WaitFor(l => l.Any(x => x.IsParsec && x.ParsecSlot == index), TimeSpan.FromSeconds(20));
        if (wasActive)
        {
            // Windows may restore the remembered (possibly stand-by) state for this monitor: switch it back on
            displays = EnsureParsecEnabled(result ?? new ApplyResult(), displays);
        }
        _replugDone[slot] = ParsecModes.Signature();
        ClearPendingReplug(slot);
        var after = displays.FirstOrDefault(d => d.IsParsec && d.ParsecSlot == index);
        Log.Info($"已重新插拔虚拟屏 #{slot + 1}: {(after == null ? "未枚举到" : after.Active ? $"{after.GdiName} 可用模式 {string.Join(", ", DisplayManager.GetModes(after.GdiName).Where(m => m.Orientation == 0))}" : "待机（未激活）")}");
        return displays;
    }

    /// <summary>
    /// Re-plugs one virtual display outside of an apply (after the custom mode table changed) and then re-applies the
    /// active profile so mode, position and Sunshine config match the new table. Deferred while a client streams it.
    /// </summary>
    public async Task<(bool Ok, string Message)> ReplugAsync(int slot, string reason)
    {
        if (UsesOpenIdd)
        {
            ClearPendingReplug(slot);
            return (true, "开源 IddCx 虚拟屏无需 Parsec 重新插拔");
        }
        if (IsSlotStreaming(slot))
        {
            RequestReplug(slot, reason);
            return (false, $"虚拟屏 #{slot + 1} 正在串流，客户端断开后自动重新插拔");
        }
        if (!await _busy.WaitAsync(0).ConfigureAwait(false)) return (false, "另一个操作正在进行，请稍候");
        try
        {
            if (!_vdd.Open()) return (false, _vdd.LastError ?? "Parsec VDD 打开失败");
            if (!DisplayManager.Enumerate().Any(d => d.IsParsec && d.ParsecSlot == slot))
            {
                ClearPendingReplug(slot);
                return (false, $"虚拟屏 #{slot + 1} 不存在");
            }
            Log.Info($"重新插拔虚拟屏 #{slot + 1}: {reason}");
            CurrentStep = $"重新插拔虚拟屏 #{slot + 1}";
            await Task.Run(() => ReplugCore(slot, null)).ConfigureAwait(false);
        }
        finally
        {
            CurrentStep = string.Empty;
            _busy.Release();
        }
        var profile = _settings.Profile(_state.ActiveProfileId);
        if (profile != null && profile.VirtualCount > slot)
        {
            var r = await ApplyAsync(profile, automatic: true).ConfigureAwait(false);
            return (r.Success, r.Success ? $"虚拟屏 #{slot + 1} 已重新插拔，驱动模式表已更新" : r.Summary);
        }
        return (true, $"虚拟屏 #{slot + 1} 已重新插拔");
    }

    /// <summary>After the custom mode table changed: re-plug every present virtual display now, or once it is idle.</summary>
    public async Task<string> RefreshModesAsync(string reason)
    {
        if (UsesOpenIdd) return "内置开源虚拟屏已更新模式配置";
        var notes = new List<string>();
        foreach (var d in DisplayManager.Enumerate().Where(d => d.IsParsec && d.ParsecSlot >= 0).OrderBy(d => d.ParsecSlot).ToList())
        {
            var (_, msg) = await ReplugAsync(d.ParsecSlot, reason).ConfigureAwait(false);
            notes.Add(msg);
        }
        return notes.Count == 0 ? "当前没有虚拟屏，新模式会在下次创建虚拟屏时生效" : string.Join("；", notes);
    }

    /// <summary>只复用 Hub 自己创建且未被外部修改的模式，不覆盖用户登记的分辨率。</summary>
    /// <param name="profile">当前方案，用来保护其它副屏仍在使用的模式。</param>
    /// <param name="spec">需要缩放的虚拟屏。</param>
    /// <param name="width">目标渲染宽度。</param>
    /// <param name="height">目标渲染高度。</param>
    /// <param name="hz">目标刷新率。</param>
    private (bool Ok, string Message) EnsureContentScaleMode(Profile profile, VirtualDisplaySpec spec, int width, int height, int hz)
    {
        if (spec.ContentScalePercent == 100) return ParsecModes.EnsureRegistered(width, height, hz);
        var existing = ParsecModes.Read();
        if (existing.Any(m => m.Width == width && m.Height == height && m.Hz == hz)) return (true, "模式已存在");
        _state.ContentScaleModes.TryGetValue(spec.Slot, out var owned);
        var shared = owned != null && profile.VirtualDisplays.Any(v => v.Slot != spec.Slot &&
            ResolveResolution(profile, v, null) == (owned.Width, owned.Height));
        if (owned != null && existing.Contains(owned) && !shared)
        {
            var update = ParsecModes.Update(owned.Index, width, height, hz);
            if (update.Ok) { _state.ContentScaleModes[spec.Slot] = new(owned.Index, width, height, hz); _state.Save(); }
            return update;
        }
        var created = ParsecModes.EnsureRegistered(width, height, hz);
        if (created.Ok)
        {
            var fresh = ParsecModes.Read().FirstOrDefault(m => m.Width == width && m.Height == height && m.Hz == hz &&
                existing.All(old => old.Index != m.Index));
            if (fresh != null) { _state.ContentScaleModes[spec.Slot] = fresh; _state.Save(); }
        }
        return created;
    }

    /// <param name="slot">虚拟屏槽位，从零开始。</param>
    /// <param name="percent">只修改这块副屏的真实 DPI 百分比。</param>
    public async Task<(bool Ok, string Message)> SetVirtualContentScaleAsync(int slot, int percent)
    {
        if (!await _contentScaleChanges.WaitAsync(0).ConfigureAwait(false)) return (false, "正在调整画面大小，请稍候");
        try { return await SetVirtualContentScaleCoreAsync(slot, percent).ConfigureAwait(false); }
        finally { _contentScaleChanges.Release(); }
    }

    /// <param name="slot">虚拟屏槽位，从零开始。</param>
    /// <param name="percent">这块副屏的真实 Windows DPI 百分比，保持像素分辨率。</param>
    private async Task<(bool Ok, string Message)> SetVirtualContentScaleCoreAsync(int slot, int percent)
    {
        if (!await _busy.WaitAsync(0).ConfigureAwait(false)) return (false, "另一个显示操作正在进行，请稍候");
        try
        {
            var profile = _settings.Profile(_state.ActiveProfileId);
            var spec = profile?.VirtualDisplays.FirstOrDefault(v => v.Slot == slot);
            if (profile == null || spec == null) return (false, "当前方案没有这块虚拟屏");
            if (profile.Mode is ProfileMode.Clone or ProfileMode.MainOnly) return (false, "真实缩放需要独立的副屏");
            var displays = DisplayManager.Enumerate();
            var display = displays.FirstOrDefault(d => IsManagedVirtual(d) && d.ParsecSlot == slot && d.IsReady);
            if (display == null) return (false, "连接这块副屏后可调整真实缩放比例");
            var error = DisplayManager.ValidateLayoutTargets([new LayoutItem(display)], displays);
            if (error != null) return (false, error);
            var changed = await Task.Run(() => DisplayDpiScale.TrySet(display, percent)).ConfigureAwait(false);
            if (!changed.Ok) return changed;
            spec.WindowsScalePercent = percent;
            spec.ContentScaleCurrentDpiPercent = percent;
            spec.ContentScalePercent = 100;
            _settings.Save();
            ClearPendingReplug(slot);
            return changed;
        }
        catch (Exception ex) { Log.Error("设置虚拟屏真实 DPI 失败", ex); return (false, ex.Message); }
        finally
        {
            CurrentStep = string.Empty;
            _busy.Release();
            try { Applied?.Invoke(); } catch { }
        }
    }

    /// <param name="slot">需要恢复已保存 DPI 的虚拟屏槽位。</param>
    public async Task RestoreVirtualDpiAsync(int slot)
    {
        var spec = _settings.Profile(_state.ActiveProfileId)?.VirtualDisplays.FirstOrDefault(v => v.Slot == slot);
        if (spec?.WindowsScalePercent is not > 0) return;
        var display = DisplayManager.Enumerate().FirstOrDefault(d => IsManagedVirtual(d) && d.ParsecSlot == slot && d.IsReady);
        if (display == null || PointerSpeedManager.GetWindowsScalePercent(display.GdiName) == spec.WindowsScalePercent) return;
        var applied = await SetVirtualContentScaleAsync(slot, spec.WindowsScalePercent).ConfigureAwait(false);
        if (!applied.Ok) Log.Warn("恢复副屏 DPI: " + applied.Message);
    }

    /// <summary>The user picked a refresh rate for a virtual display: store it in the active profile and apply it.</summary>
    public async Task<(bool Ok, string Message)> SetVirtualDisplayRateAsync(int slot, int hz)
    {
        var profile = _settings.Profile(_state.ActiveProfileId);
        var spec = profile?.VirtualDisplays.FirstOrDefault(v => v.Slot == slot);
        if (profile == null || spec == null) return (false, "当前方案没有这块虚拟屏");
        spec.RefreshRate = hz;
        if (profile.ComposeRefreshRate > hz) profile.ComposeRefreshRate = 0;
        _settings.Save();
        Log.Info($"用户把虚拟屏 #{slot + 1} 的刷新率设为 {hz}Hz（记入方案「{profile.Name}」）");
        var display = DisplayManager.Enumerate().FirstOrDefault(d => IsManagedVirtual(d) && d.ParsecSlot == slot);
        var (w, h) = ResolveResolution(profile, spec, display?.GdiName);
        var published = KnownRates(slot, display?.IsReady == true ? display.GdiName : null, w, h);
        var streaming = IsSpecStreaming(spec);
        var r = await ApplyAsync(profile, automatic: true).ConfigureAwait(false);
        if (!r.Success) return (false, r.Summary);
        var target = TargetHz(profile, spec, DisplayManager.Enumerate().FirstOrDefault(d => IsManagedVirtual(d) && d.ParsecSlot == slot));
        if (!published.Contains(hz) && ParsecModes.RegisteredRates(w, h).Contains(hz))
        {
            return (true, streaming
                ? $"{hz}Hz 已记入方案；驱动要重新插拔后才提供这个模式，客户端断开后自动进行，期间先用 {target}Hz"
                : $"{hz}Hz 已记入方案，虚拟屏已重新插拔，当前 {target}Hz");
        }
        if (target != hz) return (true, $"已记入方案；因跟随客户端帧率/合成刷新率，实际使用 {target}Hz");
        return (true, $"虚拟屏 #{slot + 1} → {target}Hz");
    }

    /// <summary>判断是否应在手动设置分辨率时关闭“跟随客户端分辨率”（即使方案值已相等但被客户端模式覆盖时也要关闭）。</summary>
    internal static bool ShouldDisableAutoMatch(Profile profile, VirtualDisplaySpec spec, int width, int height, (int Width, int Height) effective)
        => profile.AutoMatchClientResolution && (spec.Width != width || spec.Height != height || effective != (width, height));

    /// <summary>用户从显示布局选择虚拟屏的完整模式：写入方案、应用分辨率并处理驱动重新插拔。</summary>
    /// <param name="slot">虚拟屏槽位，从零开始。</param>
    /// <param name="width">目标宽度（像素）。</param>
    /// <param name="height">目标高度（像素）。</param>
    /// <param name="hz">目标刷新率（Hz）。</param>
    public async Task<(bool Ok, string Message)> SetVirtualDisplayModeAsync(int slot, int width, int height, int hz)
    {
        if (width < 320 || height < 240 || hz is < 24 or > 500) return (false, "分辨率或刷新率无效");
        var profile = _settings.Profile(_state.ActiveProfileId);
        var spec = profile?.VirtualDisplays.FirstOrDefault(v => v.Slot == slot);
        if (profile == null || spec == null) return (false, "当前方案没有这块��拟屏");
        if (profile.Mode == ProfileMode.Clone) return (false, "复制模式的虚拟屏分辨率由主屏决定");

        var before = DisplayManager.Enumerate().FirstOrDefault(d => IsManagedVirtual(d) && d.ParsecSlot == slot);
        var effective = ResolveResolution(profile, spec, before?.GdiName);
        var streaming = IsSpecStreaming(spec);
        var autoMatchDisabled = ShouldDisableAutoMatch(profile, spec, width, height, effective);
        spec.Width = width;
        spec.Height = height;
        spec.RefreshRate = hz;
        // 手动选择分辨率后固定使用它，否则“跟随客户端分辨率”会在下一次应用时覆盖用户的选择。
        if (autoMatchDisabled) profile.AutoMatchClientResolution = false;
        _settings.Save();
        Log.Info($"用户把虚拟屏 #{slot + 1} 设为 {width}x{height}@{hz}Hz（记入方案「{profile.Name}」）");

        var result = await ApplyAsync(profile, automatic: true).ConfigureAwait(false);
        if (!result.Success) return (false, result.Summary);

        var after = DisplayManager.Enumerate().FirstOrDefault(d => IsManagedVirtual(d) && d.ParsecSlot == slot);
        var targetHz = TargetHz(profile, spec, after);
        var note = autoMatchDisabled ? "；已关闭“跟随客户端分辨率”以固定该分辨率" : string.Empty;
        if (after is { IsReady: true } && after.Width == width && after.Height == height &&
            Math.Abs(after.RefreshRate - hz) <= 1)
        {
            ClearPendingReplug(slot);
            return (true, $"虚拟屏 #{slot + 1} → {width}×{height}@{targetHz}Hz{note}");
        }
        if (streaming && ParsecModes.RegisteredRates(width, height).Contains(hz))
        {
            RequestReplug(slot, $"模式 {width}x{height}@{hz} 已注册但驱动尚未发布");
            return (true, $"{width}×{height}@{hz}Hz 已记入方案；客户端断开后自动重新插拔生效{note}");
        }
        return (true, $"已记入方案，当前 {(after?.IsReady == true ? after.ModeText : "待机")}{note}");
    }

    // ------------------------------------------------------------------ layouts
    private readonly record struct Rect(int X, int Y, int Width, int Height)
    {
        public bool Overlaps(Rect o) => X < o.X + o.Width && o.X < X + Width && Y < o.Y + o.Height && o.Y < Y + Height;
    }

    private static (int X, int Y) PlaceRelative(VirtualDisplaySpec spec, Rect anchor, int cursorX, int cursorY)
    {
        return spec.Placement switch
        {
            Placement.Right => (cursorX, anchor.Y),
            Placement.Left => (anchor.X - spec.Width - (cursorX - (anchor.X + anchor.Width)), anchor.Y),
            Placement.Above => (anchor.X, anchor.Y - spec.Height),
            Placement.Below => (anchor.X, anchor.Y + anchor.Height + cursorY),
            Placement.Custom => (spec.X ?? cursorX, spec.Y ?? anchor.Y),
            _ => (cursorX, anchor.Y)
        };
    }

    private void ApplyExtendLayout(ApplyResult result, Profile profile, List<VirtualDisplaySpec> specs, List<DisplayInfo> parsec, DisplayInfo? primary, List<DisplayInfo> all)
    {
        if (primary == null)
        {
            Step(result, "⚠ 没有激活的物理显示器，虚拟屏将自行排列");
        }
        parsec = parsec.Where(p => p.IsReady).ToList();
        var items = new List<LayoutItem>();
        var physicalActive = all.Where(d => d.Active && !d.IsVirtual).ToList();
        // physical displays: the arrangement the user last made (state) when every remembered display is present,
        // otherwise whatever Windows currently has
        var remembered = physicalActive.Count > 0 && physicalActive.All(d => _state.PhysicalLayout.ContainsKey(d.SunshineDeviceId))
                         && _state.PhysicalLayout.Values.Count(v => v.Primary) == 1;
        if (remembered)
        {
            var rememberedPrimary = physicalActive.FirstOrDefault(d => _state.PhysicalLayout[d.SunshineDeviceId].Primary);
            if (rememberedPrimary != null && primary != null && rememberedPrimary.GdiName != primary.GdiName)
            {
                Step(result, $"按记忆把主屏恢复为 {rememberedPrimary.Label}");
                primary = rememberedPrimary;
            }
        }
        var physicalRects = new List<Rect>();
        Rect? anchor = null;
        if (primary != null)
        {
            var pp = remembered ? _state.PhysicalLayout[primary.SunshineDeviceId] : null;
            var px = pp?.X ?? primary.PositionX;
            var py = pp?.Y ?? primary.PositionY;
            items.Add(new LayoutItem(primary) { Attached = true, Primary = true, X = px, Y = py });
            anchor = new Rect(px, py, primary.Width, primary.Height);
            physicalRects.Add(anchor.Value);
            foreach (var other in physicalActive.Where(d => d.GdiName != primary.GdiName))
            {
                var op = remembered ? _state.PhysicalLayout[other.SunshineDeviceId] : null;
                var ox = op?.X ?? other.PositionX;
                var oy = op?.Y ?? other.PositionY;
                items.Add(new LayoutItem(other) { Attached = true, X = ox, Y = oy });
                physicalRects.Add(new Rect(ox, oy, other.Width, other.Height));
            }
        }

        var cursorX = anchor.HasValue ? anchor.Value.X + anchor.Value.Width : 0;
        var belowY = 0;
        foreach (var spec in specs)
        {
            var d = parsec.FirstOrDefault(p => p.ParsecSlot == spec.Slot);
            if (d == null) continue;
            var (rw, rh) = ResolveResolution(profile, spec, d.GdiName);
            var hz = ResolveHz(profile, spec, d.GdiName, rw, rh);
            var mode = PendingOrTargetMode(d, rw, rh, hz, result, spec);
            var placement = spec.Clone();
            placement.Width = mode.Width;
            placement.Height = mode.Height;
            var (x, y) = anchor.HasValue ? PlaceRelative(placement, anchor.Value, cursorX, belowY) : (cursorX, 0);
            if (spec.Placement == Placement.Custom && spec.X.HasValue && spec.Y.HasValue)
            {
                // a remembered position that overlaps a physical display is a snapshot taken mid hot-plug: drop it
                var want = new Rect(spec.X.Value, spec.Y.Value, mode.Width, mode.Height);
                if (physicalRects.Any(r => r.Overlaps(want)))
                {
                    Step(result, $"⚠ 虚拟屏 #{spec.Slot + 1} 记住的位置 ({spec.X},{spec.Y}) 与物理显示器重叠，改回默认摆放（主屏右侧）");
                    spec.Placement = Placement.Right;
                    spec.X = null;
                    spec.Y = null;
                    _settings.Save();
                    (x, y) = anchor.HasValue ? PlaceRelative(placement, anchor.Value, cursorX, belowY) : (cursorX, 0);
                }
                else
                {
                    x = spec.X.Value;
                    y = spec.Y.Value;
                }
            }
            items.Add(new LayoutItem(d)
            {
                Attached = true,
                Width = mode.Width,
                Height = mode.Height,
                RefreshRate = mode.RefreshRate,
                Orientation = 0,
                X = x,
                Y = y,
                Primary = primary == null && spec.Slot == 0
            });
            if (spec.Placement == Placement.Below) belowY += mode.Height; else cursorX = x + mode.Width;
        }

        var r = DisplayManager.ApplyLayout(items);
        Step(result, (r.Success ? "✓ " : "⚠ ") + r);
        if (!r.Success)
        {
            result.Success = false;
            return;
        }

        // verify + retry once (Windows sometimes needs a second pass right after a monitor arrives)
        Thread.Sleep(800);
        var check = DisplayManager.Enumerate();
        var wrong = specs.Where(spec =>
        {
            var d = check.FirstOrDefault(p => IsManagedVirtual(p) && p.ParsecSlot == spec.Slot);
            var (rw, rh) = ResolveResolution(profile, spec, d?.GdiName);
            var hz = ResolveHz(profile, spec, d?.GdiName, rw, rh);
            return d == null || !d.Active || d.Width != rw || d.Height != rh || Math.Abs(d.RefreshRate - hz) > 1;
        }).ToList();
        if (wrong.Count > 0)
        {
            Step(result, $"复核发现 {wrong.Count} 块虚拟屏模式未生效，重试一次");
            Thread.Sleep(1200);
            r = DisplayManager.ApplyLayout(items);
            Step(result, (r.Success ? "✓ " : "⚠ ") + r);
            if (!r.Success) result.Success = false;
        }
    }

    /// <param name="display">当前虚拟屏的真实模式。</param>
    /// <param name="width">所需渲染宽度。</param>
    /// <param name="height">所需渲染高度。</param>
    /// <param name="hz">所需刷新率。</param>
    /// <param name="result">方案执行日志。</param>
    /// <param name="spec">用于检查待生效模式的虚拟屏设置。</param>
    private DisplayMode PendingOrTargetMode(DisplayInfo display, int width, int height, int hz, ApplyResult result, VirtualDisplaySpec spec)
    {
        if (display.IsReady && IsReplugPending(spec.Slot) && IsSpecStreaming(spec)
            && !DisplayManager.HasMode(display.GdiName, width, height, hz))
        {
            Step(result, $"虚拟屏 #{spec.Slot + 1} 的新模式待生效，保持当前 {display.ModeText}");
            var current = DisplayManager.GetModes(display.GdiName, display.Width, display.Height)
                .OrderBy(m => Math.Abs(m.RefreshRate - display.RefreshRate)).FirstOrDefault();
            return current ?? new DisplayMode(display.Width, display.Height, display.RefreshRate, display.Orientation);
        }
        return PickMode(display.GdiName, width, height, hz, result, spec.Slot);
    }

    private static DisplayMode PickMode(string gdi, int width, int height, int hz, ApplyResult result, int slot)
    {
        var modes = DisplayManager.GetModes(gdi, width, height).Where(m => m.Orientation == 0).ToList();
        var exact = modes.FirstOrDefault(m => m.RefreshRate == hz);
        if (exact != null) return exact;
        var fallback = modes.OrderBy(m => Math.Abs(m.RefreshRate - hz)).FirstOrDefault()
                       ?? DisplayManager.GetModes(gdi).FirstOrDefault(m => m.Orientation == 0)
                       ?? new DisplayMode(width, height, hz, 0);
        Log.Warn($"虚拟屏 #{slot + 1} 没有 {width}x{height}@{hz}，改用 {fallback}");
        result.Steps.Add($"⚠ 虚拟屏 #{slot + 1} 改用模式 {fallback}");
        return fallback;
    }

    private void ApplyVirtualOnlyLayout(ApplyResult result, Profile profile, VirtualDisplaySpec spec, DisplayInfo parsec, List<DisplayInfo> all)
    {
        var (rw, rh) = ResolveResolution(profile, spec, parsec.GdiName);
        var hz = ResolveHz(profile, spec, parsec.GdiName, rw, rh);
        var mode = PendingOrTargetMode(parsec, rw, rh, hz, result, spec);

        // 1) mode first, while the display is still part of the extended desktop
        var pre = DisplayManager.ApplyLayout(new[]
        {
            new LayoutItem(parsec) { Attached = true, Width = mode.Width, Height = mode.Height, RefreshRate = mode.RefreshRate, Orientation = 0 }
        });
        Step(result, (pre.Success ? "✓ " : "⚠ ") + "虚拟屏模式: " + pre);
        if (!pre.Success) { result.Success = false; return; }

        // 2) activate only the virtual display
        var code = DisplayManager.SetActiveTargets(new[] { (parsec.AdapterId, parsec.TargetId) });
        if (code != 0)
        {
            Step(result, $"⚠ SetDisplayConfig(仅虚拟屏) 返回 {code}，改用逐个断开物理屏");
            var items = all.Where(d => d.Active && !d.IsVirtual).Select(d => new LayoutItem(d) { Attached = false }).ToList();
            items.Add(new LayoutItem(parsec) { Attached = true, Primary = true, Width = mode.Width, Height = mode.Height, RefreshRate = mode.RefreshRate, Orientation = 0, X = 0, Y = 0 });
            var r = DisplayManager.ApplyLayout(items);
            Step(result, (r.Success ? "✓ " : "✗ ") + r);
            if (!r.Success) result.Success = false;
        }
        else
        {
            Step(result, "✓ 已切换为仅虚拟屏拓扑");
        }

        var after = DisplayManager.WaitFor(l => l.Where(d => d.Active).All(IsManagedVirtual) && l.Any(d => d.Active && IsManagedVirtual(d)), TimeSpan.FromSeconds(12));
        var v = after.FirstOrDefault(d => IsManagedVirtual(d) && d.Active);
        if (v == null)
        {
            Step(result, "✗ 虚拟屏没有成为唯一激活显示器，恢复扩展拓扑");
            DisplayManager.SetTopology(NativeMethods.SDC_TOPOLOGY_EXTEND);
            result.Success = false;
            return;
        }
        if (v.Width != mode.Width || v.Height != mode.Height || Math.Abs(v.RefreshRate - mode.RefreshRate) > 1)
        {
            var fix = DisplayManager.ApplyLayout(new[]
            {
                new LayoutItem(v) { Attached = true, Primary = true, Width = mode.Width, Height = mode.Height, RefreshRate = mode.RefreshRate, Orientation = 0, X = 0, Y = 0 }
            });
            Step(result, (fix.Success ? "✓ " : "⚠ ") + "重新应用虚拟屏模式: " + fix);
            if (!fix.Success) { result.Success = false; return; }
        }
        Step(result, $"✓ 仅副屏模式: {v.GdiName} {v.ModeText}");
    }

    private void ApplyCloneLayout(ApplyResult result, Profile profile, VirtualDisplaySpec spec, DisplayInfo parsec, DisplayInfo? primary)
    {
        var (rw, rh) = ResolveResolution(profile, spec, parsec.GdiName);
        var hz = ResolveHz(profile, spec, parsec.GdiName, rw, rh);
        var mode = PickMode(parsec.GdiName, rw, rh, hz, result, spec.Slot);
        var pre = DisplayManager.ApplyLayout(new[]
        {
            new LayoutItem(parsec) { Attached = true, Width = mode.Width, Height = mode.Height, RefreshRate = mode.RefreshRate, Orientation = 0 }
        });
        Step(result, (pre.Success ? "✓ " : "⚠ ") + "虚拟屏模式: " + pre);
        if (!pre.Success) { result.Success = false; return; }
        var code = DisplayManager.SetTopology(NativeMethods.SDC_TOPOLOGY_CLONE);
        if (code != 0)
        {
            Step(result, $"✗ 切换复制拓扑失败 ({code})");
            result.Success = false;
            return;
        }
        DisplayManager.WaitFor(l => l.Count(d => d.Active) >= 2, TimeSpan.FromSeconds(10));
        Step(result, "✓ 复制模式已启用" + (primary != null ? $"（源: {primary.Label}）" : string.Empty));
    }

    // ------------------------------------------------------------------ sunshine
    private void ReconcileInstances(ApplyResult result, Dictionary<int, string> mapping, Dictionary<int, DdOptions> ddMap, CancellationToken ct)
    {
        var tasks = new List<Task>();
        foreach (var spec in _settings.Instances.OrderBy(i => i.Id))
        {
            var rt = _instances.Get(spec);
            if (mapping.TryGetValue(spec.Id, out var outputId) && spec.Enabled)
            {
                var previousOutput = rt.DesiredOutputId ?? string.Empty;
                var changed = _instances.EnsureConfig(spec, outputId, ddMap.GetValueOrDefault(spec.Id) ?? DdOptions.Disabled, out var msg);
                var alive = rt.IsAlive || _instances.Adopt(spec);
                var target = string.IsNullOrEmpty(outputId) ? "主屏" : outputId;
                if (alive && !changed)
                {
                    Step(result, $"实例 {spec.Id} ({spec.Name}, 端口 {spec.Port}) 已在运行，抓取 {target}");
                    continue;
                }
                var sameOutput = string.Equals(previousOutput, outputId ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                if (alive && sameOutput && (rt.State == InstanceState.Streaming || _instances.StreamingClientAddresses(spec).Count > 0))
                {
                    // never cut a running session for a display-device option change: EnsureConfig marked the runtime
                    // ConfigDirty and the watchdog restarts the instance once the client is gone
                    Step(result, $"实例 {spec.Id} 配置已更新，但正在串流：客户端断开后再重启生效");
                    continue;
                }
                Step(result, alive ? $"实例 {spec.Id} 配置变化，重启以抓取 {target}" : $"启动实例 {spec.Id} ({spec.Name}, 端口 {spec.Port}) 抓取 {target}");
                tasks.Add(Task.Run(async () =>
                {
                    // credentials first (the instance is about to be (re)started anyway, so no extra disruption)
                    await _instances.EnsureCredentialsAsync(spec, allowRestart: true).ConfigureAwait(false);
                    var ok = alive ? await _instances.RestartAsync(spec, ct).ConfigureAwait(false) : await _instances.StartAsync(spec, ct).ConfigureAwait(false);
                    if (!ok)
                    {
                        result.Success = false;
                        Step(result, $"✗ 实例 {spec.Id} 未能就绪: {rt.LastError}");
                    }
                }, ct));
            }
            else if (rt.IsAlive || _instances.Adopt(spec))
            {
                Step(result, $"停止不再需要的实例 {spec.Id}");
                tasks.Add(_instances.StopAsync(spec));
            }
        }
        Task.WaitAll(tasks.ToArray(), ct);

        // capture-target verification from the Sunshine logs
        foreach (var (id, outputId) in mapping)
        {
            if (string.IsNullOrEmpty(outputId)) continue;
            var spec = _settings.Instance(id);
            if (spec == null) continue;
            Thread.Sleep(600);
            var verified = _instances.VerifyCaptureTarget(spec, outputId);
            Step(result, verified switch
            {
                true => $"✓ 实例 {id} 日志确认虚拟屏 {outputId} 可用",
                false => $"⚠ 实例 {id} 日志中的显示设备列表不包含 {outputId}（可能刚启动，稍后由守护复核）",
                _ => $"实例 {id} 日志尚未输出显示设备列表"
            });
        }
    }

    // ------------------------------------------------------------------ light-weight checks for the watchdog
    public sealed record HealthReport(bool VirtualDisplaysOk, int ParsecActive, int ParsecPresent, int ParsecExpected, List<int> MissingInstances, List<int> DriftedInstances, List<DisplayInfo> Displays, bool IdleOff);

    public HealthReport CheckHealth()
    {
        var displays = DisplayManager.Enumerate();
        var profile = _settings.Profile(_state.ActiveProfileId);
        var idleOff = profile != null && profile.IdleOff && profile.Mode is ProfileMode.Extend or ProfileMode.VirtualOnly;
        var parsecActive = displays.Count(d => IsManagedVirtual(d) && d.Active);
        var parsecPresent = displays.Count(d => IsManagedVirtual(d));
        var expected = _state.ExpectedVirtualDisplays;
        var missing = new List<int>();
        var drifted = new List<int>();
        foreach (var id in _state.ExpectedInstances)
        {
            var spec = _settings.Instance(id);
            if (spec == null || !spec.Enabled) continue;
            var rt = _instances.Get(spec);
            if (!rt.IsAlive && !_instances.Adopt(spec)) missing.Add(id);
            if (_state.InstanceOutputIds.TryGetValue(id, out var outputId) && !string.IsNullOrEmpty(outputId))
            {
                var d = displays.FirstOrDefault(x => x.SunshineDeviceId.Equals(outputId, StringComparison.OrdinalIgnoreCase));
                // in stand-by mode the display is allowed to be present-but-inactive
                if (d == null || (!d.Active && !idleOff)) drifted.Add(id);
            }
        }
        var cloned = profile != null && profile.Mode != ProfileMode.Clone &&
            DisplayManager.SharesPhysicalSource(displays);
        var ok = (idleOff ? parsecPresent >= expected : parsecActive >= expected) && !cloned;
        return new HealthReport(ok, parsecActive, parsecPresent, expected, missing, drifted, displays, idleOff);
    }
}
