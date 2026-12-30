namespace MoonlightHub.Core;

/// <summary>Parsec Virtual Display Driver 兼容后端：仅作为可选虚拟屏提供方，不再强绑定整个 Moonlight Hub。</summary>
public sealed class ParsecVddBackend : IVirtualDisplayBackend
{
    private readonly ParsecVdd _vdd;
    private readonly Func<VddRecovery> _recovery;

    /// <param name="vdd">底层 ParsecVdd 设备句柄客户端。</param>
    /// <param name="recovery">共享的驱动恢复与退避协调器。</param>
    internal ParsecVddBackend(ParsecVdd vdd, Func<VddRecovery> recovery)
    {
        _vdd = vdd;
        _recovery = recovery;
    }

    public VirtualDisplayBackendKind Kind => VirtualDisplayBackendKind.ParsecLegacy;
    public string DisplayName => "Parsec VDD（兼容后端）";
    public bool RequiresKeepAlive => true;

    public VirtualDisplayBackendSnapshot Probe()
    {
        if (!OperatingSystem.IsWindows())
            return new(Kind, DisplayName, VirtualDisplayBackendHealth.Unsupported, "仅 Windows 支持虚拟显示驱动");

        if (_vdd.IsOpen && _vdd.IsPinging)
        {
            return new(Kind, DisplayName, VirtualDisplayBackendHealth.Ready,
                $"已连接（v0.{_vdd.Version} · {(_vdd.IsNativeKeepAlive ? "原生" : "托管")}保活 {_vdd.PingIntervalMs}ms）",
                _vdd.DevicePath ?? string.Empty,
                RequiresKeepAlive: true,
                CanRepair: true);
        }

        if (ParsecVdd.IsDriverPresent())
        {
            return new(Kind, DisplayName, VirtualDisplayBackendHealth.Available,
                "兼容驱动已就绪，待连接",
                _vdd.LastError ?? string.Empty,
                RequiresKeepAlive: true,
                CanRepair: true);
        }

        var state = ParsecVdd.QueryDeviceState();
        var health = state.Health switch
        {
            ParsecVdd.DeviceHealth.Ok => VirtualDisplayBackendHealth.Available,
            ParsecVdd.DeviceHealth.Disabled => VirtualDisplayBackendHealth.Disabled,
            ParsecVdd.DeviceHealth.Missing => VirtualDisplayBackendHealth.Missing,
            _ => VirtualDisplayBackendHealth.Problem
        };
        return new(Kind, DisplayName, health, state.Text, state.InstanceId,
            RequiresKeepAlive: true,
            CanInstall: health == VirtualDisplayBackendHealth.Missing && ParsecVdd.HasBundledSetup,
            CanRepair: !state.NeedsReboot && health is VirtualDisplayBackendHealth.Disabled or VirtualDisplayBackendHealth.Problem,
            InstanceId: state.InstanceId,
            NeedsReboot: state.NeedsReboot);
    }

    public bool EnsureOpen() => _vdd.IsOpen || _vdd.Open();
    public int AddDisplay() => _recovery().AddDisplay();
    public bool RemoveDisplay(int index) { _vdd.RemoveDisplay(index); return true; }
    public void RemoveAll() => _vdd.RemoveAll();

    public (bool Ok, string Message) RepairOrEnable(bool manual)
    {
        var r = manual ? _recovery().RestartManually() : _recovery().EnsureReady();
        return (r.Ok, r.Message);
    }

    public (bool Ok, string Message) Install() => ParsecVdd.InstallDriver();
}

/// <summary>
/// 虚拟屏管理器：统一协调多个虚拟屏后端，按「开源 IddCx → Parsec 兼容 → 物理主屏直出」自动择优，
/// 确保即使删除或禁用 Parsec 驱动，Moonlight Hub 也能保持物理投屏与键鼠互通正常运行。
/// </summary>
public sealed class VirtualDisplayManager
{
    private readonly HubSettings _settings;
    private readonly IReadOnlyList<IVirtualDisplayBackend> _backends;

    /// <param name="settings">Hub 配置（保存首选后端策略与降级开关）。</param>
    /// <param name="backends">按优先级注册的虚拟屏后端列表。</param>
    public VirtualDisplayManager(HubSettings settings, IReadOnlyList<IVirtualDisplayBackend> backends)
    {
        _settings = settings;
        _backends = backends;
    }

    /// <summary>当前所有已注册后端的最新状态快照。</summary>
    public List<VirtualDisplayBackendSnapshot> ProbeAll() => _backends.Select(b => b.Probe()).ToList();

    /// <summary>按用户配置与可用性选出当前生效的后端；均不可用或选择物理直出时返回 null。</summary>
    public IVirtualDisplayBackend? SelectActiveBackend()
    {
        var preferred = _settings.VirtualDisplayBackend;
        if (preferred == VirtualDisplayBackendKind.PhysicalOnly) return null;

        if (preferred != VirtualDisplayBackendKind.Auto)
        {
            var chosen = _backends.FirstOrDefault(b => b.Kind == preferred);
            return chosen != null && chosen.Probe().IsUsable ? chosen : null;
        }

        // Auto：优先内置开源签名 IddCx（MttVDD v24.12.24，零 Parsec、免保活）；仅在其不可用时回退兼容 Parsec
        var openIdd = _backends.FirstOrDefault(b => b.Kind == VirtualDisplayBackendKind.OpenIdd);
        if (openIdd != null && openIdd.Probe().IsUsable) return openIdd;
        var parsec = _backends.FirstOrDefault(b => b.Kind == VirtualDisplayBackendKind.ParsecLegacy);
        if (parsec != null && parsec.Probe().IsUsable) return parsec;
        return null;
    }

    /// <summary>返回面向界面的简洁当前状态描述，无虚拟屏驱动时清晰说明已切入物理直出模式。</summary>
    public VirtualDisplayBackendSnapshot CurrentSummary()
    {
        if (!OperatingSystem.IsWindows())
            return new(VirtualDisplayBackendKind.PhysicalOnly, "物理屏直出（Linux）", VirtualDisplayBackendHealth.Ready, "当前系统使用原生物理显示器");

        if (_settings.VirtualDisplayBackend == VirtualDisplayBackendKind.PhysicalOnly)
            return new(VirtualDisplayBackendKind.PhysicalOnly, "物理屏直出模式", VirtualDisplayBackendHealth.Ready, "已手动设为不依赖虚拟屏驱动，直接串流物理显示器");

        var all = ProbeAll();
        var usable = _settings.VirtualDisplayBackend == VirtualDisplayBackendKind.Auto
            ? all.FirstOrDefault(s => s.Kind == VirtualDisplayBackendKind.OpenIdd && s.IsUsable)
              ?? all.FirstOrDefault(s => s.Kind == VirtualDisplayBackendKind.ParsecLegacy && s.IsUsable)
            : all.FirstOrDefault(s => s.Kind == _settings.VirtualDisplayBackend && s.IsUsable);

        if (usable != null) return usable;

        var pendingReboot = all.FirstOrDefault(s => s.NeedsReboot);
        if (pendingReboot != null)
        {
            return new(pendingReboot.Kind,
                "虚拟副屏（系统待重启）",
                VirtualDisplayBackendHealth.Problem,
                ParsecVdd.PendingRebootMessage,
                pendingReboot.Detail,
                RequiresKeepAlive: pendingReboot.RequiresKeepAlive,
                CanInstall: false,
                CanRepair: false,
                InstanceId: pendingReboot.InstanceId,
                NeedsReboot: true);
        }

        var disabledOrProblem = all.FirstOrDefault(s => s.Health is VirtualDisplayBackendHealth.Disabled or VirtualDisplayBackendHealth.Problem);
        if (disabledOrProblem != null)
        {
            return new(VirtualDisplayBackendKind.PhysicalOnly,
                "物理屏直出（虚拟屏待恢复）",
                disabledOrProblem.Health,
                $"{disabledOrProblem.DisplayName} 当前不可用（{disabledOrProblem.Summary}），Hub 已自动保持物理主屏投屏与键鼠互通可用",
                disabledOrProblem.Detail,
                RequiresKeepAlive: disabledOrProblem.RequiresKeepAlive,
                CanInstall: all.Any(s => s.CanInstall),
                CanRepair: disabledOrProblem.CanRepair,
                InstanceId: disabledOrProblem.InstanceId);
        }

        return new(VirtualDisplayBackendKind.PhysicalOnly,
            "物理屏直出（未装虚拟屏驱动）",
            VirtualDisplayBackendHealth.Missing,
            "未检测到虚拟屏驱动；Hub 仍可正常进行物理屏投屏与键鼠共享",
            "如需无物理屏独立副屏，可安装 Virtual Display Driver / SudoVDA 或启用随附兼容驱动",
            CanInstall: all.Any(s => s.CanInstall));
    }

    private readonly object _nameCacheGate = new();
    private string? _cachedBackendName;
    private VirtualDisplayBackendKind _cachedBackendKind;
    private long _cachedBackendTicks;

    /// <summary>清除后端名称缓存与各后端 PnP 探测缓存。</summary>
    public void InvalidateCache()
    {
        Interlocked.Exchange(ref _cachedBackendTicks, 0);
        foreach (var b in _backends)
            if (b is IddVirtualDisplayBackend idd) idd.InvalidateCache();
    }

    public string ActiveBackendName
    {
        get
        {
            var now = DateTime.UtcNow.Ticks;
            var kind = _settings.VirtualDisplayBackend;
            var cachedAt = Interlocked.Read(ref _cachedBackendTicks);
            if (cachedAt > 0 && now - cachedAt < TimeSpan.FromSeconds(10).Ticks)
            {
                lock (_nameCacheGate)
                    if (_cachedBackendName != null && _cachedBackendKind == kind)
                        return _cachedBackendName;
            }
            var name = SelectActiveBackend()?.DisplayName ?? "物理屏直出";
            lock (_nameCacheGate)
            {
                _cachedBackendName = name;
                _cachedBackendKind = kind;
            }
            Interlocked.Exchange(ref _cachedBackendTicks, now);
            return name;
        }
    }

    public bool HasUsableVirtualDriver => SelectActiveBackend() != null;

    /// <param name="kind">指定要查找的后端类型。</param>
    public IVirtualDisplayBackend? GetBackend(VirtualDisplayBackendKind kind) =>
        _backends.FirstOrDefault(b => b.Kind == kind);
}
