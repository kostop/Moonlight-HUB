using MoonlightHub.Core;

namespace MoonlightHub.Tests;

internal static class VirtualDisplayManagerTests
{
    private sealed class StubBackend(
        VirtualDisplayBackendKind kind,
        string name,
        VirtualDisplayBackendHealth health,
        bool canInstall = false) : IVirtualDisplayBackend
    {
        public VirtualDisplayBackendKind Kind => kind;
        public string DisplayName => name;
        public bool RequiresKeepAlive => kind == VirtualDisplayBackendKind.ParsecLegacy;
        public VirtualDisplayBackendSnapshot Probe() =>
            new(kind, name, health, $"{name}:{health}", CanInstall: canInstall, CanRepair: health == VirtualDisplayBackendHealth.Disabled);
        public bool EnsureOpen() => health is VirtualDisplayBackendHealth.Ready or VirtualDisplayBackendHealth.Available;
        public int AddDisplay() => 0;
        public bool RemoveDisplay(int index) => true;
        public void RemoveAll() { }
        public (bool Ok, string Message) RepairOrEnable(bool manual) => (true, "ok");
        public (bool Ok, string Message) Install() => (true, "installed");
    }

    /// <summary>注册驱动无关虚拟屏管理、无 Parsec 优雅降级与通用虚拟屏识别测试。</summary>
    /// <param name="tests">全局测试列表。</param>
    internal static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("自动模式优先选择免保活的开源 IddCx 虚拟屏驱动而非 Parsec", AutoPrefersOpenIddOverParsec));
        tests.Add(("删除或禁用 Parsec 且无其他虚拟屏驱动时优雅降级为物理屏直出且不抛异常", GracefullyFallsBackWhenParsecDisabledOrMissing));
        tests.Add(("手动选择仅物理直出模式时不激活任何虚拟屏后端", PhysicalOnlyIgnoresAllVirtualBackends));
        tests.Add(("DisplayInfo.IsVirtual 同时识别开源 IddCx 与兼容 Parsec 虚拟屏", DetectsGenericVirtualMonitors));
        tests.Add(("IddCx vdd_settings.xml 数量增减正确并限制在合法范围", AdjustsIddXmlMonitorCount));
        tests.Add(("IddCx vdd_settings.xml 自动写入平板 2000x1200 分辨率与高刷且不重复", UpsertsIddXmlResolution));
    }

    private static void AutoPrefersOpenIddOverParsec()
    {
        var settings = new HubSettings { VirtualDisplayBackend = VirtualDisplayBackendKind.Auto };
        var mgr = new VirtualDisplayManager(settings,
        [
            new StubBackend(VirtualDisplayBackendKind.OpenIdd, "Virtual Display Driver (IddCx)", VirtualDisplayBackendHealth.Ready),
            new StubBackend(VirtualDisplayBackendKind.ParsecLegacy, "Parsec VDD（兼容后端）", VirtualDisplayBackendHealth.Ready)
        ]);
        var active = mgr.SelectActiveBackend();
        Program.Assert(active?.Kind == VirtualDisplayBackendKind.OpenIdd, "开源 IddCx 可用时应优先于 Parsec");
        Program.Assert(mgr.HasUsableVirtualDriver, "应判定存在可用虚拟屏驱动");
    }

    private static void GracefullyFallsBackWhenParsecDisabledOrMissing()
    {
        var settings = new HubSettings { VirtualDisplayBackend = VirtualDisplayBackendKind.Auto };
        var mgr = new VirtualDisplayManager(settings,
        [
            new StubBackend(VirtualDisplayBackendKind.OpenIdd, "开源 IddCx", VirtualDisplayBackendHealth.Missing),
            new StubBackend(VirtualDisplayBackendKind.ParsecLegacy, "Parsec VDD（兼容后端）", VirtualDisplayBackendHealth.Disabled, canInstall: false)
        ]);
        Program.Assert(mgr.SelectActiveBackend() == null, "无可用驱动时不应返回故障后端");
        Program.Assert(!mgr.HasUsableVirtualDriver, "应报告无可用虚拟屏驱动");
        Program.Assert(mgr.ActiveBackendName == "物理屏直出", $"应显示物理屏直出，实际：{mgr.ActiveBackendName}");
        var summary = mgr.CurrentSummary();
        Program.Assert(summary.Kind == VirtualDisplayBackendKind.PhysicalOnly && summary.Summary.Contains("物理主屏"),
            $"摘要应温和提示已保持物理主屏可用，实际：{summary.Summary}");
    }

    private static void PhysicalOnlyIgnoresAllVirtualBackends()
    {
        var settings = new HubSettings { VirtualDisplayBackend = VirtualDisplayBackendKind.PhysicalOnly };
        var mgr = new VirtualDisplayManager(settings,
        [
            new StubBackend(VirtualDisplayBackendKind.OpenIdd, "开源 IddCx", VirtualDisplayBackendHealth.Ready),
            new StubBackend(VirtualDisplayBackendKind.ParsecLegacy, "Parsec", VirtualDisplayBackendHealth.Ready)
        ]);
        Program.Assert(mgr.SelectActiveBackend() == null && !mgr.HasUsableVirtualDriver, "物理直出模式必须忽略所有虚拟屏后端");
    }

    private static void DetectsGenericVirtualMonitors()
    {
        var mtt = new DisplayInfo { DevicePath = @"\\?\DISPLAY#MTTVDD0#5&123#UID1#", FriendlyName = "Virtual Display" };
        var sudo = new DisplayInfo { DevicePath = @"\\?\DISPLAY#SUDVDA0#5&456#UID0#" };
        var parsec = new DisplayInfo { DevicePath = @"\\?\DISPLAY#PSCCDD0#1&234#UID256#" };
        var phys = new DisplayInfo { DevicePath = @"\\?\DISPLAY#DELA123#4&567#UID0#", FriendlyName = "Dell U2723QE" };

        Program.Assert(mtt.IsOpenIddVirtual && mtt.IsVirtual && !mtt.IsParsec, "MTTVDD 必须识别为开源 IddCx 虚拟屏");
        Program.Assert(sudo.IsOpenIddVirtual && sudo.IsVirtual && !sudo.IsParsec, "SudoVDA 必须识别为开源 IddCx 虚拟屏");
        Program.Assert(parsec.IsParsec && parsec.IsVirtual && !parsec.IsOpenIddVirtual, "Parsec 必须同时兼容 IsParsec 与 IsVirtual");
        Program.Assert(!phys.IsVirtual && !phys.IsParsec && !phys.IsOpenIddVirtual, "物理显示器不得被误判为虚拟屏");
    }

    private static void AdjustsIddXmlMonitorCount()
    {
        var dir = Path.Combine(Path.GetTempPath(), "moonlight-hub-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var xmlPath = Path.Combine(dir, "vdd_settings.xml");
        try
        {
            File.WriteAllText(xmlPath, "<vdd_settings><monitors><count>1</count></monitors></vdd_settings>");
            Program.Assert(IddVirtualDisplayBackend.AdjustMonitorCount(xmlPath, +1) == 2, "加一块屏应变为 2");
            Program.Assert(IddVirtualDisplayBackend.AdjustMonitorCount(xmlPath, -1) == 1, "减一块屏应变为 1");
            IddVirtualDisplayBackend.SetMonitorCount(xmlPath, 20);
            Program.Assert(File.ReadAllText(xmlPath).Contains("<count>8</count>"), "上限应裁剪到 8");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static void UpsertsIddXmlResolution()
    {
        var dir = Path.Combine(Path.GetTempPath(), "moonlight-hub-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var xmlPath = Path.Combine(dir, "vdd_settings.xml");
        try
        {
            File.WriteAllText(xmlPath, "<vdd_settings><global><g_refresh_rate>60</g_refresh_rate></global><resolutions><resolution><width>1920</width><height>1080</height><refresh_rate>60</refresh_rate></resolution></resolutions></vdd_settings>");
            Program.Assert(IddVirtualDisplayBackend.UpsertResolutionInXml(xmlPath, 2000, 1200, 120), "首次写入 2000x1200@120 应返回已修改");
            Program.Assert(!IddVirtualDisplayBackend.UpsertResolutionInXml(xmlPath, 2000, 1200, 120), "重复写入相同模式不应再次修改文件");
            var text = File.ReadAllText(xmlPath);
            Program.Assert(text.Contains("<width>2000</width>") && text.Contains("<height>1200</height>") && text.Contains("<g_refresh_rate>120</g_refresh_rate>"), "XML 必须包含 2000x1200 与 120Hz");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
