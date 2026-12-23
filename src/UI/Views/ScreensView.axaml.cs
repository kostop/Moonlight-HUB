using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MoonlightHub.Core;

namespace MoonlightHub.UI.Views;

/// <summary>屏幕与投屏统一页面：整合「桌面布局」「虚拟屏（驱动无关）」「投屏方案」三个分段视图。</summary>
public partial class ScreensView : UserControl, IRefreshable
{
    private readonly MainWindow _window;
    private readonly DisplaysView _displaysView;
    private bool _loading;
    private DateTime _lastProbeUtc = DateTime.MinValue;
    private List<DisplayInfo> _virtuals = [];
    private string _virtualSig = string.Empty;
    private string _modesSig = string.Empty;
    private string _profilesSig = string.Empty;

    public ScreensView() : this(App.Instance.MainWin) { }

    public ScreensView(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        _displaysView = new DisplaysView(window);
        LayoutHost.Content = _displaysView;

        if (!OperatingSystem.IsWindows())
        {
            TabVirtual.IsVisible = false;
            TabProfiles.IsVisible = false;
            TabBar.IsVisible = false;
        }
    }

    private Hub Hub => _window.Hub;

    /// <summary>供外部导航直接切到指定子分页（layout / virtual / profiles）。</summary>
    /// <param name="tab">目标子分页标识。</param>
    public void SelectTab(string tab)
    {
        if (!OperatingSystem.IsWindows()) return;
        switch (tab)
        {
            case "virtual": TabVirtual.IsChecked = true; break;
            case "profiles": TabProfiles.IsChecked = true; break;
            default: TabLayout.IsChecked = true; break;
        }
    }

    private void Tab_Changed(object? sender, RoutedEventArgs e)
    {
        if (LayoutHost == null || VirtualPanel == null || ProfilesPanel == null) return;
        LayoutHost.IsVisible = TabLayout.IsChecked == true;
        VirtualPanel.IsVisible = TabVirtual.IsChecked == true;
        ProfilesPanel.IsVisible = TabProfiles.IsChecked == true;
        Refresh();
    }

    public void Refresh()
    {
        if (LayoutHost.IsVisible)
        {
            _displaysView.Refresh();
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        if (VirtualPanel.IsVisible) RefreshVirtualTab();
        else if (ProfilesPanel.IsVisible) RefreshProfilesTab();
    }

    // ------------------------------------------------------------------ 虚拟屏子页

    private void RefreshVirtualTab()
    {
        _loading = true;
        try
        {
            var strategy = Hub.Settings.VirtualDisplayBackend.ToString();
            foreach (var item in BackendCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag?.ToString(), strategy, StringComparison.OrdinalIgnoreCase))
                {
                    BackendCombo.SelectedItem = item;
                    break;
                }
            }
            AutoFallbackBox.IsChecked = Hub.Settings.AutoFallbackToPhysical;
        }
        finally { _loading = false; }

        if ((DateTime.UtcNow - _lastProbeUtc) > TimeSpan.FromSeconds(2))
        {
            _lastProbeUtc = DateTime.UtcNow;
            var summary = Hub.VirtualDisplays.CurrentSummary();
            var all = Hub.VirtualDisplays.ProbeAll();
            var usable = Hub.VirtualDisplays.HasUsableVirtualDriver;

            BackendSummary.Text = $"{summary.DisplayName} · {summary.Summary}";
            AddVirtualBtn.IsEnabled = usable;
            RemoveAllBtn.IsEnabled = usable;

            FallbackBanner.IsVisible = !usable && Hub.Settings.VirtualDisplayBackend != VirtualDisplayBackendKind.PhysicalOnly;
            if (FallbackBanner.IsVisible)
            {
                BannerTitle.Text = summary.Health == VirtualDisplayBackendHealth.Disabled
                    ? "虚拟屏驱动已禁用（Hub 已保持物理屏可用）"
                    : "未检测到可用的虚拟屏驱动（Hub 已保持物理屏可用）";
                BannerBody.Text = summary.Summary;
                BannerRepairBtn.IsVisible = summary.CanRepair;
                BannerInstallBtn.IsVisible = summary.CanInstall;
            }

            BackendsList.Children.Clear();
            foreach (var b in all)
            {
                var backendKind = b.Kind;
                var tone = b.IsUsable ? "ok" : b.Health == VirtualDisplayBackendHealth.Missing ? "muted" : "warn";
                var pillText = b.Health switch
                {
                    VirtualDisplayBackendHealth.Ready => "就绪",
                    VirtualDisplayBackendHealth.Available => "可用",
                    VirtualDisplayBackendHealth.Disabled => "已禁用",
                    VirtualDisplayBackendHealth.Missing => "未安装",
                    _ => "异常"
                };
                var row = new DockPanel();
                var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                if (b.CanInstall)
                {
                    var installBtn = Ui.B("一键安装", (_, _) => InstallSpecificBackend(backendKind), "PrimaryButton");
                    installBtn.Padding = new Thickness(10, 4);
                    right.Children.Add(installBtn);
                }
                right.Children.Add(Ui.Pill(pillText, tone));
                DockPanel.SetDock(right, Dock.Right);
                row.Children.Add(right);
                var left = new StackPanel();
                left.Children.Add(new TextBlock { Text = b.DisplayName, FontWeight = FontWeight.SemiBold });
                left.Children.Add(Ui.T(b.Summary, "Muted"));
                row.Children.Add(left);
                BackendsList.Children.Add(Ui.Card(row, sub: true));
            }

            try { _virtuals = DisplayManager.Enumerate().Where(d => d.IsVirtual).OrderBy(d => d.ParsecSlot).ToList(); }
            catch { _virtuals = []; }
        }

        RebuildVirtualList();
        RebuildModesList();
    }

    private void RebuildVirtualList()
    {
        var sig = string.Join("|", _virtuals.Select(d => d.ToString()));
        if (sig == _virtualSig) return;
        _virtualSig = sig;
        VirtualDisplaysList.Children.Clear();

        if (_virtuals.Count == 0)
        {
            var hint = Hub.VirtualDisplays.HasUsableVirtualDriver
                ? "当前没有已创建的虚拟屏，可在「投屏方案」选择扩展方案或点击上方「添加虚拟屏」。"
                : "当前运行在物理屏直出模式；不需要虚拟屏也可正常投屏和键鼠互通。";
            VirtualDisplaysList.Children.Add(Ui.Card(Ui.T(hint, "Muted"), sub: true));
            return;
        }

        foreach (var d in _virtuals)
        {
            var dock = new DockPanel();
            if (d.IsParsec)
            {
                var slot = d.ParsecSlot;
                var removeBtn = Ui.B("移除", (_, _) =>
                {
                    Ui.RunAsync(_window, () => Task.Run(() =>
                    {
                        Hub.Vdd.Open();
                        Hub.Vdd.RemoveDisplay(slot);
                        InvalidateVirtual();
                    }));
                }, "DangerButton");
                DockPanel.SetDock(removeBtn, Dock.Right);
                dock.Children.Add(removeBtn);
            }

            var info = new StackPanel();
            var head = Ui.Row(
                new TextBlock { Text = d.Label, FontWeight = FontWeight.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                Ui.Pill(d.Active ? "已激活" : "待机", d.Active ? "ok" : "warn"));
            if (d.Primary) head.Children.Add(Ui.Pill("主屏", "accent"));
            info.Children.Add(head);
            info.Children.Add(Ui.T($"{d.GdiName} · {d.ModeText} · 位置 {d.PositionText}", "Muted"));
            if (d.IsParsec && d.IsReady) info.Children.Add(BuildDpiRow(d.ParsecSlot, d));
            dock.Children.Add(info);
            VirtualDisplaysList.Children.Add(Ui.Card(dock, sub: true));
        }
    }

    private Control BuildDpiRow(int slot, DisplayInfo display)
    {
        var dpi = DisplayDpiScale.Read(display);
        var box = new ComboBox { Width = 100 };
        foreach (var p in DisplayDpiScale.Percentages.Where(p => p >= dpi.Minimum && p <= dpi.Maximum)) box.Items.Add(p);
        box.SelectedItem = dpi.Current;
        var apply = Ui.B("应用缩放", (_, _) =>
        {
            var target = box.SelectedItem is int v ? v : dpi.Current;
            Ui.RunAsync(_window, async () =>
            {
                var (ok, msg) = await Hub.Engine.SetVirtualContentScaleAsync(slot, target).ConfigureAwait(false);
                if (!ok) throw new InvalidOperationException(msg);
                _window.Toast("缩放比例", msg);
                Dispatcher.UIThread.Post(InvalidateVirtual);
            });
        }, "GhostButton");
        return Ui.Row(Ui.T("DPI 缩放", "Muted"), box, Ui.T("%", "Muted"), apply);
    }

    private void RebuildModesList()
    {
        var modes = ParsecModes.Read();
        var sig = string.Join("|", modes.Select(m => $"{m.Index}:{m}"));
        if (sig == _modesSig) return;
        _modesSig = sig;
        ModesPanel.Children.Clear();
        if (modes.Count == 0)
        {
            ModesPanel.Children.Add(Ui.T("尚未登记自定义模式。", "Muted"));
            return;
        }
        foreach (var mode in modes)
        {
            var m = mode;
            var del = Ui.B("删除", (_, _) =>
            {
                Ui.RunAsync(_window, async () =>
                {
                    var (ok, msg) = ParsecModes.Remove(m.Index);
                    if (!ok) throw new InvalidOperationException(msg);
                    await Hub.Engine.RefreshModesAsync("删除了自定义模式").ConfigureAwait(false);
                    _window.Toast("自定义模式", $"已删除 {m}");
                    Dispatcher.UIThread.Post(InvalidateVirtual);
                });
            }, "GhostButton");
            del.Padding = new Thickness(10, 4);
            var row = new DockPanel();
            DockPanel.SetDock(del, Dock.Right);
            row.Children.Add(del);
            row.Children.Add(Ui.Row(Ui.Pill($"#{m.Index}", "muted"), new TextBlock { Text = m.ToString(), VerticalAlignment = VerticalAlignment.Center }));
            ModesPanel.Children.Add(Ui.Card(row, sub: true));
        }
    }

    private void InvalidateVirtual()
    {
        _lastProbeUtc = DateTime.MinValue;
        _virtualSig = string.Empty;
        _modesSig = string.Empty;
        Refresh();
    }

    private void BackendCombo_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || BackendCombo.SelectedItem is not ComboBoxItem item) return;
        if (Enum.TryParse<VirtualDisplayBackendKind>(item.Tag?.ToString(), out var kind))
        {
            Hub.Settings.VirtualDisplayBackend = kind;
            Hub.Settings.Save();
            InvalidateVirtual();
        }
    }

    private void AutoFallback_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Hub.Settings.AutoFallbackToPhysical = AutoFallbackBox.IsChecked == true;
        Hub.Settings.Save();
    }

    private void UsePhysical_Click(object? sender, RoutedEventArgs e)
    {
        Hub.Settings.VirtualDisplayBackend = VirtualDisplayBackendKind.PhysicalOnly;
        Hub.Settings.Save();
        Ui.RunAsync(_window, async () =>
        {
            var r = await Hub.Engine.ApplyPhysicalFallbackAsync("已手动选择物理屏直出").ConfigureAwait(false);
            _window.Toast("画面模式", r.Summary, !r.Success);
            Dispatcher.UIThread.Post(InvalidateVirtual);
        });
    }

    private void RepairDriver_Click(object? sender, RoutedEventArgs e)
    {
        var target = Hub.VirtualDisplays.GetBackend(VirtualDisplayBackendKind.OpenIdd)?.Probe().CanRepair == true
            ? Hub.VirtualDisplays.GetBackend(VirtualDisplayBackendKind.OpenIdd)
            : Hub.VirtualDisplays.GetBackend(VirtualDisplayBackendKind.ParsecLegacy);
        if (target == null) return;
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            var (ok, msg) = target.RepairOrEnable(manual: true);
            _window.Toast("虚拟屏驱动", msg, !ok);
            Dispatcher.UIThread.Post(InvalidateVirtual);
        }));
    }

    private void InstallDriver_Click(object? sender, RoutedEventArgs e)
    {
        var kind = Hub.VirtualDisplays.GetBackend(VirtualDisplayBackendKind.OpenIdd)?.Probe().CanInstall == true
            ? VirtualDisplayBackendKind.OpenIdd
            : VirtualDisplayBackendKind.ParsecLegacy;
        InstallSpecificBackend(kind);
    }

    private void InstallSpecificBackend(VirtualDisplayBackendKind kind)
    {
        var target = Hub.VirtualDisplays.GetBackend(kind);
        if (target == null) return;
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            var (ok, msg) = target.Install();
            _window.Toast("安装虚拟屏驱动", msg, !ok);
            Dispatcher.UIThread.Post(InvalidateVirtual);
        }));
    }

    private void AddVirtual_Click(object? sender, RoutedEventArgs e)
    {
        var backend = Hub.VirtualDisplays.SelectActiveBackend();
        if (backend == null)
        {
            _window.Toast("虚拟屏", "当前未启用虚拟屏驱动，已保持物理直出模式。", error: false);
            return;
        }
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            backend.EnsureOpen();
            var idx = backend.AddDisplay();
            _window.Toast("虚拟屏", $"已添加虚拟屏 #{idx + 1}");
            Dispatcher.UIThread.Post(InvalidateVirtual);
        }));
    }

    private void RemoveAll_Click(object? sender, RoutedEventArgs e)
    {
        var backend = Hub.VirtualDisplays.SelectActiveBackend();
        if (backend == null) return;
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            backend.RemoveAll();
            _window.Toast("虚拟屏", "已移除全部虚拟屏");
            Dispatcher.UIThread.Post(InvalidateVirtual);
        }));
    }

    private void AddMode_Click(object? sender, RoutedEventArgs e)
    {
        if (!int.TryParse(ModeW.Text, out var w) || !int.TryParse(ModeH.Text, out var h) || !int.TryParse(ModeHz.Text, out var hz) ||
            w < 640 || h < 480 || hz < 24 || hz > 480)
        {
            _window.Toast("自定义模式", "请输入有效的分辨率与刷新率（例如 2000×1200@120）。", error: true);
            return;
        }
        Ui.RunAsync(_window, async () =>
        {
            var (ok, msg) = ParsecModes.EnsureRegistered(w, h, hz);
            if (!ok) throw new InvalidOperationException(msg);
            var note = await Hub.Engine.RefreshModesAsync("添加了自定义模式").ConfigureAwait(false);
            _window.Toast("自定义模式", $"{msg}。{note}");
            Dispatcher.UIThread.Post(InvalidateVirtual);
        });
    }

    // ------------------------------------------------------------------ 投屏方案子页

    private void RefreshProfilesTab()
    {
        var activeId = Hub.ActiveProfile?.Id ?? string.Empty;
        var sig = activeId + "|" + string.Join("|", Hub.Settings.Profiles.Select(p => $"{p.Id}:{p.Name}:{p.ModeText}"));
        if (sig == _profilesSig) return;
        _profilesSig = sig;

        ProfileCards.Children.Clear();
        foreach (var profile in Hub.Settings.Profiles)
        {
            var p = profile;
            var isCurrent = p.Id == activeId;
            var dock = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(Ui.B(isCurrent ? "重新应用" : "应用", (_, _) => ApplyProfile(p), isCurrent ? "GhostButton" : "PrimaryButton"));
            actions.Children.Add(Ui.B("编辑", async (_, _) => await EditProfileAsync(p), "GhostButton"));
            if (Hub.Settings.Profiles.Count > 1)
            {
                actions.Children.Add(Ui.B("删除", async (_, _) =>
                {
                    if (!await Dialogs.Confirm(_window, $"删除方案「{p.Name}」？", "删除方案", danger: true)) return;
                    Hub.Settings.Profiles.Remove(p);
                    Hub.Settings.Save();
                    _profilesSig = string.Empty;
                    RefreshProfilesTab();
                }, "DangerButton"));
            }
            DockPanel.SetDock(actions, Dock.Right);
            dock.Children.Add(actions);

            var info = new StackPanel();
            var head = Ui.Row(
                Ui.Icon(p.Glyph, Ui.Res("AccentBrush"), 18),
                new TextBlock { Text = p.Name, FontWeight = FontWeight.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center });
            if (isCurrent) head.Children.Add(Ui.Pill("当前生效", "accent"));
            head.Children.Add(Ui.Pill(p.ModeText, "muted"));
            info.Children.Add(head);
            if (!string.IsNullOrWhiteSpace(p.Description))
                info.Children.Add(Ui.T(p.Description, "Muted"));
            dock.Children.Add(info);
            ProfileCards.Children.Add(Ui.Card(dock));
        }
    }

    private void ApplyProfile(Profile profile)
    {
        Ui.RunAsync(_window, async () =>
        {
            Hub.Settings.ActiveProfileId = profile.Id;
            Hub.Settings.Save();
            if (profile.VirtualCount > 0 && !Hub.VirtualDisplays.HasUsableVirtualDriver && Hub.Settings.AutoFallbackToPhysical)
            {
                var fb = await Hub.Engine.ApplyPhysicalFallbackAsync("当前无可用虚拟屏驱动").ConfigureAwait(false);
                _window.Toast("已切换方案", fb.Summary, !fb.Success);
            }
            else
            {
                var r = await Hub.Engine.ApplyAsync(profile).ConfigureAwait(false);
                _window.Toast("方案应用", r.Summary, !r.Success);
            }
            Dispatcher.UIThread.Post(() => { _profilesSig = string.Empty; RefreshProfilesTab(); });
        });
    }

    private async Task EditProfileAsync(Profile profile)
    {
        var dlg = new ProfileEditorWindow(profile.Clone(), Hub.Settings);
        await dlg.ShowDialog(_window);
        if (!dlg.Accepted) return;
        var idx = Hub.Settings.Profiles.IndexOf(profile);
        if (idx >= 0) Hub.Settings.Profiles[idx] = dlg.Result;
        else Hub.Settings.Profiles.Add(dlg.Result);
        Hub.Settings.Save();
        _profilesSig = string.Empty;
        RefreshProfilesTab();
    }

    private async void NewProfile_Click(object? sender, RoutedEventArgs e)
    {
        var fresh = new Profile
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = "新方案",
            Mode = ProfileMode.Extend,
            VirtualDisplays = { new VirtualDisplaySpec { Slot = 0, InstanceId = 1 } }
        };
        await EditProfileAsync(fresh);
    }

    private async void ResetProfiles_Click(object? sender, RoutedEventArgs e)
    {
        if (!await Dialogs.Confirm(_window, "恢复为默认的 6 个显示方案？", "恢复默认")) return;
        Hub.Settings.Profiles = HubSettings.CreateDefault().Profiles;
        Hub.Settings.Save();
        _profilesSig = string.Empty;
        RefreshProfilesTab();
    }
}
