using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MoonlightHub.Core;

namespace MoonlightHub.UI.Views;

/// <summary>设备与牵手中心：一套密钥管理两台电脑牵手与所有 Moonlight 投屏设备。</summary>
public partial class DevicesView : UserControl, IRefreshable
{
    private readonly MainWindow _window;
    private DateTime _lastAddressesUtc = DateTime.MinValue;
    private string _peersSig = string.Empty;
    private string _clientsSig = string.Empty;
    private string _channelsSig = string.Empty;

    public DevicesView() : this(App.Instance.MainWin) { }

    public DevicesView(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        StreamingSection.IsVisible = OperatingSystem.IsWindows();
    }

    private Hub Hub => _window.Hub;

    public void Refresh()
    {
        FingerprintText.Text = $"指纹 {Hub.Trust.KeyFingerprint}";
        IdentitySub.Text = $"节点 {Hub.Trust.DisplayName} · 一套主密钥统一驱动联动、原生键鼠加密、剪贴板/文件互通与内部串流凭据。";

        if ((DateTime.UtcNow - _lastAddressesUtc) > TimeSpan.FromSeconds(10))
        {
            _lastAddressesUtc = DateTime.UtcNow;
            RebuildAddressChips();
        }

        RebuildTrustedPeers();
        if (OperatingSystem.IsWindows())
        {
            RebuildUnifiedStreamingClients();
            RebuildChannels();
        }
    }

    private void RebuildAddressChips()
    {
        AddressChips.Children.Clear();
        var addrs = Hub.GetHostAddresses();
        if (addrs.Count == 0)
        {
            AddressChips.Children.Add(Ui.T("未检测到局域网 IPv4 地址", "Muted"));
            return;
        }
        foreach (var (ip, nic) in addrs.Take(4))
        {
            var captured = ip;
            var btn = Ui.B($"{ip} ({nic})", async (_, _) =>
            {
                try
                {
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(captured);
                    _window.Toast("已复制", captured);
                }
                catch { }
            }, "GhostButton");
            btn.Margin = new Thickness(0, 0, 8, 6);
            btn.Padding = new Thickness(10, 5);
            AddressChips.Children.Add(btn);
        }
    }

    private void RebuildTrustedPeers()
    {
        var peers = Hub.Trust.Peers;
        var livePeer = Hub.Deskflow.PeerHub;
        var sig = Hub.Trust.KeyFingerprint + "|" + livePeer?.Text + "|" +
            string.Join("|", peers.Select(p => $"{p.NodeId}:{p.Host}:{p.Name}:{p.KeyFingerprint}"));
        if (sig == _peersSig) return;
        _peersSig = sig;

        TrustedPeersPanel.Children.Clear();
        if (peers.Count == 0)
        {
            TrustedPeersPanel.Children.Add(Ui.Card(
                Ui.T("还没有通过 6 位牵手码配对的电脑。点击上方「生成 6 位牵手码」或「牵手另一台电脑」即可一次打通全部互通能力。", "Muted"),
                sub: true));
            return;
        }

        foreach (var peer in peers)
        {
            var p = peer;
            var matched = string.Equals(p.KeyFingerprint, Hub.Trust.KeyFingerprint, StringComparison.OrdinalIgnoreCase);
            var dock = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(Ui.B("测试连通", (_, _) => TestPeer(p), "GhostButton"));
            actions.Children.Add(Ui.B("解除信任", async (_, _) =>
            {
                if (!await Dialogs.Confirm(_window, $"解除对电脑「{p.Name}」（{p.Host}）的信任？", "解除信任", danger: true)) return;
                Hub.Trust.RemovePeer(p.NodeId);
                _peersSig = string.Empty;
                Refresh();
            }, "DangerButton"));
            DockPanel.SetDock(actions, Dock.Right);
            dock.Children.Add(actions);

            var info = new StackPanel();
            var head = Ui.Row(
                new TextBlock { Text = p.Name, FontWeight = FontWeight.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                Ui.Pill(p.Os, "muted"),
                Ui.Pill(matched ? $"密钥一致 · {p.KeyFingerprint}" : $"指纹 {p.KeyFingerprint}", matched ? "ok" : "warn"));
            info.Children.Add(head);
            info.Children.Add(Ui.T($"{p.Host} · 能力：键鼠 / 剪贴板 / 文件 / 布局 · 牵手于 {p.PairedUtc.ToLocalTime():yyyy-MM-dd HH:mm}", "Muted"));
            dock.Children.Add(info);
            TrustedPeersPanel.Children.Add(Ui.Card(dock, sub: true));
        }
    }

    private void TestPeer(TrustedPeer peer)
    {
        Ui.RunAsync(_window, async () =>
        {
            var status = await PeerLink.GetStatusAsync(peer.Host, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            _window.Toast("连通测试", status != null ? $"{peer.Name} 在线：{status.Text}" : $"{peer.Name} 无应答", status == null);
        });
    }

    private void RebuildUnifiedStreamingClients()
    {
        var list = HandshakeService.ReadUnifiedStreamingClients(Hub.Instances.All.Select(r => (r.Spec.Id, r.StatePath)));
        var sig = string.Join("|", list.Select(c => $"{c.Uuid}:{c.Name}:{string.Join(",", c.ChannelIds)}"));
        if (sig == _clientsSig) return;
        _clientsSig = sig;

        UnifiedClientsPanel.Children.Clear();
        if (list.Count == 0)
        {
            UnifiedClientsPanel.Children.Add(Ui.T("暂无已配对的 Moonlight 客户端。", "Muted"));
            return;
        }
        foreach (var client in list)
        {
            var channels = string.Join(" / ", client.ChannelIds.OrderBy(i => i).Select(i => $"通道 {i}"));
            var chip = Ui.Pill($"{client.Name}  ({channels})", "accent");
            chip.Margin = new Thickness(0, 0, 8, 6);
            UnifiedClientsPanel.Children.Add(chip);
        }
    }

    private void RebuildChannels()
    {
        var runtimes = Hub.Instances.All.ToList();
        var sig = string.Join("|", runtimes.Select(r => $"{r.Spec.Id}:{r.Spec.Name}:{r.Spec.Port}:{r.State}:{r.Pid}:{r.DesiredOutputId}"));
        if (sig == _channelsSig) return;
        _channelsSig = sig;

        ChannelsPanel.Children.Clear();
        foreach (var runtime in runtimes)
        {
            var rt = runtime;
            var spec = rt.Spec;
            var dock = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(Ui.B("输入 4 位 PIN 配对", (_, _) => OpenPinPairing(spec), "PrimaryButton"));
            if (rt.IsAlive)
            {
                actions.Children.Add(Ui.B("重启", (_, _) => Ui.RunAsync(_window, () => Hub.Instances.RestartAsync(spec)), "GhostButton"));
                actions.Children.Add(Ui.B("停止", (_, _) => Ui.RunAsync(_window, () => Hub.Instances.StopAsync(spec)), "DangerButton"));
            }
            else if (spec.Enabled)
            {
                actions.Children.Add(Ui.B("启动", (_, _) => Ui.RunAsync(_window, () => Hub.Instances.StartAsync(spec)), "GhostButton"));
            }
            DockPanel.SetDock(actions, Dock.Right);
            dock.Children.Add(actions);

            var info = new StackPanel();
            var head = Ui.Row(
                new TextBlock { Text = $"串流通道 #{spec.Id} · {spec.Name}", FontWeight = FontWeight.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                Ui.Pill(rt.StateText, Ui.InstanceTone(rt.State)),
                Ui.Pill($"端口 {spec.Port}", "muted"));
            info.Children.Add(head);
            var target = string.IsNullOrEmpty(rt.DesiredOutputId) ? "物理主屏" : $"显示目标 {rt.DesiredOutputId[..Math.Min(12, rt.DesiredOutputId.Length)]}…";
            info.Children.Add(Ui.T($"{target} · 托管凭据自动同步{(rt.Pid > 0 ? $" · PID {rt.Pid}" : string.Empty)}", "Muted"));
            dock.Children.Add(info);
            ChannelsPanel.Children.Add(Ui.Card(dock, sub: true));
        }
    }

    private void OpenPinPairing(InstanceSpec spec)
    {
        var req = Hub.Pairing.Pending.TryGetValue(spec.Id, out var pending)
            ? pending
            : new PairingRequest(spec.Id, "手动输入", string.Empty, DateTime.UtcNow);
        var win = new PairingWindow(Hub, spec, req);
        win.Show(_window);
    }

    private async void HostHandshake_Click(object? sender, RoutedEventArgs e)
    {
        var dlg = new HandshakeWindow(Hub, hostMode: true);
        await dlg.ShowDialog(_window);
        _peersSig = string.Empty;
        Refresh();
    }

    private async void JoinHandshake_Click(object? sender, RoutedEventArgs e)
    {
        var dlg = new HandshakeWindow(Hub, hostMode: false, initialHost: Hub.Deskflow.Settings.RemoteHost);
        await dlg.ShowDialog(_window);
        _peersSig = string.Empty;
        Refresh();
    }

    private async void RotateKey_Click(object? sender, RoutedEventArgs e)
    {
        if (!await Dialogs.Confirm(_window, "轮换本机 256 位主密钥后，之前牵手的电脑需使用新的 6 位牵手码重新牵手。确认继续？", "轮换统一主密钥", danger: true))
            return;
        var fp = Hub.Trust.RotateMasterKey();
        _peersSig = string.Empty;
        Refresh();
        _window.Toast("统一密钥", $"已生成新主密钥（指纹 {fp}）");
    }

    private void SyncStreamingTrust_Click(object? sender, RoutedEventArgs e)
    {
        var (merged, updated) = Hub.SyncStreamingTrustSilently();
        _clientsSig = string.Empty;
        Refresh();
        _window.Toast("投屏信任同步", merged == 0
            ? "当前没有可同步的已配对投屏客户端。"
            : $"已合并 {merged} 台客户端证书（更新了 {updated} 个串流通道，重启对应空闲通道后生效）。");
    }
}
