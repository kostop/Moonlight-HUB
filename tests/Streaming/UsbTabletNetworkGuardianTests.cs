using System.Net;
using MoonlightHub.Core;

namespace MoonlightHub.Tests;

internal static class UsbTabletNetworkGuardianTests
{
    /// <summary>注册平板 USB 自动无感有线串流守护的纯内存单元测试（零系统/ADB 调用）。</summary>
    internal static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("USB ADB 解析仅返回已授权的 USB 序列号并排除 Wi-Fi ADB", ParsesOnlyAuthorizedUsbSerials));
        tests.Add(("USB 共享网卡识别覆盖 Remote NDIS / Samsung / Android / UsbNcm", DetectsUsbNetworkAdapters));
        tests.Add(("USB 网段 /24 判定准确处理同网段与 Wi-Fi 跨网段", ChecksSameSubnet24));
        tests.Add(("USB 无感热切换广播参数格式与可选 Wi-Fi 回退正确", BuildsSwitchHostBroadcastArgs));
        tests.Add(("NetworkLowLatencyGuard netsh metric 与防火墙参数格式正确", BuildsNetshCommands));
        tests.Add(("ClearUsbAdapterCache 仅清除网卡索引并保留全局防火墙规则缓存", ClearCacheRetainsFirewallCache));
    }

    private static void ParsesOnlyAuthorizedUsbSerials()
    {
        const string output = """
            List of devices attached
            R52T60HWS1K	device
            10.10.5.170:5555	device
            ABC12345	unauthorized
            DEF67890	offline
            USB99999	device product:gta4xl model:SM_P613

            """;
        var serials = UsbTabletNetworkGuardian.ParseUsbAdbSerials(output);
        Program.Assert(serials.Count == 2 && serials[0] == "R52T60HWS1K" && serials[1] == "USB99999",
            $"应仅返回已授权的 USB 序列号，实际: [{string.Join(", ", serials)}]");
    }

    private static void DetectsUsbNetworkAdapters()
    {
        Program.Assert(UsbTabletNetworkGuardian.IsUsbNetworkAdapter("以太网 3", "Remote NDIS based Internet Sharing Device"),
            "应识别 Remote NDIS");
        Program.Assert(UsbTabletNetworkGuardian.IsUsbNetworkAdapter("以太网 4", "SAMSUNG Mobile USB Remote NDIS Network Device"),
            "应识别 Samsung USB 网卡");
        Program.Assert(UsbTabletNetworkGuardian.IsUsbNetworkAdapter("以太网 5", "Android USB Ethernet/RNDIS"),
            "应识别 Android USB 网卡");
        Program.Assert(UsbTabletNetworkGuardian.IsUsbNetworkAdapter("以太网 6", "UsbNcm Host Device"),
            "应识别 UsbNcm");
        Program.Assert(!UsbTabletNetworkGuardian.IsUsbNetworkAdapter("WLAN", "Intel(R) Wi-Fi 6 AX200 160MHz"),
            "不应误判 Intel AX200 为 USB 网卡");
        Program.Assert(!UsbTabletNetworkGuardian.IsUsbNetworkAdapter("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter #2"),
            "不应误判 WSL 网卡为 USB 网卡");
        Program.Assert(UsbTabletNetworkGuardian.IsPreferredHostWifiAdapter("WLAN", "Intel(R) Wi-Fi 6 AX200 160MHz"),
            "应允许 Intel AX200 作为 Wi-Fi 回退网卡");
        Program.Assert(!UsbTabletNetworkGuardian.IsPreferredHostWifiAdapter("以太网 6", "UsbNcm Host Device"),
            "不应将 USB 网卡作为 Wi-Fi 回退网卡");
        Program.Assert(!UsbTabletNetworkGuardian.IsPreferredHostWifiAdapter("NodeBabyLink", "WireGuard Tunnel"),
            "不应将 WireGuard 作为 Wi-Fi 回退网卡");
    }

    private static void ChecksSameSubnet24()
    {
        Program.Assert(UsbTabletNetworkGuardian.IsSameSubnet24(IPAddress.Parse("192.168.42.129"), IPAddress.Parse("192.168.42.5")),
            "同一 /24 应返回 true");
        Program.Assert(!UsbTabletNetworkGuardian.IsSameSubnet24(IPAddress.Parse("10.10.5.170"), IPAddress.Parse("192.168.42.5")),
            "Wi-Fi 与 USB 网段应返回 false");
        Program.Assert(!UsbTabletNetworkGuardian.IsSameSubnet24(null, IPAddress.Parse("192.168.42.5")),
            "空 IP 应返回 false");
    }

    private static void BuildsSwitchHostBroadcastArgs()
    {
        var withFallback = UsbTabletNetworkGuardian.BuildSwitchHostBroadcastArgs(
            "R52T60HWS1K", UsbTabletNetworkGuardian.DefaultTabletPackage, "192.168.42.5", "10.10.7.33");
        Program.Assert(
            withFallback == "-s R52T60HWS1K shell am broadcast -p com.limelight.prerotation -a com.limelight.ACTION_SWITCH_HOST --es host 192.168.42.5 --es fallback_wifi 10.10.7.33 --es mode usb",
            $"带 fallback_wifi 的广播参数错误: {withFallback}");

        var withoutFallback = UsbTabletNetworkGuardian.BuildSwitchHostBroadcastArgs(
            "R52T60HWS1K", UsbTabletNetworkGuardian.DefaultTabletPackage, "192.168.42.5", null);
        Program.Assert(
            withoutFallback == "-s R52T60HWS1K shell am broadcast -p com.limelight.prerotation -a com.limelight.ACTION_SWITCH_HOST --es host 192.168.42.5 --es mode usb",
            $"无 fallback_wifi 的广播参数错误: {withoutFallback}");
    }

    private static void BuildsNetshCommands()
    {
        if (!OperatingSystem.IsWindows()) return;

        var metricArgs = NetworkLowLatencyGuard.BuildNetshMetricArgs(23);
        Program.Assert(metricArgs == "interface ipv4 set interface 23 metric=5000",
            $"netsh metric 参数错误: {metricArgs}");

        var delArgs = NetworkLowLatencyGuard.BuildNetshFirewallDeleteArgs(NetworkLowLatencyGuard.SunshineUsbFirewallRuleName);
        Program.Assert(delArgs == "advfirewall firewall delete rule name=\"MoonlightHub-Sunshine-USB\"",
            $"netsh 防火墙删除参数错误: {delArgs}");

        var addArgs = NetworkLowLatencyGuard.BuildNetshFirewallAddArgs(
            NetworkLowLatencyGuard.HubUsbFirewallRuleName,
            @"C:\MoonlightHub\MoonlightHub.exe");
        Program.Assert(
            addArgs == "advfirewall firewall add rule name=\"MoonlightHub-App-USB\" dir=in action=allow program=\"C:\\MoonlightHub\\MoonlightHub.exe\" enable=yes profile=any protocol=any",
            $"netsh 防火墙添加参数错误: {addArgs}");
    }

    private static void ClearCacheRetainsFirewallCache()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var guard = new NetworkLowLatencyGuard();
        const string sunshine = @"C:\MoonlightHub\sunshine\sunshine.exe";
        const string hub = @"C:\MoonlightHub\MoonlightHub.exe";
        guard.SetConfiguredCachesForTest(23, sunshine, hub);

        Program.Assert(!guard.NeedsFirewallRuleUpdate(sunshine, hub), "相同路径不应重复更新防火墙规则");
        guard.ClearUsbAdapterCache();

        var cache = guard.GetConfiguredCachesForTest();
        Program.Assert(cache.UsbIfIndex == -1, $"拔线后应重置网卡索引，实际 {cache.UsbIfIndex}");
        Program.Assert(cache.FirewallSunshineExe == sunshine && cache.FirewallHubExe == hub,
            "拔线后必须保留全局防火墙规则路径缓存");
        Program.Assert(!guard.NeedsFirewallRuleUpdate(sunshine, hub),
            "拔线重插且 exe 路径未变时不应触发冗余防火墙重建");
        Program.Assert(guard.NeedsFirewallRuleUpdate(@"C:\Other\sunshine.exe", hub),
            "Sunshine exe 路径变化时应触发防火墙规则更新");
    }
}
