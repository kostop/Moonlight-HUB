using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MoonlightHub.Core;

/// <summary>
/// Windows 跨机低延迟网络守护（零子进程、零杀毒干扰）：
/// 1) 持有持久化 WlanOpenHandle，将本机 Wi-Fi 网卡保持在低延迟流媒体模式（media_streaming_mode=1）并关闭后台扫描
///    （background_scan_enabled=0），消除 Intel AX200 等无线网卡周期性 30–500ms 跳变，让跨机键鼠（Deskflow/KVM）丝滑稳定；
/// 2) 监听网卡地址变化，自动移除安卓平板 USB RNDIS 共享网络通过 DHCP 注入的 0.0.0.0/0 默认路由，
///    防止跨电脑流量被劫持绕行平板 NAT（TTL=126 / 40ms 抖动 / SMB 445 中断）。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NetworkLowLatencyGuard : IDisposable
{
    private const int WlanIntfOpcodeBackgroundScanEnabled = 2;
    private const int WlanIntfOpcodeMediaStreamingMode = 3;

    private readonly object _gate = new();
    private IntPtr _wlanHandle;
    private Timer? _debounceTimer;
    private bool _started;
    private volatile bool _disposed;

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _started) return;
        _started = true;
        try { NetworkChange.NetworkAddressChanged += OnNetworkChanged; } catch { }
        ApplyOnce();
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        lock (_gate)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ => ApplyOnce(), null, 800, Timeout.Infinite);
        }
    }

    private void ApplyOnce()
    {
        if (_disposed) return;
        try { EnsureWlanLowLatency(); } catch { }
        try { StripUsbRndisDefaultRoutes(); } catch { }
    }

    private void EnsureWlanLowLatency()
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
                    var bgOff = 0;
                    var r1 = WlanSetInterface(_wlanHandle, ref guid, WlanIntfOpcodeBackgroundScanEnabled, 4, ref bgOff, IntPtr.Zero);
                    var mediaOn = 1;
                    var r2 = WlanSetInterface(_wlanHandle, ref guid, WlanIntfOpcodeMediaStreamingMode, 4, ref mediaOn, IntPtr.Zero);
                    if (r1 == 0 || r2 == 0)
                        Log.Info($"无线低延迟守护已启用: {info.strInterfaceDescription} (bgScanOff={r1}, mediaStreamOn={r2})");
                }
            }
            finally
            {
                WlanFreeMemory(listPtr);
            }
        }
    }

    private static void StripUsbRndisDefaultRoutes()
    {
        var rndisIfIndices = new HashSet<uint>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            var desc = nic.Description ?? string.Empty;
            var isUsbRndis = desc.Contains("Remote NDIS", StringComparison.OrdinalIgnoreCase)
                          || (desc.Contains("Samsung", StringComparison.OrdinalIgnoreCase) && desc.Contains("USB", StringComparison.OrdinalIgnoreCase))
                          || (desc.Contains("Android", StringComparison.OrdinalIgnoreCase) && desc.Contains("USB", StringComparison.OrdinalIgnoreCase));
            if (!isUsbRndis) continue;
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
        lock (_gate)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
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

    [DllImport("iphlpapi.dll")] private static extern int GetIpForwardTable(IntPtr pIpForwardTable, ref int pdwSize, [MarshalAs(UnmanagedType.Bool)] bool bOrder);
    [DllImport("iphlpapi.dll")] private static extern int DeleteIpForwardEntry(ref MIB_IPFORWARDROW pRoute);
}
