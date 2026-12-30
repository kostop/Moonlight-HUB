using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using MoonlightHub.Core;

namespace MoonlightHub.UI;

public partial class ProfileEditorWindow : Window
{
    private readonly HubSettings _settings;
    public Profile Result { get; }

    /// <summary>True when the user saved the profile (replaces WPF's <c>ShowDialog() == true</c>).</summary>
    public bool Accepted { get; private set; }

    private static readonly (ProfileMode Mode, string Text)[] Modes =
    {
        (ProfileMode.Extend, "扩展：物理屏 + 若干虚拟副屏"),
        (ProfileMode.VirtualOnly, "仅副屏：只保留第一块虚拟屏（低延迟）"),
        (ProfileMode.Clone, "复制：主屏复制到第一块虚拟屏"),
        (ProfileMode.MainOnly, "仅主屏：不创建虚拟屏"),
    };

    private static readonly (int W, int H)[] Resolutions = { (2000, 1200), (1920, 1080), (2560, 1440), (2560, 1600), (1920, 1200), (1600, 900), (1280, 800), (3840, 2160) };
    private static readonly int[] Rates = { 60, 90, 120, 144, 165, 240 };

    public ProfileEditorWindow() : this(new Profile(), HubSettings.CreateDefault()) { }

    public ProfileEditorWindow(Profile profile, HubSettings settings)
    {
        Result = profile;
        _settings = settings;
        InitializeComponent();
        NameBox.Text = profile.Name;
        DescBox.Text = profile.Description;
        foreach (var m in Modes) ModeBox.Items.Add(m.Text);
        ModeBox.SelectedIndex = Array.FindIndex(Modes, m => m.Mode == profile.Mode);
        ComposeBox.Text = profile.ComposeRefreshRate.ToString();
        KeepMainBox.IsChecked = profile.KeepMainInstance;
        MatchFpsBox.IsChecked = profile.MatchClientFps;
        RememberPosBox.IsChecked = profile.RememberManualPosition;
        MatchResBox.IsChecked = profile.AutoMatchClientResolution;
        IdleOffBox.IsChecked = profile.IdleOff;
        BuildVds();
    }

    private void Mode_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (ModeBox.SelectedIndex < 0) return;
        var mode = Modes[ModeBox.SelectedIndex].Mode;
        ModeHint.Text = mode switch
        {
            ProfileMode.Extend => "虚拟屏按列表顺序依次放在主屏右侧（或按每块的放置设置）。每块虚拟屏可指定一个 Sunshine 实例，多台 Moonlight 可同时连接不同实例。",
            ProfileMode.VirtualOnly => "只使用列表中的第一块虚拟屏，物理显示器会被关闭；退出该方案或切换到其他方案会恢复。",
            ProfileMode.Clone => "只使用第一块虚拟屏，Windows 复制拓扑；分辨率以主屏为准。",
            _ => "移除全部虚拟屏。"
        };
        KeepMainBox.IsVisible = mode == ProfileMode.MainOnly;
    }

    private void BuildVds()
    {
        VdPanel.Children.Clear();
        for (var i = 0; i < Result.VirtualDisplays.Count; i++)
        {
            var vd = Result.VirtualDisplays[i];
            vd.Slot = i;
            var index = i;
            var registeredModes = ParsecModes.Read();
            var resolutionOptions = new List<(int Width, int Height)>();
            void AddResolution(int width, int height)
            {
                if (width > 0 && height > 0 && !resolutionOptions.Contains((width, height)))
                    resolutionOptions.Add((width, height));
            }
            AddResolution(vd.Width, vd.Height);
            foreach (var (w, h) in Resolutions) AddResolution(w, h);
            foreach (var mode in registeredModes) AddResolution(mode.Width, mode.Height);

            var res = new ComboBox { Width = 140, Margin = new Thickness(0, 0, 8, 0) };
            ToolTip.SetTip(res, "包含 Parsec 注册表里已登记的自定义分辨率；选择后保存方案即可使用");
            foreach (var (w, h) in resolutionOptions) res.Items.Add($"{w}×{h}");
            var custom = $"{vd.Width}×{vd.Height}";
            res.SelectedItem = custom;
            var rate = new ComboBox { Width = 90, Margin = new Thickness(0, 0, 8, 0) };
            ToolTip.SetTip(rate, "刷新率下限；开启“跟随客户端帧率”时客户端要求更高帧率会自动提高");
            void FillRates(int width, int height, int selectedHz)
            {
                var available = Rates
                    .Union(registeredModes.Where(m => m.Width == width && m.Height == height).Select(m => m.Hz))
                    .Append(selectedHz)
                    .Where(hz => hz > 0)
                    .Distinct()
                    .OrderBy(hz => hz)
                    .ToList();
                rate.Items.Clear();
                foreach (var hz in available) rate.Items.Add($"{hz} Hz");
                rate.SelectedItem = $"{selectedHz} Hz";
            }
            FillRates(vd.Width, vd.Height, vd.RefreshRate);
            res.SelectionChanged += (_, _) =>
            {
                var parts = (res.SelectedItem as string ?? string.Empty).Split('×');
                if (parts.Length != 2 || !int.TryParse(parts[0], out var w) || !int.TryParse(parts[1], out var h)) return;
                if (w == vd.Width && h == vd.Height) return;
                vd.Width = w;
                vd.Height = h;
                // 手动改分辨率时取消“跟随客户端分辨率”，避免保存应用后被 LastClientMode 覆盖。
                if (MatchResBox.IsChecked == true) MatchResBox.IsChecked = false;
                FillRates(w, h, vd.RefreshRate);
            };
            rate.SelectionChanged += (_, _) => { if (int.TryParse((rate.SelectedItem as string ?? "").Replace(" Hz", ""), out var r)) vd.RefreshRate = r; };
            var place = new ComboBox { Width = 110, Margin = new Thickness(0, 0, 8, 0) };
            foreach (var p in new[] { "主屏右侧", "主屏左侧", "主屏上方", "主屏下方" }) place.Items.Add(p);
            place.SelectedIndex = (int)vd.Placement switch { 0 => 0, 1 => 1, 2 => 2, 3 => 3, _ => 0 };
            place.SelectionChanged += (_, _) => vd.Placement = (Placement)Math.Max(0, place.SelectedIndex);
            var inst = new ComboBox { Width = 170, Margin = new Thickness(0, 0, 8, 0) };
            inst.Items.Add("不串流");
            foreach (var s in _settings.Instances.OrderBy(x => x.Id)) inst.Items.Add($"实例 {s.Id} ({s.Name}, :{s.Port})");
            inst.SelectedIndex = vd.InstanceId <= 0 ? 0 : Math.Max(0, _settings.Instances.OrderBy(x => x.Id).ToList().FindIndex(x => x.Id == vd.InstanceId) + 1);
            inst.SelectionChanged += (_, _) => vd.InstanceId = inst.SelectedIndex <= 0 ? 0 : _settings.Instances.OrderBy(x => x.Id).ElementAt(inst.SelectedIndex - 1).Id;
            var del = Ui.B("移除", (_, _) => { Result.VirtualDisplays.RemoveAt(index); BuildVds(); }, "DangerButton");
            del.Padding = new Thickness(8, 3, 8, 3);
            var row = Ui.Row(Ui.Pill($"#{i + 1}", "accent"), Ui.T("分辨率", "Muted"), res, Ui.T("刷新率", "Muted"), rate, Ui.T("位置", "Muted"), place, Ui.T("串流", "Muted"), inst, del);
            // labels/inputs are vertically centred in the row (Avalonia stretches TextBlocks to the top of the row otherwise)
            foreach (var child in row.Children) child.VerticalAlignment = VerticalAlignment.Center;
            row.Margin = new Thickness(0, 4, 0, 4);
            VdPanel.Children.Add(row);
            var scale = new NumericUpDown { Minimum = 0, Maximum = 500,
                Increment = 25, Value = vd.WindowsScalePercent, Width = 85, FormatString = "0", ShowButtonSpinner = false };
            scale.ValueChanged += (_, e) => vd.WindowsScalePercent = (int)(e.NewValue ?? 0);
            VdPanel.Children.Add(Ui.Row(Ui.T("DPI 缩放", "Muted"), scale, Ui.T("%", "Muted"),
                Ui.T("0 保持系统当前值；活动副屏可在显示布局中选择其支持的真实比例。", "Muted")));
        }
        if (Result.VirtualDisplays.Count == 0) VdPanel.Children.Add(Ui.T("没有虚拟屏（相当于仅主屏）", "Muted"));
    }

    private void AddVd_Click(object? sender, RoutedEventArgs e)
    {
        if (Result.VirtualDisplays.Count >= ParsecVdd.MaxDisplays) return;
        var nextInstance = _settings.Instances.OrderBy(x => x.Id).Select(x => x.Id).FirstOrDefault(id => Result.VirtualDisplays.All(v => v.InstanceId != id));
        Result.VirtualDisplays.Add(new VirtualDisplaySpec { Slot = Result.VirtualDisplays.Count, InstanceId = nextInstance });
        BuildVds();
    }

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        Result.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? "未命名方案" : NameBox.Text.Trim();
        Result.Description = (DescBox.Text ?? string.Empty).Trim();
        Result.Mode = Modes[Math.Max(0, ModeBox.SelectedIndex)].Mode;
        Result.ComposeRefreshRate = int.TryParse(ComposeBox.Text, out var c) ? Math.Clamp(c, 0, 500) : 0;
        Result.KeepMainInstance = KeepMainBox.IsChecked == true;
        Result.MatchClientFps = MatchFpsBox.IsChecked == true;
        Result.RememberManualPosition = RememberPosBox.IsChecked == true;
        Result.AutoMatchClientResolution = MatchResBox.IsChecked == true;
        Result.IdleOff = IdleOffBox.IsChecked == true;
        if (Result.Mode != ProfileMode.MainOnly && Result.VirtualDisplays.Count == 0)
        {
            await Dialogs.Info(this, "该模式至少需要一块虚拟屏。", "方案", warning: true);
            return;
        }
        var dup = Result.VirtualDisplays.Where(v => v.InstanceId > 0).GroupBy(v => v.InstanceId).FirstOrDefault(g => g.Count() > 1);
        if (dup != null)
        {
            await Dialogs.Info(this, $"实例 {dup.Key} 被分配给了多块虚拟屏，一个 Sunshine 实例只能抓取一块屏。", "方案", warning: true);
            return;
        }
        Accepted = true;
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        Accepted = false;
        Close();
    }
}
