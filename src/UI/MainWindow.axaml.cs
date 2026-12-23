using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Common;
using MoonlightHub.Core;
using MoonlightHub.UI.Views;

namespace MoonlightHub.UI;

public partial class MainWindow : Window
{
    private readonly Hub _hub;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, UserControl> _pages = new();
    private WindowNotificationManager? _notifications;
    private bool _reallyClosing;
    private bool _refreshQueued;
    private string _lastToastKey = string.Empty;
    private DateTime _lastToastUtc = DateTime.MinValue;

    public Hub Hub => _hub;

    /// <summary>The Windows build draws its own title bar; Linux keeps the window manager's decorations.</summary>
    private static bool CustomChrome => OperatingSystem.IsWindows();

    public MainWindow() : this(App.Instance.Hub) { }

    public MainWindow(Hub hub)
    {
        _hub = hub;
        InitializeComponent();
        VersionText.Text = "v" + (typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "2.1.0") + (OperatingSystem.IsWindows() ? string.Empty : " · Linux");

        if (CustomChrome)
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaTitleBarHeightHint = 52;
        }
        else
        {
            CaptionButtons.IsVisible = false;
        }

        if (!OperatingSystem.IsWindows())
        {
            DisplayRow.IsVisible = ProfilePill.IsVisible = false;
            SubtitleText.Text = "跨机互联";
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _timer.Tick += (_, _) => RefreshAll();
        _hub.Changed += QueueRefresh;
        _hub.Engine.Progress += s => Dispatcher.UIThread.Post(() => { ProgressText.Text = s; ProgressStrip.IsVisible = true; });
        _hub.Engine.Applied += () => Dispatcher.UIThread.Post(() => { ProgressStrip.IsVisible = false; RefreshAll(); });
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) MaxIcon.Symbol = WindowState == WindowState.Maximized ? Symbol.SquareMultiple : Symbol.Maximize;
        };
        Opened += (_, _) =>
        {
            _notifications ??= new WindowNotificationManager(this) { Position = NotificationPosition.BottomRight, MaxItems = 2 };
            if (PageHost.Content == null) ShowPage("overview");
            _timer.Start();
        };
    }

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            RefreshAll();
        }, DispatcherPriority.Background);
    }

    public void RefreshAll()
    {
        if (!IsVisible) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var vd = _hub.VirtualDisplays.CurrentSummary();
                DisplayDot.Fill = Ui.Res(vd.IsUsable ? "SuccessBrush" : "AccentBrush");
                DisplayText.Text = _hub.VirtualDisplays.ActiveBackendName;
                ToolTip.SetTip(DisplayText, vd.Summary);
                ProfileName.Text = _hub.ActiveProfile?.Name ?? "—";

                if (_hub.Engine.IsBusy)
                {
                    ProgressStrip.IsVisible = true;
                    if (!string.IsNullOrEmpty(_hub.Engine.CurrentStep)) ProgressText.Text = _hub.Engine.CurrentStep;
                }
                else
                {
                    ProgressStrip.IsVisible = false;
                }
            }

            var role = _hub.Input.EffectiveRunningRole;
            var peers = _hub.Input.EffectivePeers;
            InputDot.Fill = Ui.Res(role == DeskflowRole.Off ? "MutedBrush" : peers.Count > 0 ? "SuccessBrush" : "AccentBrush");
            InputText.Text = _hub.Input.Summary;
            ToolTip.SetTip(InputText, _hub.Input.Summary);

            TrustText.Text = "指纹 " + _hub.Trust.KeyFingerprint;

            if (PageHost.Content is IRefreshable page) page.Refresh();
        }
        catch (Exception ex)
        {
            Log.Warn("刷新界面失败: " + ex.Message);
        }
    }

    private void Nav_Checked(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true } rb) return;
        var key = rb == NavOverview ? "overview"
            : rb == NavScreens ? "screens"
            : rb == NavInput ? "input"
            : rb == NavDevices ? "devices"
            : "system";
        ShowPage(key);
    }

    public void ShowPage(string key)
    {
        if (!_pages.TryGetValue(key, out var page))
        {
            page = key switch
            {
                "overview" => new OverviewView(this),
                "screens" => new ScreensView(this),
                "input" => new InputView(this),
                "devices" => new DevicesView(this),
                _ => new SystemView(this)
            };
            _pages[key] = page;
        }
        PageTitle.Text = key switch
        {
            "overview" => "概览",
            "screens" => "屏幕与投屏",
            "input" => "键鼠与文件",
            "devices" => "设备与牵手",
            _ => "系统"
        };
        PageHost.Content = page;
        (page as IRefreshable)?.Refresh();
    }

    /// <summary>支持兼容旧路由键名，自动跳转到对应页面及子分页。</summary>
    /// <param name="key">目标路由（overview / screens / displays / virtual / profiles / input / deskflow / devices / clients / system / tools / logs / settings）。</param>
    public void NavigateTo(string key)
    {
        switch (key)
        {
            case "overview":
                NavOverview.IsChecked = true;
                break;
            case "screens":
            case "displays":
                NavScreens.IsChecked = true;
                if (_pages.GetValueOrDefault("screens") is ScreensView svLayout) svLayout.SelectTab("layout");
                break;
            case "virtual":
                NavScreens.IsChecked = true;
                if (_pages.GetValueOrDefault("screens") is ScreensView svVirtual) svVirtual.SelectTab("virtual");
                break;
            case "profiles":
                NavScreens.IsChecked = true;
                if (_pages.GetValueOrDefault("screens") is ScreensView svProfiles) svProfiles.SelectTab("profiles");
                break;
            case "input":
            case "deskflow":
                NavInput.IsChecked = true;
                break;
            case "devices":
            case "clients":
                NavDevices.IsChecked = true;
                break;
            case "tools":
                NavSystem.IsChecked = true;
                if (_pages.GetValueOrDefault("system") is SystemView sysTools) sysTools.SelectTab("tools");
                break;
            case "logs":
                NavSystem.IsChecked = true;
                if (_pages.GetValueOrDefault("system") is SystemView sysLogs) sysLogs.SelectTab("logs");
                break;
            default:
                NavSystem.IsChecked = true;
                if (_pages.GetValueOrDefault("system") is SystemView sysSettings) sysSettings.SelectTab("settings");
                break;
        }
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        RefreshAll();
    }

    public async void RequestExit()
    {
        ShowFromTray();
        DialogResult result;
        if (OperatingSystem.IsWindows())
        {
            result = await Dialogs.YesNoCancel(this,
                "退出 Moonlight Hub 后，需要保活的虚拟副屏将会移除；原生键鼠共享也会停止。\n\n是否同时停止由它管理的 Sunshine 串流实例？\n\n是 = 退出并停止实例\n否 = 仅退出（Sunshine 继续运行）\n取消 = 不退出",
                "退出 Moonlight Hub", yes: "退出并停止实例", no: "仅退出");
        }
        else
        {
            result = await Dialogs.Confirm(this, "退出 Moonlight Hub？", "退出 Moonlight Hub") ? DialogResult.No : DialogResult.Cancel;
        }
        if (result == DialogResult.Cancel) return;
        _reallyClosing = true;
        _timer.Stop();
        App.Instance.ExitApplication(stopInstances: result == DialogResult.Yes, removeDisplays: result == DialogResult.Yes);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_reallyClosing && _hub.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!CustomChrome || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual v && v.FindAncestorOfType<Button>() != null) return;
        BeginMoveDrag(e);
    }

    private void TitleBar_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (CustomChrome) Maximize_Click(sender, e);
    }

    private void Minimize_Click(object? sender, RoutedEventArgs e) => Hide();
    private void Maximize_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object? sender, RoutedEventArgs e)
    {
        if (_hub.Settings.CloseToTray) Hide();
        else RequestExit();
    }

    /// <summary>非阻塞提示，6 秒内自动合并完全相同的重复弹窗，避免错误提示堆叠刷屏。</summary>
    public void Toast(string title, string message, bool error = false)
    {
        var key = $"{title}|{message}|{error}";
        var now = DateTime.UtcNow;
        if (key == _lastToastKey && (now - _lastToastUtc) < TimeSpan.FromSeconds(6)) return;
        _lastToastKey = key;
        _lastToastUtc = now;

        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && _notifications != null)
            {
                _notifications.Show(new Notification(title, message, error ? NotificationType.Warning : NotificationType.Success, TimeSpan.FromSeconds(4)));
            }
            else if (error)
            {
                Log.Warn($"{title}: {message}");
            }
            else
            {
                Log.Info($"{title}: {message}");
            }
        });
    }
}

public interface IRefreshable
{
    void Refresh();
}
