using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using MoonlightHub.Native;

namespace MoonlightHub.Core;

/// <summary>
/// 内置开源 Windows Indirect Display Driver (IddCx / MttVDD) 虚拟屏后端：
/// 随 Moonlight Hub 附带 SignPath 签名驱动（drivers\vdd\MttVDD.inf），无需安装 Parsec，无需 50ms 持续保活，
/// 通过命名管道 \\.\pipe\MTTVirtualDisplayPipe 实时动态增减虚拟副屏，并直接管理 vdd_settings.xml 分辨率表。
/// </summary>
public sealed class IddVirtualDisplayBackend : IVirtualDisplayBackend
{
    public const string PipeName = "MTTVirtualDisplayPipe";
    public const string PrimaryConfigDir = @"C:\VirtualDisplayDriver";
    public static string PrimaryConfigPath => Path.Combine(PrimaryConfigDir, "vdd_settings.xml");
    public static string BundledDir => Path.Combine(Paths.ExeDir, "drivers", "vdd");
    public static string BundledInfPath => Path.Combine(BundledDir, "MttVDD.inf");
    public static string BundledConfigPath => Path.Combine(BundledDir, "vdd_settings.xml");
    public static bool HasBundledDriver => File.Exists(BundledInfPath);

    /// <summary>已知开源/通用 IddCx 虚拟屏驱动的硬件 ID 特征。</summary>
    internal static readonly (string HardwareIdPrefix, string DriverTitle, string MonitorToken)[] KnownDrivers =
    [
        (@"Root\MttVDD", "内置开源虚拟屏驱动 (MttVDD)", "MTT1337"),
        (@"Root\SudoVDA", "SudoVDA 虚拟屏驱动 (IddCx)", "SUDVDA"),
        (@"Root\IddSampleDriver", "IddSampleDriver (IddCx)", "LNX0000"),
    ];

    /// <summary>Virtual-Display-Driver 默认配置文件搜索位置。</summary>
    private static readonly string[] DefaultConfigCandidates =
    [
        PrimaryConfigPath,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VirtualDisplayDriver", "vdd_settings.xml"),
        BundledConfigPath,
    ];

    private readonly Func<IddDeviceProbe?> _probeDevice;
    private readonly Func<string?> _findConfigPath;
    private readonly bool _useLiveCache;
    private readonly object _probeCacheGate = new();
    private IddDeviceProbe? _cachedProbe;
    private long _cachedProbeTicks;

    internal sealed record IddDeviceProbe(string DriverTitle, string HardwareId, string InstanceId, VirtualDisplayBackendHealth Health, string Detail);

    public IddVirtualDisplayBackend() : this(ProbePnpDevice, FindConfigFile, useLiveCache: true) { }

    /// <param name="probeDevice">PnP 设备探测委托（测试时注入纯内存桩）。</param>
    /// <param name="findConfigPath">配置文件定位委托（测试时注入临时路径）。</param>
    internal IddVirtualDisplayBackend(Func<IddDeviceProbe?> probeDevice, Func<string?> findConfigPath, bool useLiveCache = false)
    {
        _probeDevice = probeDevice;
        _findConfigPath = findConfigPath;
        _useLiveCache = useLiveCache;
    }

    /// <summary>清除 PnP 探测缓存，使下一次 Probe 立即查询系统设备树。</summary>
    public void InvalidateCache() => Interlocked.Exchange(ref _cachedProbeTicks, 0);

    private IddDeviceProbe? ProbeDeviceCached()
    {
        if (!_useLiveCache) return _probeDevice();
        var now = DateTime.UtcNow.Ticks;
        var cachedAt = Interlocked.Read(ref _cachedProbeTicks);
        if (cachedAt > 0 && now - cachedAt < TimeSpan.FromSeconds(10).Ticks)
        {
            lock (_probeCacheGate) return _cachedProbe;
        }
        var fresh = _probeDevice();
        lock (_probeCacheGate) _cachedProbe = fresh;
        Interlocked.Exchange(ref _cachedProbeTicks, now);
        return fresh;
    }

    public VirtualDisplayBackendKind Kind => VirtualDisplayBackendKind.OpenIdd;
    public string DisplayName => ProbeDeviceCached()?.DriverTitle ?? "内置开源虚拟屏驱动 (MttVDD)";
    public bool RequiresKeepAlive => false;

    public VirtualDisplayBackendSnapshot Probe()
    {
        if (!OperatingSystem.IsWindows())
            return new(Kind, DisplayName, VirtualDisplayBackendHealth.Unsupported, "仅 Windows 支持虚拟显示驱动");

        var dev = ProbeDeviceCached();
        if (dev == null)
        {
            return new(Kind, "内置开源虚拟屏驱动（未安装）", VirtualDisplayBackendHealth.Missing,
                HasBundledDriver ? "已随附签名开源驱动 (MttVDD)，点击即可一键安装，无需 Parsec" : "未检测到 MttVDD / SudoVDA 开源虚拟屏驱动",
                BundledInfPath,
                RequiresKeepAlive: false,
                CanInstall: HasBundledDriver);
        }
        return new(
            Kind,
            dev.DriverTitle,
            dev.Health,
            dev.Health switch
            {
                VirtualDisplayBackendHealth.Ready or VirtualDisplayBackendHealth.Available => $"{dev.DriverTitle} 运行正常（原生 IddCx，免保活、零 Parsec）",
                VirtualDisplayBackendHealth.Disabled => $"{dev.DriverTitle} 已被禁用",
                _ => $"{dev.DriverTitle} 状态异常：{dev.Detail}"
            },
            dev.Detail,
            RequiresKeepAlive: false,
            CanInstall: false,
            CanRepair: dev.Health is VirtualDisplayBackendHealth.Disabled or VirtualDisplayBackendHealth.Problem,
            InstanceId: dev.InstanceId);
    }

    public bool EnsureOpen() => Probe().IsUsable;

    public int AddDisplay()
    {
        var configPath = EnsureConfigExists();
        var next = AdjustMonitorCount(configPath, +1);
        ApplyCountLive(next);
        return Math.Max(0, next - 1);
    }

    public bool RemoveDisplay(int index)
    {
        var configPath = EnsureConfigExists();
        var next = AdjustMonitorCount(configPath, -1);
        ApplyCountLive(next);
        return true;
    }

    public void RemoveAll()
    {
        var configPath = EnsureConfigExists();
        SetMonitorCount(configPath, 0);
        ApplyCountLive(0);
    }

    /// <summary>读取 vdd_settings.xml 当前登记的虚拟屏数量，失败返回 null。</summary>
    /// <param name="configPath">vdd_settings.xml 路径。</param>
    internal static int? ReadMonitorCount(string configPath)
    {
        try
        {
            var doc = XDocument.Load(configPath);
            var text = doc.Descendants("count").FirstOrDefault()?.Value.Trim();
            return int.TryParse(text, out var v) ? v : null;
        }
        catch { return null; }
    }

    /// <summary>直接将虚拟屏数量调整为 <paramref name="count"/>；数量已一致且系统已枚举出目标数时跳过适配器重启。</summary>
    /// <param name="count">期望虚拟屏数量（0..8）。</param>
    public bool SetDisplayCount(int count)
    {
        var clamped = Math.Clamp(count, 0, 8);
        var configPath = EnsureConfigExists();
        var previous = ReadMonitorCount(configPath);
        if (previous != clamped) SetMonitorCount(configPath, clamped);
        if (previous == clamped && OperatingSystem.IsWindows())
        {
            try
            {
                if (DisplayManager.Enumerate().Count(d => d.IsOpenIddVirtual) == clamped)
                    return true;
            }
            catch { }
        }
        return ApplyCountLive(clamped);
    }

    /// <summary>确保 vdd_settings.xml 中包含指定分辨率和刷新率，并在变更后通过 pnputil 重启适配器生效。</summary>
    /// <param name="width">目标宽度。</param>
    /// <param name="height">目标高度。</param>
    /// <param name="refreshRate">目标刷新率。</param>
    public (bool Ok, string Message) EnsureResolutionMode(int width, int height, int refreshRate)
    {
        var configPath = EnsureConfigExists();
        var changed = UpsertResolutionInXml(configPath, width, height, refreshRate);
        if (changed)
        {
            RestartAdapterIfPresent();
            return (true, $"已将 {width}×{height}@{refreshRate}Hz 写入内置虚拟屏配置并重启适配器生效");
        }
        return (true, $"内置虚拟屏配置已包含 {width}×{height}@{refreshRate}Hz");
    }

    /// <summary>读取当前 vdd_settings.xml 中登记的自定义分辨率列表。</summary>
    public List<(int Width, int Height, int Hz)> ReadModes()
    {
        var path = _findConfigPath();
        if (path == null || !File.Exists(path)) return [];
        try
        {
            var doc = XDocument.Load(path);
            var list = new List<(int, int, int)>();
            foreach (var r in doc.Descendants("resolution"))
            {
                if (int.TryParse(r.Element("width")?.Value.Trim(), out var w)
                    && int.TryParse(r.Element("height")?.Value.Trim(), out var h)
                    && int.TryParse(r.Element("refresh_rate")?.Value.Trim(), out var hz))
                    list.Add((w, h, hz));
            }
            return list;
        }
        catch { return []; }
    }

    public (bool Ok, string Message) RepairOrEnable(bool manual)
    {
        var dev = _probeDevice();
        if (dev == null || string.IsNullOrWhiteSpace(dev.InstanceId))
            return (false, "未检测到已安装的开源虚拟屏设备");
        if (dev.Health == VirtualDisplayBackendHealth.Disabled && !manual)
            return (false, "开源虚拟屏设备已禁用，需用户手动启用");
        var verb = dev.Health == VirtualDisplayBackendHealth.Disabled ? "/enable-device" : "/restart-device";
        var (code, output) = ProcessUtil.Run("pnputil.exe", $"{verb} \"{dev.InstanceId}\"", 30000);
        return code == 0 ? (true, $"{dev.DriverTitle} 已恢复") : (false, $"操作失败（退出码 {code}）: {output.Trim()}");
    }

    /// <summary>
    /// 零外部工具纯 Win32 安装内置 SignPath 签名 MttVDD 驱动：
    /// 自动初始化 C:\VirtualDisplayDriver\vdd_settings.xml、注册 Root\MttVDD 设备节点并绑定 INF。
    /// </summary>
    public (bool Ok, string Message) Install()
    {
        if (!OperatingSystem.IsWindows()) return (false, "仅 Windows 支持安装虚拟屏驱动");
        if (!HasBundledDriver)
            return (false, $"未找到随附的开源驱动：{BundledInfPath}");

        if (!ProcessUtil.IsElevated())
        {
            var code = ProcessUtil.RunSelfElevated("--elevated install-idd-driver");
            return code == 0 ? (true, "内置开源虚拟屏驱动已安装就绪") : (false, $"驱动安装失败（退出码 {code}）");
        }

        InvalidateCache();
        try
        {
            EnsureConfigExists();

            // 1. 先导入签名 INF 到驱动存储
            var (stageCode, stageOut) = ProcessUtil.Run("pnputil.exe", $"/add-driver \"{BundledInfPath}\" /install", 60000);
            Log.Info($"IddCx 安装: pnputil /add-driver => {stageCode}: {stageOut.Replace(Environment.NewLine, " ")}");

            // 2. 若尚无 Root\MttVDD 设备节点，使用 SetupAPI 原生创建并立即绑定驱动
            var existing = ProbePnpDevice();
            if (existing == null)
            {
                var classGuid = NativeMethods.DisplayClassGuid;
                var infoSet = NativeMethods.SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
                if (infoSet == IntPtr.Zero || infoSet == new IntPtr(-1))
                    return (false, $"创建设备列表失败（Win32 {Marshal.GetLastWin32Error()}）");
                try
                {
                    var devData = new NativeMethods.SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<NativeMethods.SP_DEVINFO_DATA>() };
                    if (!NativeMethods.SetupDiCreateDeviceInfoW(infoSet, "Display", ref classGuid, "Moonlight Hub Virtual Display", IntPtr.Zero, NativeMethods.DICD_GENERATE_ID, ref devData))
                        return (false, $"创建虚拟屏设备节点失败（Win32 {Marshal.GetLastWin32Error()}）");

                    // REG_MULTI_SZ 以双空字符结尾
                    var hwIdBytes = Encoding.Unicode.GetBytes("Root\\MttVDD\0\0");
                    if (!NativeMethods.SetupDiSetDeviceRegistryPropertyW(infoSet, ref devData, NativeMethods.SPDRP_HARDWAREID, hwIdBytes, (uint)hwIdBytes.Length))
                        return (false, $"写入硬件 ID 失败（Win32 {Marshal.GetLastWin32Error()}）");

                    if (!NativeMethods.SetupDiCallClassInstaller(NativeMethods.DIF_REGISTERDEVICE, infoSet, ref devData))
                        return (false, $"注册虚拟屏设备失败（Win32 {Marshal.GetLastWin32Error()}）");
                }
                finally
                {
                    NativeMethods.SetupDiDestroyDeviceInfoList(infoSet);
                }
            }
            else if (existing.Health == VirtualDisplayBackendHealth.Disabled)
            {
                ProcessUtil.Run("pnputil.exe", $"/enable-device \"{existing.InstanceId}\"", 30000);
            }

            if (!NativeMethods.UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, @"Root\MttVDD", BundledInfPath, NativeMethods.INSTALLFLAG_FORCE, out var reboot))
            {
                var err = Marshal.GetLastWin32Error();
                Log.Warn($"UpdateDriverForPlugAndPlayDevicesW 失败: Win32 {err}");
            }

            var deadline = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < deadline)
            {
                var probe = ProbePnpDevice();
                if (probe != null && probe.Health is VirtualDisplayBackendHealth.Ready or VirtualDisplayBackendHealth.Available)
                    return (true, reboot ? "内置开源虚拟屏驱动已安装（建议稍后重启以完全生效）" : "内置开源虚拟屏驱动 (MttVDD) 已安装就绪，零 Parsec 依赖");
                Thread.Sleep(500);
            }

            var finalState = ProbePnpDevice();
            return finalState != null
                ? (false, $"驱动已写入，但设备状态为 {finalState.Health}（{finalState.Detail}）")
                : (false, "驱动安装未生成可用设备节点，请查看运行日志");
        }
        catch (Exception ex)
        {
            Log.Error("安装内置开源虚拟屏驱动失败", ex);
            return (false, "安装失败: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ XML & 命名管道控制

    /// <summary>向 vdd_settings.xml 安全增减虚拟屏数量（纯文件操作，便于单元测试）。</summary>
    /// <param name="configPath">vdd_settings.xml 路径。</param>
    /// <param name="delta">数量增量（+1 或 -1）。</param>
    internal static int AdjustMonitorCount(string configPath, int delta)
    {
        var doc = XDocument.Load(configPath);
        var countElem = doc.Descendants("count").FirstOrDefault()
            ?? throw new InvalidDataException("vdd_settings.xml 缺少 <count> 节点");
        var current = int.TryParse(countElem.Value.Trim(), out var v) ? v : 1;
        var next = Math.Clamp(current + delta, 0, 8);
        countElem.Value = next.ToString();
        doc.Save(configPath);
        return next;
    }

    /// <param name="configPath">vdd_settings.xml 路径。</param>
    /// <param name="count">目标虚拟屏数量。</param>
    internal static void SetMonitorCount(string configPath, int count)
    {
        var doc = XDocument.Load(configPath);
        var countElem = doc.Descendants("count").FirstOrDefault();
        if (countElem == null) return;
        countElem.Value = Math.Clamp(count, 0, 8).ToString();
        doc.Save(configPath);
    }

    /// <summary>在 vdd_settings.xml 中确保存在指定分辨率和全局刷新率，返回文件是否被修改。</summary>
    /// <param name="configPath">vdd_settings.xml 路径。</param>
    /// <param name="width">目标宽度。</param>
    /// <param name="height">目标高度。</param>
    /// <param name="hz">目标刷新率。</param>
    internal static bool UpsertResolutionInXml(string configPath, int width, int height, int hz)
    {
        var doc = XDocument.Load(configPath);
        var root = doc.Root ?? throw new InvalidDataException("vdd_settings.xml 根节点无效");
        var changed = false;

        var global = root.Element("global");
        if (global == null) { global = new XElement("global"); root.Add(global); }
        if (!global.Elements("g_refresh_rate").Any(e => e.Value.Trim() == hz.ToString()))
        {
            global.Add(new XElement("g_refresh_rate", hz));
            changed = true;
        }

        var resolutions = root.Element("resolutions");
        if (resolutions == null) { resolutions = new XElement("resolutions"); root.Add(resolutions); }
        var exists = resolutions.Elements("resolution").Any(r =>
            r.Element("width")?.Value.Trim() == width.ToString()
            && r.Element("height")?.Value.Trim() == height.ToString());
        if (!exists)
        {
            resolutions.AddFirst(new XElement("resolution",
                new XElement("width", width),
                new XElement("height", height),
                new XElement("refresh_rate", hz)));
            changed = true;
        }

        if (changed) doc.Save(configPath);
        return changed;
    }

    private string EnsureConfigExists()
    {
        var existing = _findConfigPath();
        if (existing != null && File.Exists(existing) && !existing.Equals(BundledConfigPath, StringComparison.OrdinalIgnoreCase))
            return existing;

        Directory.CreateDirectory(PrimaryConfigDir);
        if (!File.Exists(PrimaryConfigPath))
        {
            if (File.Exists(BundledConfigPath))
                File.Copy(BundledConfigPath, PrimaryConfigPath, overwrite: false);
            else
                File.WriteAllText(PrimaryConfigPath,
                    "<vdd_settings><monitors><count>0</count></monitors><gpu><friendlyname>default</friendlyname></gpu>"
                    + "<global><g_refresh_rate>60</g_refresh_rate><g_refresh_rate>90</g_refresh_rate><g_refresh_rate>120</g_refresh_rate><g_refresh_rate>144</g_refresh_rate></global>"
                    + "<resolutions><resolution><width>2000</width><height>1200</height><refresh_rate>60</refresh_rate></resolution>"
                    + "<resolution><width>1920</width><height>1080</height><refresh_rate>60</refresh_rate></resolution></resolutions>"
                    + "<options><CustomEdid>false</CustomEdid><PreventSpoof>false</PreventSpoof><EdidCeaOverride>false</EdidCeaOverride>"
                    + "<HardwareCursor>true</HardwareCursor><SDR10bit>false</SDR10bit><HDRPlus>false</HDRPlus><logging>false</logging><debuglogging>false</debuglogging></options></vdd_settings>");
        }
        return PrimaryConfigPath;
    }

    private bool ApplyCountLive(int count)
    {
        // MttVDD 管道命令 SETDISPLAYCOUNT / RELOAD_DRIVER 内部重启会触发 WUDFx02000.dll+0xAA49 空句柄崩溃 (0xC0000005)；
        // 统一改为写 XML 后执行 pnputil /restart-device（实测 0 崩溃、免重启即时生效）。
        RestartAdapterIfPresent();
        return true;
    }

    private static bool TrySendPipeCommand(string command)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(1500);
            var bytes = Encoding.Unicode.GetBytes(command);
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            Log.Info($"内置虚拟屏管道命令已发送: {command}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"内置虚拟屏命名管道不可用（回退设备重载）: {ex.Message}");
            return false;
        }
    }

    private void RestartAdapterIfPresent()
    {
        InvalidateCache();
        var dev = _probeDevice();
        if (dev != null && !string.IsNullOrWhiteSpace(dev.InstanceId) && ProcessUtil.IsElevated())
            ProcessUtil.Run("pnputil.exe", $"/restart-device \"{dev.InstanceId}\"", 15000);
        InvalidateCache();
    }

    private static string? FindConfigFile() => DefaultConfigCandidates.FirstOrDefault(File.Exists);

    private static IddDeviceProbe? ProbePnpDevice()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            // 仅枚举 Display 类（2~3 个显示适配器），避免 DIGCF_ALLCLASSES 扫描全机数百个 PnP 设备造成内核态抖动
            var guid = NativeMethods.DisplayClassGuid;
            var set = NativeMethods.SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, NativeMethods.DIGCF_PRESENT);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;
            try
            {
                var info = new NativeMethods.SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<NativeMethods.SP_DEVINFO_DATA>() };
                var buffer = Marshal.AllocHGlobal(4096);
                try
                {
                    for (uint i = 0; NativeMethods.SetupDiEnumDeviceInfo(set, i, ref info); i++)
                    {
                        if (!NativeMethods.SetupDiGetDeviceRegistryPropertyW(set, ref info, NativeMethods.SPDRP_HARDWAREID, out _, buffer, 4096, out var size) || size < 4)
                            continue;
                        var ids = (Marshal.PtrToStringUni(buffer, (int)size / 2) ?? string.Empty)
                            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
                        foreach (var driver in KnownDrivers)
                        {
                            var matched = ids.FirstOrDefault(id => id.StartsWith(driver.HardwareIdPrefix, StringComparison.OrdinalIgnoreCase));
                            if (matched == null) continue;
                            var instanceId = NativeMethods.SetupDiGetDeviceInstanceIdW(set, ref info, buffer, 2048, out _)
                                ? Marshal.PtrToStringUni(buffer) ?? string.Empty
                                : string.Empty;
                            if (NativeMethods.CM_Get_DevNode_Status(out var status, out var problem, info.DevInst, 0) != 0)
                                return new(driver.DriverTitle, matched, instanceId, VirtualDisplayBackendHealth.Problem, "无法读取设备节点状态");
                            var health = (status & NativeMethods.DN_HAS_PROBLEM) != 0
                                ? (problem == NativeMethods.CM_PROB_DISABLED ? VirtualDisplayBackendHealth.Disabled : VirtualDisplayBackendHealth.Problem)
                                : (status & NativeMethods.DN_STARTED) != 0 ? VirtualDisplayBackendHealth.Ready : VirtualDisplayBackendHealth.Problem;
                            return new(driver.DriverTitle, matched, instanceId, health, problem == 0 ? "正常" : $"代码 {problem}");
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { NativeMethods.SetupDiDestroyDeviceInfoList(set); }
        }
        catch (Exception ex)
        {
            Log.Debug("探测 IddCx 虚拟屏设备失败: " + ex.Message);
        }
        return null;
    }
}
