namespace MoonlightHub.Core;

/// <summary>虚拟屏驱动后端选择策略。</summary>
public enum VirtualDisplayBackendKind
{
    /// <summary>自动优先稳定可用的 Parsec VDD，其次尝试开源 IddCx 虚拟屏驱动。</summary>
    Auto,
    /// <summary>开源 Windows IddCx 虚拟屏驱动（如 Virtual-Display-Driver / SudoVDA / IddSampleDriver，无需 50ms 保活）。</summary>
    OpenIdd,
    /// <summary>兼容旧版 Parsec Virtual Display Driver。</summary>
    ParsecLegacy,
    /// <summary>纯物理屏模式：不依赖也不触碰任何虚拟屏驱动。</summary>
    PhysicalOnly
}

/// <summary>虚拟屏驱动后端的健康状态。</summary>
public enum VirtualDisplayBackendHealth
{
    /// <summary>已连接并就绪，可立即创建/管理虚拟屏。</summary>
    Ready,
    /// <summary>驱动已安装且正常，尚未打开。</summary>
    Available,
    /// <summary>设备存在但被禁用。</summary>
    Disabled,
    /// <summary>设备存在但处于异常状态（例如代码 43）。</summary>
    Problem,
    /// <summary>未检测到该驱动。</summary>
    Missing,
    /// <summary>当前平台不支持。</summary>
    Unsupported
}

/// <summary>某个虚拟屏驱动后端的状态快照。</summary>
public sealed record VirtualDisplayBackendSnapshot(
    VirtualDisplayBackendKind Kind,
    string DisplayName,
    VirtualDisplayBackendHealth Health,
    string Summary,
    string Detail = "",
    bool RequiresKeepAlive = false,
    bool CanInstall = false,
    bool CanRepair = false,
    string InstanceId = "",
    bool NeedsReboot = false)
{
    public bool IsUsable => Health is VirtualDisplayBackendHealth.Ready or VirtualDisplayBackendHealth.Available;
}

/// <summary>虚拟屏驱动后端统一接口，隔离 Parsec / IddCx 等具体驱动实现。</summary>
public interface IVirtualDisplayBackend
{
    VirtualDisplayBackendKind Kind { get; }
    string DisplayName { get; }
    bool RequiresKeepAlive { get; }
    VirtualDisplayBackendSnapshot Probe();
    bool EnsureOpen();
    int AddDisplay();
    bool RemoveDisplay(int index);
    void RemoveAll();
    (bool Ok, string Message) RepairOrEnable(bool manual);
    (bool Ok, string Message) Install();
}
