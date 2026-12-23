using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MoonlightHub.Core;

namespace MoonlightHub.UI;

/// <summary>两台电脑统一牵手窗口：支持生成 6 位牵手码或输入对端牵手码建立单密钥信任。</summary>
public partial class HandshakeWindow : Window
{
    private readonly Hub _hub;
    private readonly bool _hostMode;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public bool Completed { get; private set; }

    public HandshakeWindow() : this(App.Instance.Hub, hostMode: true) { }

    /// <param name="hub">运行中的 Moonlight Hub 核心。</param>
    /// <param name="hostMode">true 为本机生成牵手码，false 为输入对端牵手码加入。</param>
    /// <param name="initialHost">加入模式预填的对端 IP。</param>
    public HandshakeWindow(Hub hub, bool hostMode, string? initialHost = null)
    {
        _hub = hub;
        _hostMode = hostMode;
        InitializeComponent();

        HostPanel.IsVisible = hostMode;
        JoinPanel.IsVisible = !hostMode;

        if (hostMode)
        {
            TitleText.Text = "生成 6 位牵手码";
            StartHostSession();
            _timer.Tick += (_, _) => UpdateHostCountdown();
            _timer.Start();
            _hub.Handshake.SessionChanged += OnSessionChanged;
        }
        else
        {
            TitleText.Text = "牵手另一台电脑";
            if (!string.IsNullOrWhiteSpace(initialHost)) HostBox.Text = initialHost.Trim();
            Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (string.IsNullOrWhiteSpace(HostBox.Text)) PasteInviteBox.Focus();
                else JoinCodeBox.Focus();
            });
        }

        Closed += (_, _) =>
        {
            _timer.Stop();
            if (_hostMode) _hub.Handshake.SessionChanged -= OnSessionChanged;
        };
    }

    private void StartHostSession()
    {
        var session = _hub.Handshake.StartSession();
        var ip = Hub.GetHostAddresses().FirstOrDefault().Address ?? "127.0.0.1";
        CodeText.Text = session.FormattedCode;
        InviteBox.Text = HandshakeService.FormatInvite(ip, session.Code);
        UpdateHostCountdown();
    }

    private void UpdateHostCountdown()
    {
        var session = _hub.Handshake.ActiveSession;
        if (session == null)
        {
            CodeText.Text = "已完成 / 过期";
            CountdownText.Text = "可点击「重新生成」开启新牵手会话";
            return;
        }
        var rem = session.Remaining(DateTime.UtcNow);
        CountdownText.Text = $"有效期剩余 {rem.Minutes:D2}:{rem.Seconds:D2} · 最多允许 5 次尝试";
    }

    private void OnSessionChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_hub.Handshake.ActiveSession == null)
            {
                Completed = true;
                UpdateHostCountdown();
            }
        });
    }

    private async void CopyInvite_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb && !string.IsNullOrEmpty(InviteBox.Text))
                await cb.SetTextAsync(InviteBox.Text);
            CountdownText.Text = "已复制牵手口令到剪贴板";
        }
        catch { }
    }

    private void Regenerate_Click(object? sender, RoutedEventArgs e) => StartHostSession();

    private void PasteInvite_Changed(object? sender, TextChangedEventArgs e)
    {
        if (HandshakeService.TryParseInvite(PasteInviteBox.Text ?? string.Empty, out var host, out var code))
        {
            HostBox.Text = host;
            JoinCodeBox.Text = code;
        }
    }

    private async void Join_Click(object? sender, RoutedEventArgs e)
    {
        var host = (HostBox.Text ?? string.Empty).Trim();
        var code = HandshakeService.NormalizeCode(JoinCodeBox.Text ?? string.Empty);
        if (string.IsNullOrWhiteSpace(host) || code.Length != 6)
        {
            SetStatus("请填写有效的对端 IP 与 6 位数字牵手码。", error: true);
            return;
        }

        JoinBtn.IsEnabled = false;
        SetStatus("正在校验牵手码并加密同步统一密钥…", error: false);
        try
        {
            var (ok, message, peer) = await _hub.Handshake.JoinPeerAsync(host, code).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ok)
                {
                    SetStatus(message, error: true);
                    JoinBtn.IsEnabled = true;
                    return;
                }
                Completed = true;
                _hub.Deskflow.UpdateSettings(s => s.RemoteHost = host);
                _hub.OnPeerHandshaked(host, peer?.Name ?? host);
                SetStatus(message, error: false, ok: true);
                var closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                closeTimer.Tick += (_, _) => { closeTimer.Stop(); Close(); };
                closeTimer.Start();
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetStatus("牵手失败: " + ex.Message, error: true);
                JoinBtn.IsEnabled = true;
            });
        }
    }

    private void SetStatus(string text, bool error, bool ok = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = Ui.Res(error ? "DangerBrush" : ok ? "SuccessBrush" : "MutedBrush");
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
