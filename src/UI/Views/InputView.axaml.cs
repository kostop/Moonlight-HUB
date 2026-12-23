using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MoonlightHub.Core;

namespace MoonlightHub.UI.Views;

/// <summary>键鼠与文件页面：把键鼠共享、共享剪贴板、文件快传与文件夹共享收拢到极简两张卡片，高级选项默认折叠。</summary>
public partial class InputView : UserControl, IRefreshable
{
    private readonly MainWindow _window;
    private bool _loading;
    private bool _hostEdited;
    private DateTime _lastLegacyUtc = DateTime.MinValue;
    private DateTime _lastSharesUtc = DateTime.MinValue;
    private int _sharesLoading;
    private List<SharedFolderInfo> _localShares = [];
    private List<SharedFolderInfo> _peerShares = [];
    private string _peerSharesHost = string.Empty;

    public InputView() : this(App.Instance.MainWin) { }

    public InputView(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        RemoteHostBox.TextChanged += (_, _) => { if (!_loading) _hostEdited = true; };
        if (!OperatingSystem.IsWindows())
        {
            SmbFileBox.IsVisible = false;
            ShareSection.IsVisible = false;
            TouchIsolationBox.IsVisible = false;
            FilterBox.IsVisible = false;
            MonitorBox.IsVisible = false;
        }
        LoadOptions();
    }

    private Hub Hub => _window.Hub;
    private InputHub Input => Hub.Input;
    private DeskflowManager Df => Hub.Deskflow;

    private void LoadOptions()
    {
        _loading = true;
        try
        {
            var s = Df.Settings;
            EngineNative.IsChecked = Input.ActiveEngineMode == InputEngineMode.Native;
            EngineLegacy.IsChecked = Input.ActiveEngineMode == InputEngineMode.LegacyDeskflow;
            LinkBox.IsChecked = s.LinkPeer;
            NativeClipBox.IsChecked = Hub.Settings.NativeClipboardSync;
            SmbFileBox.IsChecked = s.SmbFileClipboard;
            TouchIsolationBox.IsChecked = s.TouchIsolation;
            ProtectCoreBox.IsChecked = s.ProtectCoreFromExternalStop;
            ManagedBox.IsChecked = s.Managed;
            FilterBox.IsChecked = s.UseTouchFilter;
            MonitorBox.IsChecked = s.KeyboardReleaseMonitor;
            if (!_hostEdited) RemoteHostBox.Text = s.RemoteHost;
        }
        finally { _loading = false; }
    }

    public void Refresh()
    {
        LoadOptions();
        var s = Df.Settings;
        var nativeMode = Input.ActiveEngineMode == InputEngineMode.Native;
        var running = Input.EffectiveRunningRole;
        var peers = Input.EffectivePeers;

        var tone = running == DeskflowRole.Off ? "muted"
            : peers.Count > 0 ? "ok"
            : "accent";
        StatusPill.Background = Ui.Res(tone switch { "ok" => "SuccessSoftBrush", "accent" => "AccentSoftBrush", _ => "Surface3Brush" });
        StatusText.Foreground = Ui.Res(tone switch { "ok" => "SuccessBrush", "accent" => "AccentBrush", _ => "MutedBrush" });
        StatusText.Text = running == DeskflowRole.Off ? "已暂停"
            : peers.Count > 0 ? $"已连接 {string.Join(", ", peers)}"
            : running == DeskflowRole.Server ? "主控等待连接"
            : "正在连接对端";

        StyleRoleBtn(ServerBtn, s.Role == DeskflowRole.Server);
        StyleRoleBtn(ClientBtn, s.Role == DeskflowRole.Client);
        StyleRoleBtn(OffBtn, s.Role == DeskflowRole.Off);
        ClientSub.Text = string.IsNullOrWhiteSpace(s.RemoteHost) ? "先填写 IP 或 6 位牵手" : $"连接 {s.RemoteHost}";

        if (OperatingSystem.IsWindows() && Hub.FileClipboard is { } fc)
            FileStatusText.Text = fc.LastStatus;
        else
            FileStatusText.Text = string.Empty;

        BuildInfoGrid(s, nativeMode);

        if (OperatingSystem.IsWindows() && ((DateTime.UtcNow - _lastSharesUtc) > TimeSpan.FromSeconds(20) || _peerSharesHost != s.RemoteHost))
            TriggerSharesRefresh(forceLocal: false);

        if ((DateTime.UtcNow - _lastLegacyUtc) > TimeSpan.FromSeconds(15))
        {
            _lastLegacyUtc = DateTime.UtcNow;
            _ = Task.Run(() =>
            {
                var legacy = Df.LegacyStatus();
                Dispatcher.UIThread.Post(() => LegacyText.Text = legacy);
            });
        }
    }

    private void StyleRoleBtn(Button btn, bool active)
    {
        btn.Classes.Set("primary", active);
        btn.Classes.Set("ghost", !active);
    }

    private void ShowAction(string msg)
    {
        ActionText.Text = msg;
        ActionText.IsVisible = !string.IsNullOrWhiteSpace(msg);
    }

    // ------------------------------------------------------------------ 文件夹共享

    private void TriggerSharesRefresh(bool forceLocal)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (Interlocked.Exchange(ref _sharesLoading, 1) == 1) return;
        var host = Df.Settings.RemoteHost.Trim();
        _lastSharesUtc = DateTime.UtcNow;
        _peerSharesHost = host;
        _ = Task.Run(async () =>
        {
            try
            {
                var local = Hub.FileClipboard?.GetLocalShares(forceLocal).ToList() ?? [];
                List<SharedFolderInfo> peer = [];
                if (DeskflowPeer.IsValidHost(host))
                {
                    try { peer = await PeerLink.GetPeerSharesAsync(host, TimeSpan.FromSeconds(4)).ConfigureAwait(false); }
                    catch { }
                }
                Dispatcher.UIThread.Post(() =>
                {
                    _localShares = local;
                    _peerShares = peer;
                    RenderShares();
                });
            }
            finally
            {
                Interlocked.Exchange(ref _sharesLoading, 0);
            }
        });
    }

    private void RenderShares()
    {
        var peerHost = Df.Settings.RemoteHost.Trim();
        var peerName = Df.PeerHub?.Screen ?? (string.IsNullOrEmpty(peerHost) ? "对端" : peerHost);
        PeerSharesLabel.Text = $"{peerName} 共享";

        PeerSharesPanel.Children.Clear();
        if (_peerShares.Count == 0)
        {
            PeerSharesPanel.Children.Add(new TextBlock
            {
                Text = DeskflowPeer.IsValidHost(peerHost) ? "暂未发现对端共享文件夹（或对端未在线）" : "完成 6 位牵手后自动显示对端共享文件夹",
                Classes = { "muted" },
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
        else
        {
            foreach (var share in _peerShares)
            {
                var unc = $@"\\{peerHost}\{share.Name}";
                var btn = new Button
                {
                    Content = $"打开 {share.Name}",
                    Classes = { "ghost" },
                    Margin = new Thickness(0, 0, 8, 6),
                    Padding = new Thickness(12, 6)
                };
                ToolTip.SetTip(btn, $"{unc}（对端路径：{share.Path}）");
                btn.Click += (_, _) => OpenPeerShare(peerHost, share.Name);
                PeerSharesPanel.Children.Add(btn);
            }
        }

        LocalSharesPanel.Children.Clear();
        if (_localShares.Count == 0)
        {
            LocalSharesPanel.Children.Add(new TextBlock
            {
                Text = "本机暂无共享文件夹，点击右上角「共享新文件夹…」即可添加",
                Classes = { "muted" },
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
        else
        {
            foreach (var share in _localShares)
            {
                var chip = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Background = Ui.Res("Surface2Brush"),
                    BorderBrush = Ui.Res("BorderBrush"),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 4),
                    Margin = new Thickness(0, 0, 8, 6)
                };
                var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
                var openBtn = new Button
                {
                    Content = share.Name,
                    Classes = { "ghost" },
                    Padding = new Thickness(4, 2),
                    Margin = new Thickness(0)
                };
                ToolTip.SetTip(openBtn, $"点击打开本机目录：{share.Path}");
                openBtn.Click += (_, _) => OpenLocalFolder(share.Path);
                row.Children.Add(openBtn);

                if (!share.Name.Equals("Users", StringComparison.OrdinalIgnoreCase))
                {
                    var delBtn = new Button
                    {
                        Content = "×",
                        Classes = { "ghost" },
                        Padding = new Thickness(5, 1),
                        Margin = new Thickness(0),
                        FontSize = 12
                    };
                    ToolTip.SetTip(delBtn, $"取消共享 {share.Name}");
                    delBtn.Click += (_, _) => RemoveLocalShareAsync(share.Name);
                    row.Children.Add(delBtn);
                }
                chip.Child = row;
                LocalSharesPanel.Children.Add(chip);
            }
        }
    }

    private void OpenPeerShare(string host, string shareName)
    {
        if (!OperatingSystem.IsWindows()) return;
        var unc = $@"\\{host}\{shareName}";
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            Hub.FileClipboard?.EnsurePeerCredential(host);
            try { Process.Start(new ProcessStartInfo("explorer.exe", unc) { UseShellExecute = true }); }
            catch (Exception ex) { _window.Toast("打开共享失败", ex.Message, error: true); }
        }));
    }

    private void OpenLocalFolder(string path)
    {
        if (!Directory.Exists(path))
        {
            _window.Toast("文件夹共享", $"目录不存在：{path}", error: true);
            return;
        }
        try { Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true }); }
        catch (Exception ex) { _window.Toast("打开目录失败", ex.Message, error: true); }
    }

    private async void AddShare_Click(object? sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindows() || Hub.FileClipboard is not { } fc) return;
        var picked = await _window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择要共享给对端电脑的文件夹",
            AllowMultiple = false
        });
        var folder = picked.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(folder)) return;
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            var (ok, msg) = fc.AddLocalShare(folder);
            Dispatcher.UIThread.Post(() =>
            {
                _window.Toast("文件夹共享", msg, !ok);
                TriggerSharesRefresh(forceLocal: true);
            });
        }));
    }

    private async void RemoveLocalShareAsync(string shareName)
    {
        if (!OperatingSystem.IsWindows() || Hub.FileClipboard is not { } fc) return;
        if (!await Dialogs.Confirm(_window, $"取消共享「{shareName}」？（仅停止网络共享，不会删除文件夹内的任何文件）", "取消共享"))
            return;
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            var (ok, msg) = fc.RemoveLocalShare(shareName);
            Dispatcher.UIThread.Post(() =>
            {
                _window.Toast("文件夹共享", msg, !ok);
                TriggerSharesRefresh(forceLocal: true);
            });
        }));
    }

    private void RefreshShares_Click(object? sender, RoutedEventArgs e) => TriggerSharesRefresh(forceLocal: true);

    // ------------------------------------------------------------------ 诊断与操作

    private void BuildInfoGrid(DeskflowSettings s, bool nativeMode)
    {
        var rows = new List<(string Label, string Value)>();
        if (nativeMode)
        {
            var st = Input.Native.Status;
            rows.Add(("当前引擎", "Moonlight Hub 内置原生加密引擎"));
            rows.Add(("加密方式", st.Encrypted ? $"AES-256-GCM（指纹 {Hub.Trust.KeyFingerprint}）" : $"待连接（指纹 {Hub.Trust.KeyFingerprint}）"));
            rows.Add(("输入通道", $"独立鼠标 UDP {Input.Native.UdpMousePort}（{(st.UdpMouseActive ? "已激活 · 零感低延迟" : "等待探测")}） / 键控 TCP {st.Port}"));
            rows.Add(("已连接对端", st.Connected ? $"{st.PeerName} ({st.PeerHost}) · 往返 {st.LatencyMs:0.0}ms" : "未连接"));
            rows.Add(("剪贴板通道", st.ClipboardActive ? "独立 PeerLink 通道实时同步（文本 + 无损原图，零阻塞键鼠）" : "未开启"));
            if (!string.IsNullOrWhiteSpace(st.LastError)) rows.Add(("最近提示", st.LastError));
        }
        else
        {
            var st = Df.Status;
            rows.Add(("当前引擎", "兼容 Deskflow 核心"));
            rows.Add(("状态", st.Summary));
            rows.Add(("本机屏幕名", string.IsNullOrEmpty(st.ScreenName) ? "—" : st.ScreenName));
            rows.Add(("联动服务", Df.Link.Listening ? $"TCP {PeerLink.Port}（统一指纹 {Hub.Trust.KeyFingerprint}）" : Df.Link.ListenError));
            if (Df.PeerHub is { } peer) rows.Add(("对端 Hub", peer.Text));
            else if (!string.IsNullOrEmpty(Df.PeerHubError)) rows.Add(("对端 Hub", Df.PeerHubError));
        }

        InfoGrid.Children.Clear();
        InfoGrid.RowDefinitions.Clear();
        for (var i = 0; i < rows.Count; i++)
        {
            InfoGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var k = new TextBlock { Text = rows[i].Label, Classes = { "muted" }, Margin = new Thickness(0, 3, 10, 3) };
            var v = new TextBlock { Text = rows[i].Value, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
            Grid.SetRow(k, i); Grid.SetColumn(k, 0);
            Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            InfoGrid.Children.Add(k); InfoGrid.Children.Add(v);
        }
    }

    private async void Engine_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var target = EngineNative.IsChecked == true ? InputEngineMode.Native : InputEngineMode.LegacyDeskflow;
        if (target == Input.ActiveEngineMode) return;
        if (target == InputEngineMode.Native && Df.Status.MainCores > 0)
        {
            var ok = await Dialogs.Confirm(_window,
                "切换到内置原生加密引擎将停止当前兼容的 deskflow-core，并改由本机统一密钥引擎接管键鼠与剪贴板。建议两台电脑都切到原生模式，是否继续？",
                "切换为内置原生引擎");
            if (!ok) { LoadOptions(); return; }
        }
        Ui.RunAsync(_window, async () =>
        {
            var (ok, msg) = await Input.SetEngineModeAsync(target).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => { ShowAction(msg); Refresh(); });
            _window.Toast("键鼠引擎", msg, !ok);
        });
    }

    private void SwitchRole(DeskflowRole role, string? host = null)
    {
        Ui.RunAsync(_window, async () =>
        {
            var (ok, msg) = await Input.SetRoleAsync(role, host).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => { ShowAction(msg); Refresh(); });
            _window.Toast("键鼠共享", msg, !ok);
        });
    }

    private void Server_Click(object? sender, RoutedEventArgs e) => SwitchRole(DeskflowRole.Server);

    private void Client_Click(object? sender, RoutedEventArgs e)
    {
        var host = (RemoteHostBox.Text ?? string.Empty).Trim();
        if (!DeskflowPeer.IsValidHost(host))
        {
            _window.Toast("对端地址", "请先填写有效的对端 IP 或通过「6 位牵手」完成配对。", error: true);
            return;
        }
        _hostEdited = false;
        SwitchRole(DeskflowRole.Client, host);
    }

    private async void Off_Click(object? sender, RoutedEventArgs e)
    {
        if (Df.Settings.ProtectCoreFromExternalStop && !await Dialogs.Confirm(_window, "确认暂停当前键鼠共享？", "暂停键鼠共享", danger: true))
            return;
        SwitchRole(DeskflowRole.Off);
    }

    private void SavePeer_Click(object? sender, RoutedEventArgs e)
    {
        var host = (RemoteHostBox.Text ?? string.Empty).Trim();
        if (!DeskflowPeer.IsValidHost(host))
        {
            _window.Toast("对端地址", "地址格式无效。", error: true);
            return;
        }
        _hostEdited = false;
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            var notes = Df.SetPeerHost(host);
            var msg = notes.Count > 0 ? string.Join("；", notes) : $"已保存对端地址 {host}";
            Dispatcher.UIThread.Post(() => { ShowAction(msg); TriggerSharesRefresh(forceLocal: false); Refresh(); });
            _window.Toast("对端地址", msg);
        }));
    }

    private async void OpenHandshake_Click(object? sender, RoutedEventArgs e)
    {
        var dlg = new HandshakeWindow(Hub, hostMode: false, initialHost: RemoteHostBox.Text);
        await dlg.ShowDialog(_window);
        if (dlg.Completed) { _hostEdited = false; TriggerSharesRefresh(forceLocal: true); Refresh(); }
    }

    private void Option_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Hub.Settings.NativeClipboardSync = NativeClipBox.IsChecked == true;
        Hub.Settings.Save();
        Df.UpdateSettings(s =>
        {
            s.LinkPeer = LinkBox.IsChecked == true;
            s.SmbFileClipboard = SmbFileBox.IsChecked == true;
            s.TouchIsolation = TouchIsolationBox.IsChecked == true;
            s.ProtectCoreFromExternalStop = ProtectCoreBox.IsChecked == true;
            s.Managed = ManagedBox.IsChecked == true;
            s.UseTouchFilter = FilterBox.IsChecked == true;
            s.KeyboardReleaseMonitor = MonitorBox.IsChecked == true;
        });
        Refresh();
    }

    private async void PeerShareAccount_Click(object? sender, RoutedEventArgs e)
    {
        var current = Df.Settings.PeerShareUser;
        var peer = Df.PeerHub?.Screen ?? Df.Settings.RemoteHost;
        var creds = await Dialogs.Credentials(_window, "共享访问账户",
            $"访问 {peer} 的共享文件夹时使用的 Windows 账户和密码（留空表示清除并沿用系统凭据管理器）。", current);
        if (creds is not { } result) return;
        Df.UpdateSettings(s =>
        {
            s.PeerShareUser = result.User;
            s.PeerSharePassword = string.IsNullOrEmpty(result.Password) ? string.Empty : Dpapi.Protect(result.Password);
        });
        _window.Toast("文件夹共享", string.IsNullOrEmpty(result.User) ? "已清除保存的访问账户" : $"已保存访问账户 {result.User}");
    }

    private void ReapplyLegacy_Click(object? sender, RoutedEventArgs e)
    {
        Ui.RunAsync(_window, async () =>
        {
            var s = Df.Settings;
            var (ok, msg) = await Df.SetRoleAsync(s.Role, s.RemoteHost, cascade: false).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => { ShowAction(msg); Refresh(); });
            _window.Toast("兼容核心", msg, !ok);
        });
    }

    private void TakeOver_Click(object? sender, RoutedEventArgs e)
    {
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            var notes = Df.TakeOverLegacy();
            Dispatcher.UIThread.Post(() => { ShowAction(string.Join("；", notes)); _lastLegacyUtc = DateTime.MinValue; Refresh(); });
        }));
    }

    private async void Restore_Click(object? sender, RoutedEventArgs e)
    {
        if (!await Dialogs.Confirm(_window, "将交还 Deskflow 原有开机自启并停止本机 Hub 托管，是否继续？", "回退旧自启", danger: true))
            return;
        Ui.RunAsync(_window, () => Task.Run(() =>
        {
            var notes = Df.RestoreLegacy();
            Dispatcher.UIThread.Post(() => { ShowAction(string.Join("；", notes)); _lastLegacyUtc = DateTime.MinValue; Refresh(); });
        }));
    }

    private void OpenConfig_Click(object? sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(Df.ConfigPath);
        if (!string.IsNullOrEmpty(dir)) ProcessUtil.OpenInShell(dir);
    }
}
