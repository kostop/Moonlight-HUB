using Avalonia.Controls;
using Avalonia.Interactivity;
using MoonlightHub.Core;

namespace MoonlightHub.UI.Views;

/// <summary>控制台总览：聚合画面后端、串流状态、原生/兼容键鼠互联与统一密钥信任概况。</summary>
public partial class OverviewView : UserControl, IRefreshable
{
    private readonly MainWindow _window;
    private List<DisplayInfo> _displays = [];
    private DateTime _lastEnumerate = DateTime.MinValue;

    public OverviewView() : this(App.Instance.MainWin) { }

    public OverviewView(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
    }

    private Hub Hub => _window.Hub;

    private void UpdateResponsiveLayout()
    {
        var compact = Bounds.Width < 900;
        StatusTiles.Columns = compact ? 2 : 4;
        OverviewRoot.Height = Math.Max(Bounds.Height, compact ? 860 : 760);
    }

    public void Refresh()
    {
        if ((DateTime.UtcNow - _lastEnumerate) > TimeSpan.FromSeconds(3))
        {
            _lastEnumerate = DateTime.UtcNow;
            try { _displays = OperatingSystem.IsWindows() ? DisplayManager.Enumerate() : LinuxDisplays.Enumerate(); }
            catch { _displays = []; }
        }

        if (Hub.Deskflow.SharedDisplays is { } shared)
        {
            LayoutCanvas.SetSharedDisplays(shared);
            var activeCount = shared.Monitors.Count(m => m.Active);
            var standbyCount = shared.Monitors.Count(m => !m.Active);
            LayoutSummary.Text = standbyCount > 0
                ? $"共享桌面：活动 {activeCount} 块 · 待机 {standbyCount} 块"
                : $"共享桌面：活动 {activeCount} 块";
        }
        else
        {
            LayoutCanvas.SetDisplays(_displays);
            var activeCount = _displays.Count(d => d.Active);
            LayoutSummary.Text = $"本机桌面：活动 {activeCount} 块";
        }

        // 1. 画面与虚拟屏
        if (OperatingSystem.IsWindows())
        {
            var vd = Hub.VirtualDisplays.CurrentSummary();
            var virtualCount = _displays.Count(d => d.IsVirtual && d.Active);
            TileDisplay.Text = Hub.VirtualDisplays.HasUsableVirtualDriver
                ? (virtualCount > 0 ? $"{virtualCount} 块虚拟屏" : Hub.ActiveProfile?.Name ?? "就绪")
                : "物理屏直出";
            TileDisplay.Foreground = Ui.Res("TextBrush");
            TileDisplaySub.Text = vd.DisplayName;
            ToolTip.SetTip(TileDisplaySub, vd.Summary);
        }
        else
        {
            TileDisplay.Text = "原生物理屏";
            TileDisplaySub.Text = "Linux 桌面";
        }

        // 2. 串流服务
        if (OperatingSystem.IsWindows())
        {
            var runtimes = Hub.Instances.All.ToList();
            var alive = runtimes.Count(r => r.State is InstanceState.Running or InstanceState.Streaming);
            var streaming = runtimes.Count(r => r.State == InstanceState.Streaming);
            TileInstances.Text = streaming > 0 ? $"{streaming} 串流中" : $"{alive} 通道在线";
            var addr = Hub.GetHostAddresses().FirstOrDefault();
            TileInstancesSub.Text = addr.Address != null ? $"主机 {addr.Address}" : "等待网络连接";
        }
        else
        {
            TileInstances.Text = "对端节点";
            TileInstancesSub.Text = "支持跨机键鼠与布局联动";
        }

        // 3. 键鼠互联
        var role = Hub.Input.EffectiveRunningRole;
        var peers = Hub.Input.EffectivePeers;
        TileInput.Text = role switch
        {
            DeskflowRole.Server => peers.Count > 0 ? "主控 · 已连" : "主控 · 待连",
            DeskflowRole.Client => peers.Count > 0 ? "受控 · 已连" : "受控 · 连接中",
            _ => "已暂停"
        };
        TileInput.Foreground = Ui.Res(peers.Count > 0 ? "SuccessBrush" : role == DeskflowRole.Off ? "MutedBrush" : "AccentBrush");
        TileInputSub.Text = Hub.Input.Summary;

        // 4. 统一信任
        TileTrust.Text = Hub.Trust.KeyFingerprint;
        var pcCount = Hub.Trust.Peers.Count;
        var clientCount = OperatingSystem.IsWindows()
            ? HandshakeService.ReadUnifiedStreamingClients(Hub.Instances.All.Select(r => (r.Spec.Id, r.StatePath))).Count
            : 0;
        TileTrustSub.Text = $"已牵手电脑 {pcCount} 台" + (OperatingSystem.IsWindows() ? $" · 投屏设备 {clientCount} 台" : string.Empty);

        var recent = Log.Recent.Where(e => e.Level >= LogLevel.Info).TakeLast(5).Reverse().ToList();
        Activity.ItemsSource = recent;
        ActivityEmpty.IsVisible = recent.Count == 0;
    }

    private void GoScreens_Click(object? sender, RoutedEventArgs e) => _window.NavigateTo("screens");
    private void GoDevices_Click(object? sender, RoutedEventArgs e) => _window.NavigateTo("devices");
    private void GoLogs_Click(object? sender, RoutedEventArgs e) => _window.NavigateTo("logs");
}
