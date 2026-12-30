using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace MoonlightHub.Core;

/// <summary>
/// Windows 跨机低延迟网络守护：
/// 1) 持有持久化 WlanOpenHandle，将本机 Wi-Fi 网卡保持在低延迟流媒体模式（media_streaming_mode=1）并关闭后台扫描
///    （background_scan_enabled=0），消除 Intel AX200 等无线网卡周期性 30–500ms 跳变，让跨机键鼠（Deskflow/KVM）丝滑稳定；
/// 2) 自动注册 Windows 系统级 NetQosPolicy（Windows 默认忽略用户态 IP_TOS）：原生键鼠 (24992/24993) 与平板硬件光标 (24995)
///    标记 DSCP 46 (WMM Voice AC_VO)，Sunshine 串流 (47998-48000) 标记 DSCP 34 (WMM Video AC_VI)，彻底压制普通 TCP/代理/同步流量的排队挤压；
/// 3) 监听网卡地址变化，自动移除安卓平板 USB RNDIS 共享网络通过 DHCP 注入的 0.0.0.0/0 默认路由，
///    防止跨电脑流量被劫持绕行平板 NAT（TTL=126 / 40ms 抖动 / SMB 445 中断）。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NetworkLowLatencyGuard : IDisposable
{
    private const int WlanIntfOpcodeBackgroundScanEnabled = 2;
    private const int WlanIntfOpcodeMediaStreamingMode = 3;
    private const string QosPolicyRegRoot = @"SOFTWARE\Policies\Microsoft\Windows\QoS";

    internal readonly record struct QosRuleSpec(string Name, string Protocol, bool IsSourcePort, int PortStart, int PortEnd, int Dscp);

    internal static readonly QosRuleSpec[] RequiredQosRules =
    [
        new("MoonlightHubKvmUdpServer", "UDP", true, KvmUdpMouseChannel.DefaultPort, KvmUdpMouseChannel.DefaultPort, 46),
        new("MoonlightHubKvmUdpClient", "UDP", false, KvmUdpMouseChannel.DefaultPort, KvmUdpMouseChannel.DefaultPort, 46),
        new("MoonlightHubKvmTcpServer", "TCP", true, NativeKvmEngine.DefaultPort, NativeKvmEngine.DefaultPort, 46),
        new("MoonlightHubKvmTcpClient", "TCP", false, NativeKvmEngine.DefaultPort, NativeKvmEngine.DefaultPort, 46),
        new("MoonlightHubTabletCursor", "UDP", false, TabletCursorStreamer.TabletCursorPort, TabletCursorStreamer.TabletCursorPort, 46),
        new("MoonlightHubSunshineStream", "UDP", true, 47998, 48000, 34),
    ];

    private readonly object _gate = new();
    private readonly object _usbConfigGate = new();
    private readonly object _firewallGate = new();
    private IntPtr _wlanHandle;
    private Timer? _debounceTimer;
    private Timer? _watchTimer;
    private bool _started;
    private volatile bool _disposed;
    private int _configuredUsbIfIndex = -1;
    private string? _configuredFirewallSunshineExe;
    private string? _configuredFirewallHubExe;

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _started) return;
        _started = true;
        try { NetworkChange.NetworkAddressChanged += OnNetworkChanged; } catch { }
        try { SystemEvents.PowerModeChanged += OnPowerModeChanged; } catch { }
        ApplyOnce(forceLog: true);
        // 漫游切 BSSID / 休眠唤醒时 IP 地址不变，NetworkAddressChanged 不会触发；每 60 秒静默复查后台扫描开关并保活流媒体模式。
        _watchTimer = new Timer(_ => EnsureWlanLowLatency(forceApply: false), null, 60_000, 60_000);
        _ = Task.Run(EnsureWindowsQosPolicies);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (_disposed || e.Mode != PowerModes.Resume) return;
        ScheduleApply(1500);
    }

    internal static string BuildQosApplyScript(IEnumerable<QosRuleSpec> rules)
    {
        var sb = new StringBuilder();
        foreach (var r in rules)
        {
            var portArgs = r.IsSourcePort
                ? $"-IPSrcPortStartMatchCondition {r.PortStart} -IPSrcPortEndMatchCondition {r.PortEnd}"
                : $"-IPDstPortStartMatchCondition {r.PortStart} -IPDstPortEndMatchCondition {r.PortEnd}";
            sb.Append($"Remove-NetQosPolicy -Name '{r.Name}' -Confirm:$false -ErrorAction SilentlyContinue; ");
            sb.Append($"New-NetQosPolicy -Name '{r.Name}' -IPProtocolMatchCondition {r.Protocol} {portArgs} -DSCPAction {r.Dscp} -NetworkProfile All | Out-Null; ");
        }
        return sb.ToString();
    }

    private void EnsureWindowsQosPolicies()
    {
        if (_disposed || !ProcessUtil.IsElevated()) return;
        try
        {
            var missing = new List<QosRuleSpec>();
            foreach (var rule in RequiredQosRules)
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"{QosPolicyRegRoot}\{rule.Name}");
                var dscp = key?.GetValue("DSCP");
                if (dscp == null || !int.TryParse(dscp.ToString(), out var curDscp) || curDscp != rule.Dscp)
                    missing.Add(rule);
            }
            if (missing.Count == 0) return;

            var script = BuildQosApplyScript(missing);
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var (code, output) = ProcessUtil.Run("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}", 20000);
            if (code == 0)
                Log.Info($"网络 QoS 优先级已写入 ({missing.Count} 条): 原生键鼠(24992/24993)与平板光标(24995)=DSCP 46 (WMM Voice), 串流视频(47998-48000)=DSCP 34 (WMM Video)");
            else
                Log.Warn($"网络 QoS 优先级写入失败 (exit={code}): {output.Trim()}");
        }
        catch (Exception ex)
        {
            Log.Debug("网络 QoS 优先级检查异常: " + ex.Message);
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => ScheduleApply(800);

    private void ScheduleApply(int delayMs)
    {
        if (_disposed) return;
        lock (_gate)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ => ApplyOnce(forceLog: false), null, delayMs, Timeout.Infinite);
        }
    }

    private void ApplyOnce(bool forceLog)
    {
        if (_disposed) return;
        try { EnsureWlanLowLatency(forceApply: forceLog); } catch { }
        try { StripUsbRndisDefaultRoutes(); } catch { }
    }

    private void EnsureWlanLowLatency(bool forceApply)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_wlanHandle == IntPtr.Zero)
            {
                if (WlanOpenHandle(2, IntPtr.Zero, out _, out var handle) != 0 || handle == IntPtr.Zero)
                    return;
                _wlanHandle = handle;
            }
            if (WlanEnumInterfaces(_wlanHandle, IntPtr.Zero, out var listPtr) != 0 || listPtr == IntPtr.Zero)
                return;
            try
            {
                var count = Marshal.ReadInt32(listPtr, 0);
                var infoSize = Marshal.SizeOf<WLAN_INTERFACE_INFO>();
                for (var i = 0; i < count; i++)
                {
                    var itemPtr = IntPtr.Add(listPtr, 8 + i * infoSize);
                    var info = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(itemPtr);
                    var guid = info.InterfaceGuid;
                    var bgDrifted = QueryWlanInt(_wlanHandle, ref guid, WlanIntfOpcodeBackgroundScanEnabled) != 0;
                    var mediaVal = QueryWlanInt(_wlanHandle, ref guid, WlanIntfOpcodeMediaStreamingMode);
                    var needBg = forceApply || bgDrifted;
                    var needMedia = forceApply || mediaVal != 1;
                    if (!needBg && !needMedia) continue;

                    var r1 = 0u;
                    var r2 = 0u;
                    if (needBg)
                    {
                        var bgOff = 0;
                        r1 = WlanSetInterface(_wlanHandle, ref guid, WlanIntfOpcodeBackgroundScanEnabled, 4, ref bgOff, IntPtr.Zero);
                    }
                    if (needMedia)
                    {
                        var mediaOn = 1;
                        r2 = WlanSetInterface(_wlanHandle, ref guid, WlanIntfOpcodeMediaStreamingMode, 4, ref mediaOn, IntPtr.Zero);
                    }
                    // 部分 DFS 信道下驱动返回成功但 WlanQueryInterface(media_streaming_mode) 恒报 0，仅首次启用或后台扫描真的漂移时记录日志
                    if ((forceApply || bgDrifted) && (r1 == 0 || r2 == 0))
                        Log.Info($"无线低延迟守护已{(forceApply ? "启用" : "恢复")}: {info.strInterfaceDescription} (bgScanOff={r1}, mediaStreamOn={r2})");
                }
            }
            finally
            {
                WlanFreeMemory(listPtr);
            }
        }
    }

    private static int? QueryWlanInt(IntPtr handle, ref Guid guid, int opcode)
    {
        if (WlanQueryInterface(handle, ref guid, opcode, IntPtr.Zero, out var size, out var dataPtr, out _) != 0
            || dataPtr == IntPtr.Zero)
            return null;
        try { return size >= 4 ? Marshal.ReadInt32(dataPtr) : null; }
        finally { WlanFreeMemory(dataPtr); }
    }

    /// <summary>立即执行一次 USB RNDIS/NCM 默认路由清理（供 USB 守护在热切换广播前同步调用）。</summary>
    public void ApplyRouteProtectionNow()
    {
        if (_disposed) return;
        try { StripUsbRndisDefaultRoutes(); } catch { }
    }

    internal const string SunshineUsbFirewallRuleName = "MoonlightHub-Sunshine-USB";
    internal const string HubUsbFirewallRuleName = "MoonlightHub-App-USB";

    /// <summary>生成快速设置 USB 网卡 IPv4 跃点数的 netsh 参数（纯内存，供单元测试）。</summary>
    internal static string BuildNetshMetricArgs(int ifIndex)
        => $"interface ipv4 set interface {ifIndex} metric=5000";

    /// <summary>生成删除指定名称防火墙规则的 netsh 参数（纯内存，供单元测试）。</summary>
    internal static string BuildNetshFirewallDeleteArgs(string ruleName)
        => $"advfirewall firewall delete rule name=\"{ruleName}\"";

    /// <summary>生成添加 Profile Any 入站放行规则的 netsh 参数（纯内存，供单元测试）。</summary>
    internal static string BuildNetshFirewallAddArgs(string ruleName, string exePath)
        => $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow program=\"{exePath}\" enable=yes profile=any protocol=any";

    internal void SetConfiguredCachesForTest(int usbIfIndex, string? sunshineExe, string? hubExe)
    {
        lock (_usbConfigGate)
        {
            _configuredUsbIfIndex = usbIfIndex;
            _configuredFirewallSunshineExe = string.IsNullOrWhiteSpace(sunshineExe) ? null : sunshineExe.Trim();
            _configuredFirewallHubExe = string.IsNullOrWhiteSpace(hubExe) ? null : hubExe.Trim();
        }
    }

    internal (int UsbIfIndex, string? FirewallSunshineExe, string? FirewallHubExe) GetConfiguredCachesForTest()
    {
        lock (_usbConfigGate)
            return (_configuredUsbIfIndex, _configuredFirewallSunshineExe, _configuredFirewallHubExe);
    }

    internal bool NeedsFirewallRuleUpdate(string? sunshineExePath, string? hubExePath)
    {
        var normSunshine = string.IsNullOrWhiteSpace(sunshineExePath) ? null : sunshineExePath.Trim();
        var normHub = string.IsNullOrWhiteSpace(hubExePath) ? null : hubExePath.Trim();
        lock (_usbConfigGate)
        {
            var needSunshine = !string.IsNullOrEmpty(normSunshine)
                && !string.Equals(_configuredFirewallSunshineExe, normSunshine, StringComparison.OrdinalIgnoreCase);
            var needHub = !string.IsNullOrEmpty(normHub)
                && !string.Equals(_configuredFirewallHubExe, normHub, StringComparison.OrdinalIgnoreCase);
            return needSunshine || needHub;
        }
    }

    /// <summary>仅清除单次插拔对应的 USB 网卡索引缓存；全局可执行文件防火墙规则缓存予以保留。</summary>
    public void ClearUsbAdapterCache()
    {
        lock (_usbConfigGate)
        {
            _configuredUsbIfIndex = -1;
        }
    }

    /// <summary>在后台使用轻量 netsh 预先创建/更新 USB 防火墙放行规则，避免插线时再同步等待。</summary>
    /// <param name="sunshineExePath">当前实际运行的 Sunshine 可执行文件路径。</param>
    /// <param name="hubExePath">当前实际运行的 MoonlightHub 可执行文件路径。</param>
    public void PrewarmUsbFirewallRulesAsync(string? sunshineExePath, string? hubExePath)
    {
        if (_disposed || !ProcessUtil.IsElevated()) return;
        if (!NeedsFirewallRuleUpdate(sunshineExePath, hubExePath)) return;
        _ = Task.Run(() => EnsureUsbFirewallRules(sunshineExePath, hubExePath));
    }

    private void EnsureUsbFirewallRules(string? sunshineExePath, string? hubExePath)
    {
        if (_disposed) return;
        var normSunshine = string.IsNullOrWhiteSpace(sunshineExePath) ? null : sunshineExePath.Trim();
        var normHub = string.IsNullOrWhiteSpace(hubExePath) ? null : hubExePath.Trim();
        lock (_firewallGate)
        {
            var sw = Stopwatch.StartNew();
            var updated = new List<string>();
            if (TryEnsureSingleFirewallRule(SunshineUsbFirewallRuleName, normSunshine, isSunshine: true))
                updated.Add(SunshineUsbFirewallRuleName);
            if (TryEnsureSingleFirewallRule(HubUsbFirewallRuleName, normHub, isSunshine: false))
                updated.Add(HubUsbFirewallRuleName);
            if (updated.Count > 0)
                Log.Info($"USB 防火墙放行规则已就绪: {string.Join(", ", updated)}（耗时 {sw.ElapsedMilliseconds}ms）");
        }
    }

    private bool TryEnsureSingleFirewallRule(string ruleName, string? exePath, bool isSunshine)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return false;
        lock (_usbConfigGate)
        {
            var cached = isSunshine ? _configuredFirewallSunshineExe : _configuredFirewallHubExe;
            if (string.Equals(cached, exePath, StringComparison.OrdinalIgnoreCase)) return false;
        }
        try
        {
            // 先按名称删除旧规则（不存在时 netsh 返回非 0 可安全忽略），再添加当前路径的 Profile Any 入站放行规则
            ProcessUtil.Run("netsh.exe", BuildNetshFirewallDeleteArgs(ruleName), 5000);
            var (addCode, addOut) = ProcessUtil.Run("netsh.exe", BuildNetshFirewallAddArgs(ruleName, exePath), 5000);
            if (addCode == 0)
            {
                lock (_usbConfigGate)
                {
                    if (isSunshine) _configuredFirewallSunshineExe = exePath;
                    else _configuredFirewallHubExe = exePath;
                }
                return true;
            }
            Log.Debug($"USB 防火墙规则 {ruleName} 添加返回 {addCode}: {addOut?.Trim()}");
        }
        catch (Exception ex)
        {
            Log.Debug($"USB 防火墙规则 {ruleName} 配置异常: {ex.Message}");
        }
        return false;
    }

    private void DisableUsbAdapterPowerManagementAsync(int usbIfIndex)
    {
        if (_disposed) return;
        try
        {
            var script = $"$ErrorActionPreference='SilentlyContinue'; " +
                $"$nic = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object {{ $_.ifIndex -eq {usbIfIndex} }} | Select-Object -First 1; " +
                $"if ($nic) {{ try {{ Set-NetAdapterPowerManagement -Name $nic.Name -AllowComputerToTurnOffDevice Disabled -ErrorAction SilentlyContinue }} catch {{}} }}";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var (code, output) = ProcessUtil.Run("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}", 15000);
            if (code != 0)
                Log.Debug($"USB 网卡 (if={usbIfIndex}) 后台禁用节能返回 {code}: {output?.Trim()}");
        }
        catch (Exception ex)
        {
            Log.Debug($"USB 网卡 (if={usbIfIndex}) 后台禁用节能异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 提权且低延迟地配置平板 USB 网卡：
    /// 1) 使用轻量 netsh 快速设置 InterfaceMetric = 5000（按网卡索引缓存，拔线后清除）；
    /// 2) 若全局防火墙规则尚未预热或路径变化，使用轻量 netsh 补充更新（缓存跨拔线保留）；
    /// 3) 禁用网卡节能（Set-NetAdapterPowerManagement）放到后台异步执行，绝不阻塞热切换广播。
    /// </summary>
    /// <param name="sunshineExePath">当前实际运行的 Sunshine 可执行文件路径。</param>
    /// <param name="hubExePath">当前实际运行的 MoonlightHub 可执行文件路径。</param>
    /// <param name="usbIfIndex">Windows USB RNDIS/NCM 网卡的 IPv4 InterfaceIndex。</param>
    public void EnsureUsbAdapterLowLatencyAndFirewall(string? sunshineExePath, string? hubExePath, int usbIfIndex)
    {
        if (_disposed || usbIfIndex <= 0 || !ProcessUtil.IsElevated()) return;
        var normSunshine = string.IsNullOrWhiteSpace(sunshineExePath) ? null : sunshineExePath.Trim();
        var normHub = string.IsNullOrWhiteSpace(hubExePath) ? null : hubExePath.Trim();

        bool needMetric;
        lock (_usbConfigGate)
            needMetric = _configuredUsbIfIndex != usbIfIndex;
        var needFirewall = NeedsFirewallRuleUpdate(normSunshine, normHub);
        if (!needMetric && !needFirewall) return;

        var sw = Stopwatch.StartNew();
        var metricOk = false;
        if (needMetric)
        {
            try
            {
                var (code, output) = ProcessUtil.Run("netsh.exe", BuildNetshMetricArgs(usbIfIndex), 5000);
                if (code == 0)
                {
                    lock (_usbConfigGate)
                        _configuredUsbIfIndex = usbIfIndex;
                    metricOk = true;
                    _ = Task.Run(() => DisableUsbAdapterPowerManagementAsync(usbIfIndex));
                }
                else
                {
                    Log.Debug($"USB 网卡 (if={usbIfIndex}) 设置 metric=5000 返回 {code}: {output?.Trim()}");
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"USB 网卡 (if={usbIfIndex}) 设置 metric=5000 异常: {ex.Message}");
            }
        }

        if (needFirewall)
            EnsureUsbFirewallRules(normSunshine, normHub);

        if (metricOk)
            Log.Info($"USB 有线串流网卡已就绪: if={usbIfIndex} metric=5000（耗时 {sw.ElapsedMilliseconds}ms，节能关闭后台执行）");
    }

    private static void StripUsbRndisDefaultRoutes()
    {
        var rndisIfIndices = new HashSet<uint>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            var name = nic.Name ?? string.Empty;
            var desc = nic.Description ?? string.Empty;
            if (!UsbTabletNetworkGuardian.IsUsbNetworkAdapter(name, desc)) continue;
            try
            {
                var idx = nic.GetIPProperties().GetIPv4Properties()?.Index;
                if (idx is > 0) rndisIfIndices.Add((uint)idx.Value);
            }
            catch { }
        }
        if (rndisIfIndices.Count == 0) return;

        var size = 0;
        _ = GetIpForwardTable(IntPtr.Zero, ref size, false);
        if (size <= 0) return;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpForwardTable(buf, ref size, false) != 0) return;
            var numEntries = Marshal.ReadInt32(buf, 0);
            var rowSize = Marshal.SizeOf<MIB_IPFORWARDROW>();
            for (var i = 0; i < numEntries; i++)
            {
                var row = Marshal.PtrToStructure<MIB_IPFORWARDROW>(IntPtr.Add(buf, 4 + i * rowSize));
                if (row.dwForwardDest == 0 && row.dwForwardMask == 0 && rndisIfIndices.Contains(row.dwForwardIfIndex))
                {
                    var rc = DeleteIpForwardEntry(ref row);
                    if (rc == 0)
                        Log.Info($"网络路由保护: 已自动移除 USB RNDIS 网卡 (if={row.dwForwardIfIndex}) 注入的 0.0.0.0/0 默认路由，避免跨机键鼠绕行平板");
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { NetworkChange.NetworkAddressChanged -= OnNetworkChanged; } catch { }
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        lock (_gate)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _watchTimer?.Dispose();
            _watchTimer = null;
            if (_wlanHandle != IntPtr.Zero)
            {
                try { WlanCloseHandle(_wlanHandle, IntPtr.Zero); } catch { }
                _wlanHandle = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_INTERFACE_INFO
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strInterfaceDescription;
        public int isState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_IPFORWARDROW
    {
        public uint dwForwardDest;
        public uint dwForwardMask;
        public uint dwForwardPolicy;
        public uint dwForwardNextHop;
        public uint dwForwardIfIndex;
        public uint dwForwardType;
        public uint dwForwardProto;
        public uint dwForwardAge;
        public uint dwForwardNextHopAS;
        public uint dwForwardMetric1;
        public uint dwForwardMetric2;
        public uint dwForwardMetric3;
        public uint dwForwardMetric4;
        public uint dwForwardMetric5;
    }

    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negVersion, out IntPtr clientHandle);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanEnumInterfaces(IntPtr clientHandle, IntPtr reserved, out IntPtr ppInterfaceList);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr pMemory);
    [DllImport("wlanapi.dll")] private static extern uint WlanSetInterface(IntPtr clientHandle, ref Guid interfaceGuid, int opCode, uint dataSize, ref int pData, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(IntPtr clientHandle, ref Guid interfaceGuid, int opCode, IntPtr reserved, out uint dataSize, out IntPtr dataPtr, out int valueType);

    [DllImport("iphlpapi.dll")] private static extern int GetIpForwardTable(IntPtr pIpForwardTable, ref int pdwSize, [MarshalAs(UnmanagedType.Bool)] bool bOrder);
    [DllImport("iphlpapi.dll")] private static extern int DeleteIpForwardEntry(ref MIB_IPFORWARDROW pRoute);
}
