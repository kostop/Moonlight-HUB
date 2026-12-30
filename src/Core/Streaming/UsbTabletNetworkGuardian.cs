using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MoonlightHub.Core;

/// <summary>
/// 平板 USB RNDIS/NCM 自动无感有线串流守护：
/// 1) 后台每 3 秒及网卡地址变化时检测 USB ADB 平板（排除 Wi-Fi ADB 如 ip:5555）；
/// 2) 若平板尚未启用 USB 共享网络，自动执行 svc usb setFunctions rndis 并等待网卡获取非 APIPA IPv4；
/// 3) 先行清理默认路由、设置 metric=5000、关闭节能、更新实际运行 sunshine.exe / MoonlightHub.exe 的 Profile Any 防火墙规则；
/// 4) 仅在验证 Sunshine 端口已在 USB IP 上可达后，才发送单次静默 ACTION_SWITCH_HOST 广播，让安卓端完成无感热切换；
/// 5) 拔线后清空状态与缓存，安卓端自动平滑回落至 Wi-Fi。
/// </summary>
public sealed class UsbTabletNetworkGuardian : IDisposable
{
    public const string DefaultTabletPackage = "com.limelight.prerotation";
    public const string SwitchHostAction = "com.limelight.ACTION_SWITCH_HOST";
    private const string FallbackSdkAdbPath = @"D:\SystemStorage\Cache\Dev\AndroidSdk\platform-tools\adb.exe";
    private const int PollIntervalMs = 3000;
    private const int RndisEnableWaitMs = 8000;
    private const int RndisRetryCooldownSec = 15;
    private const int BroadcastRetryCooldownSec = 10;
    private const int SunshineReachabilityTimeoutMs = 500;
    private static readonly TimeSpan StandbySuppressDuration = TimeSpan.FromSeconds(15);

    private readonly HubSettings _settings;
    private readonly SunshineInstanceManager _instances;
    private readonly NetworkLowLatencyGuard _networkGuard;
    private readonly Func<IPAddress?> _getCursorLastAckIp;
    private readonly Action<TimeSpan> _suppressStandbyPrompt;
    private readonly AutoResetEvent _wake = new(false);

    private Thread? _thread;
    private volatile bool _disposed;
    private volatile bool _started;
    private string? _lastSwitchedUsbIp;
    private DateTime _lastRndisAttemptUtc = DateTime.MinValue;
    private DateTime _lastBroadcastUtc = DateTime.MinValue;
    private bool _usbWasActive;

    /// <param name="settings">Hub 通用设置。</param>
    /// <param name="instances">Sunshine 实例管理器（用于探测实际运行进程路径与端口）。</param>
    /// <param name="networkGuard">低延迟网络守护（用于同步清路由、设 metric、关节能与配防火墙）。</param>
    /// <param name="getCursorLastAckIp">返回平板硬件光标通道最近一次收到 MHCA 回执的 IP。</param>
    /// <param name="suppressStandbyPrompt">在 USB↔Wi-Fi 热切换期间临时抑制「保留副屏」弹窗。</param>
    public UsbTabletNetworkGuardian(
        HubSettings settings,
        SunshineInstanceManager instances,
        NetworkLowLatencyGuard networkGuard,
        Func<IPAddress?>? getCursorLastAckIp = null,
        Action<TimeSpan>? suppressStandbyPrompt = null)
    {
        _settings = settings;
        _instances = instances;
        _networkGuard = networkGuard;
        _getCursorLastAckIp = getCursorLastAckIp ?? (() => null);
        _suppressStandbyPrompt = suppressStandbyPrompt ?? (_ => { });
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _started || _disposed) return;
        _started = true;
        var (sunshineExe, hubExe) = ResolveActiveExecutablePaths();
        _networkGuard.PrewarmUsbFirewallRulesAsync(sunshineExe, hubExe);
        try { NetworkChange.NetworkAddressChanged += OnNetworkChanged; } catch { }
        _thread = new Thread(MonitorLoop)
        {
            IsBackground = true,
            Name = "UsbTabletGuardian"
        };
        _thread.Start();
    }

    /// <summary>设置项变更时立即唤醒守护线程。</summary>
    public void Wake()
    {
        if (!_disposed)
        {
            try { _wake.Set(); } catch { }
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => Wake();

    // ------------------------------------------------------------------ 纯内存辅助（供单元测试，零系统调用）

    /// <summary>解析 `adb devices` 输出，仅返回已授权且不含 ':'（排除 Wi-Fi ADB）的 USB 设备序列号。</summary>
    /// <param name="adbDevicesOutput">adb devices 命令标准输出文本。</param>
    public static IReadOnlyList<string> ParseUsbAdbSerials(string adbDevicesOutput)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(adbDevicesOutput)) return result;
        foreach (var rawLine in adbDevicesOutput.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (!string.Equals(parts[1], "device", StringComparison.Ordinal)) continue;
            var serial = parts[0];
            if (serial.Contains(':', StringComparison.Ordinal)) continue;
            result.Add(serial);
        }
        return result;
    }

    /// <summary>判定网卡名称或描述是否属于安卓平板 USB RNDIS / NCM 共享网卡。</summary>
    /// <param name="name">网卡名称。</param>
    /// <param name="description">网卡驱动描述。</param>
    public static bool IsUsbNetworkAdapter(string name, string description)
    {
        var n = name ?? string.Empty;
        var d = description ?? string.Empty;
        return d.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase)
            || d.Contains("UsbNcm", StringComparison.OrdinalIgnoreCase)
            || n.Contains("UsbNcm", StringComparison.OrdinalIgnoreCase)
            || (d.Contains("Samsung", StringComparison.OrdinalIgnoreCase) && d.Contains("USB", StringComparison.OrdinalIgnoreCase))
            || (d.Contains("Android", StringComparison.OrdinalIgnoreCase) && d.Contains("USB", StringComparison.OrdinalIgnoreCase))
            || (n.Contains("Android", StringComparison.OrdinalIgnoreCase) && n.Contains("USB", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>判断两个 IPv4 地址是否位于同一个 /24 网段。</summary>
    public static bool IsSameSubnet24(IPAddress? a, IPAddress? b)
    {
        if (a == null || b == null) return false;
        if (a.AddressFamily != AddressFamily.InterNetwork || b.AddressFamily != AddressFamily.InterNetwork) return false;
        var ba = a.GetAddressBytes();
        var bb = b.GetAddressBytes();
        return ba.Length == 4 && bb.Length == 4 && ba[0] == bb[0] && ba[1] == bb[1] && ba[2] == bb[2];
    }

    /// <summary>构造静默热切换广播的 adb 参数串（不含 adb.exe 本身）。</summary>
    /// <param name="serial">USB ADB 序列号。</param>
    /// <param name="packageName">目标安卓包名。</param>
    /// <param name="usbHostIp">主机侧 USB 网卡 IPv4。</param>
    /// <param name="wifiHostIp">主机侧 Wi-Fi/LAN 回退 IPv4（可为空）。</param>
    public static string BuildSwitchHostBroadcastArgs(string serial, string packageName, string usbHostIp, string? wifiHostIp)
    {
        var pkg = string.IsNullOrWhiteSpace(packageName) ? DefaultTabletPackage : packageName.Trim();
        var fallback = !string.IsNullOrWhiteSpace(wifiHostIp) ? $" --es fallback_wifi {wifiHostIp.Trim()}" : string.Empty;
        return $"-s {serial} shell am broadcast -p {pkg} -a {SwitchHostAction} --es host {usbHostIp.Trim()}{fallback} --es mode usb";
    }

    /// <summary>判定网卡是否适合作为主机侧 Wi-Fi/LAN 回退地址来源（排除 USB、WSL、VMware、WireGuard、Hyper-V）。</summary>
    public static bool IsPreferredHostWifiAdapter(string name, string description)
    {
        if (IsUsbNetworkAdapter(name, description)) return false;
        var combined = $"{name} {description}";
        if (combined.Contains("WSL", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("NodeBabyLink", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Loopback", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("TAP-", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("TUN", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    // ------------------------------------------------------------------ 后台监控循环

    private void MonitorLoop()
    {
        while (!_disposed)
        {
            try
            {
                if (_settings.AutoUsbTabletStream)
                    TickOnce();
                else if (_usbWasActive)
                    HandleUsbDisconnected("自动 USB 有线串流切换已关闭");
            }
            catch (Exception ex)
            {
                Log.Debug("USB 平板有线守护异常: " + ex.Message);
            }
            _wake.WaitOne(PollIntervalMs);
        }
    }

    private void TickOnce()
    {
        var adb = ResolveAdbPath();
        var (devCode, devOut) = ProcessUtil.Run(adb, "devices", 4000);
        if (devCode != 0)
        {
            if (_usbWasActive) HandleUsbDisconnected("未检测到可用的 ADB 服务");
            return;
        }

        var serials = ParseUsbAdbSerials(devOut);
        if (serials.Count == 0)
        {
            if (_usbWasActive) HandleUsbDisconnected("平板 USB 数据线已拔出，安卓端将无感回落 Wi-Fi");
            return;
        }

        var serial = serials[0];
        var usbNic = FindActiveUsbAdapter();
        if (usbNic == null)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastRndisAttemptUtc).TotalSeconds >= RndisRetryCooldownSec)
            {
                var (fnCode, fnOut) = ProcessUtil.Run(adb, $"-s {serial} shell svc usb getFunctions", 4000);
                var fnText = fnOut ?? string.Empty;
                if (fnCode != 0 || (!fnText.Contains("rndis", StringComparison.OrdinalIgnoreCase) && !fnText.Contains("ncm", StringComparison.OrdinalIgnoreCase)))
                {
                    _lastRndisAttemptUtc = now;
                    Log.Info($"检测到平板 USB ({serial})，正在静默启用 USB 网络共享 (rndis)…");
                    var (setCode, setOut) = ProcessUtil.Run(adb, $"-s {serial} shell svc usb setFunctions rndis", 5000);
                    if (setCode == 255)
                        Log.Info("已触发 USB rndis 切换（ADB 因切换 rndis,adb 重启返回 255，属正常现象），等待网卡就绪…");
                    else if (setCode != 0)
                        Log.Debug($"启用 USB rndis 失败 ({setCode}): {setOut?.Trim()}");
                }
            }

            var deadline = Environment.TickCount64 + RndisEnableWaitMs;
            while (!_disposed && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(250);
                usbNic = FindActiveUsbAdapter();
                if (usbNic != null) break;
            }
            if (usbNic == null) return;
        }

        var (usbIfIndex, hostUsbAddr) = usbNic.Value;
        var hostUsbIp = hostUsbAddr.ToString();
        _usbWasActive = true;

        // 1) 同步清理默认路由并配置 metric=5000 / 禁节能 / 防火墙（Profile Any）
        _networkGuard.ApplyRouteProtectionNow();
        var (sunshineExe, hubExe) = ResolveActiveExecutablePaths();
        _networkGuard.EnsureUsbAdapterLowLatencyAndFirewall(sunshineExe, hubExe, usbIfIndex);

        // 2) 仅在 Sunshine 端口确认已在 USB IP 上可达后，才发送热切换广播
        var port = _instances.All.FirstOrDefault()?.Spec.Port ?? 47989;
        if (!IsTcpReachable(hostUsbIp, port, SunshineReachabilityTimeoutMs))
        {
            Log.Debug($"USB 有线守护: Sunshine {hostUsbIp}:{port} 尚未可达，暂缓发送热切换广播");
            return;
        }

        // 3) 若已经对当前 USB IP 发送过且光标回执已在同一 /24 网段，则保持静默
        var cursorAckIp = _getCursorLastAckIp();
        var alreadyOnUsbSubnet = cursorAckIp != null && IsSameSubnet24(cursorAckIp, hostUsbAddr);
        var ipChanged = !string.Equals(_lastSwitchedUsbIp, hostUsbIp, StringComparison.Ordinal);
        if (!ipChanged && (cursorAckIp == null || alreadyOnUsbSubnet))
            return;
        if (!ipChanged && (DateTime.UtcNow - _lastBroadcastUtc).TotalSeconds < BroadcastRetryCooldownSec)
            return;

        // 广播前预先抑制「保留副屏」弹窗 15s，确保 USB 热切换期间绝对零弹窗
        try { _suppressStandbyPrompt(StandbySuppressDuration); } catch { }
        var hostWifiIp = FindPrimaryHostWifiIp();
        var args = BuildSwitchHostBroadcastArgs(serial, DefaultTabletPackage, hostUsbIp, hostWifiIp);
        var (bcCode, bcOut) = ProcessUtil.Run(adb, args, 5000);
        if (bcCode == 0)
        {
            _lastSwitchedUsbIp = hostUsbIp;
            _lastBroadcastUtc = DateTime.UtcNow;
            Log.Info($"已向平板 ({serial}) 发送 USB 无感热切换广播: host={hostUsbIp}, fallback_wifi={hostWifiIp ?? "none"}");
        }
        else
        {
            _lastBroadcastUtc = DateTime.UtcNow;
            Log.Debug($"USB 热切换广播返回 {bcCode}: {bcOut?.Trim()}");
        }
    }

    private void HandleUsbDisconnected(string reason)
    {
        // 拔线切回 Wi-Fi 同样抑制「保留副屏」弹窗 15s
        try { _suppressStandbyPrompt(StandbySuppressDuration); } catch { }
        _usbWasActive = false;
        _lastSwitchedUsbIp = null;
        _lastBroadcastUtc = DateTime.MinValue;
        _lastRndisAttemptUtc = DateTime.MinValue;
        _networkGuard.ClearUsbAdapterCache();
        Log.Info($"USB 有线串流守护: {reason}");
    }

    private string ResolveAdbPath()
    {
        if (!string.IsNullOrWhiteSpace(_settings.AdbPath) && File.Exists(_settings.AdbPath))
            return _settings.AdbPath;
        if (File.Exists(FallbackSdkAdbPath))
            return FallbackSdkAdbPath;
        return "adb";
    }

    private (string? SunshineExe, string? HubExe) ResolveActiveExecutablePaths()
    {
        string? sunshineExe = null;
        try
        {
            var activeRt = _instances.All.FirstOrDefault(r => r.Pid > 0);
            if (activeRt != null)
            {
                using var proc = Process.GetProcessById(activeRt.Pid);
                sunshineExe = proc.MainModule?.FileName;
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(sunshineExe))
        {
            if (File.Exists(Paths.EmbeddedSunshineExe)) sunshineExe = Paths.EmbeddedSunshineExe;
            else if (!string.IsNullOrWhiteSpace(_settings.SunshineExe)) sunshineExe = _settings.SunshineExe;
        }
        return (sunshineExe, Environment.ProcessPath);
    }

    private static (int IfIndex, IPAddress Address)? FindActiveUsbAdapter()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (!IsUsbNetworkAdapter(nic.Name ?? string.Empty, nic.Description ?? string.Empty)) continue;
            try
            {
                var props = nic.GetIPProperties();
                var ifIndex = props.GetIPv4Properties()?.Index ?? -1;
                if (ifIndex <= 0) continue;
                var addr = props.UnicastAddresses
                    .Select(u => u.Address)
                    .FirstOrDefault(IsUsableIpv4);
                if (addr != null) return (ifIndex, addr);
            }
            catch { }
        }
        return null;
    }

    private static string? FindPrimaryHostWifiIp()
    {
        IPAddress? fallbackLan = null;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (!IsPreferredHostWifiAdapter(nic.Name ?? string.Empty, nic.Description ?? string.Empty)) continue;
            try
            {
                var addr = nic.GetIPProperties().UnicastAddresses
                    .Select(u => u.Address)
                    .FirstOrDefault(IsUsableIpv4);
                if (addr == null) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                    return addr.ToString();
                fallbackLan ??= addr;
            }
            catch { }
        }
        return fallbackLan?.ToString();
    }

    private static bool IsUsableIpv4(IPAddress addr)
    {
        if (addr.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(addr)) return false;
        var b = addr.GetAddressBytes();
        // 排除 APIPA 169.254.0.0/16 与 0.0.0.0
        return b[0] != 0 && !(b[0] == 169 && b[1] == 254);
    }

    private static bool IsTcpReachable(string ip, int port, int timeoutMs)
    {
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            var ar = client.BeginConnect(ip, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
            client.EndConnect(ar);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { NetworkChange.NetworkAddressChanged -= OnNetworkChanged; } catch { }
        try { _wake.Set(); } catch { }
        try { _thread?.Join(1500); } catch { }
        try { _wake.Dispose(); } catch { }
    }
}
