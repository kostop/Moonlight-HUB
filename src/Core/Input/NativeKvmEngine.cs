using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace MoonlightHub.Core;

/// <summary>原生键鼠与剪贴板引擎的实时运行状态。</summary>
public sealed record NativeKvmStatus(
    DeskflowRole Role,
    DeskflowRole RunningRole,
    int Port,
    bool Listening,
    bool Connected,
    string PeerName,
    string PeerHost,
    bool Encrypted,
    double LatencyMs,
    bool HookActive,
    bool ClipboardActive,
    bool UdpMouseActive,
    string LastError);

/// <summary>
/// Moonlight Hub 内置零感延迟原生键鼠与剪贴板互通引擎（三通道物理隔离架构）：
/// 1) 独立鼠标高频通道：Raw Input 相对位移 + 原子合并 + 专用最高优先级线程经 UDP 24993（AES-256-GCM + DSCP EF）零分配直发；
/// 2) 专用可靠键鼠通道：TCP 24992（NoDelay + DSCP EF + 持久 AesGcm）仅承载按键/点击/滚轮/切屏，绝不混入大流量；
/// 3) 独立剪贴板与文件通道：经 PeerLink HTTP 24990 异步传输文本与无损原图，复制 25MB 图片对键鼠延迟影响为 0ms。
/// </summary>
public sealed class NativeKvmEngine : IDisposable
{
    public const int DefaultPort = 24992;
    public const int DefaultUdpMousePort = KvmUdpMouseChannel.DefaultPort;

    private readonly record struct QueuedInputEvent(KvmPacketType Type, int A, int B, KvmKeyPacket Key, KvmMouseButtonPacket Button);

    private readonly HubTrustStore _trust;
    private readonly Func<HubSettings> _settings;
    private readonly Func<DeskflowSettings> _inputSettings;
    private readonly Func<SharedDisplayDocument?> _layoutProvider;
    private readonly KvmRouter _router;
    private readonly object _gate = new();

    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private KvmSecureChannel? _channel;
    private KvmUdpMouseChannel? _udpMouse;
    private Channel<QueuedInputEvent>? _reliableQueue;
    private readonly AutoResetEvent _mouseDeltaSignal = new(false);
    private readonly object _deltaGate = new();
    private int _pendingDx;
    private int _pendingDy;
    private int _hasPendingEnter;
    private int _pendingEnterX;
    private int _pendingEnterY;
    private double _fracDx;
    private double _fracDy;

    private string _connectedPeerHost = string.Empty;
    private string _connectedPeerName = string.Empty;
    private DeskflowRole _role = DeskflowRole.Off;
    private DeskflowRole _runningRole = DeskflowRole.Off;
    private string _lastError = string.Empty;
    private double _latencyMs;
    private bool _udpMouseActive;

    private object? _hook;      // WindowsInputHook (Windows only)
    private object? _injector;  // WindowsInputInjector (Windows only)
    private object? _clipboard; // NativeClipboardEngine (Windows only)

    public event Action? Changed;
    /// <summary>跨屏目标变化时触发（进入对端传对端名，返回本机或断开传 null），用于驱动原生分屏鼠标速度。</summary>
    public event Action<string?>? RemoteScreenChanged;
    /// <summary>可选对端鼠标速度倍率提供器（将 Raw Input 原始位移按用户设定的 1..20 速度倍率做亚像素缩放）。</summary>
    public Func<string?, double>? RemoteSpeedMultiplierProvider { get; set; }

    /// <param name="trust">统一密钥与信任库。</param>
    /// <param name="settings">Hub 通用设置提供器。</param>
    /// <param name="inputSettings">键鼠/对端设置提供器。</param>
    /// <param name="layoutProvider">共享多屏布局提供器。</param>
    public NativeKvmEngine(
        HubTrustStore trust,
        Func<HubSettings> settings,
        Func<DeskflowSettings> inputSettings,
        Func<SharedDisplayDocument?> layoutProvider)
    {
        _trust = trust;
        _settings = settings;
        _inputSettings = inputSettings;
        _layoutProvider = layoutProvider;
        _router = new KvmRouter(trust.DisplayName);
    }

    public NativeKvmStatus Status
    {
        get
        {
            lock (_gate)
            {
                var hookActive = OperatingSystem.IsWindows() && _hook is WindowsInputHook h && h.Running;
                var clipActive = OperatingSystem.IsWindows() && _clipboard is NativeClipboardEngine c && c.Enabled;
                return new(
                    _role,
                    _runningRole,
                    Port,
                    _listener != null,
                    _channel != null,
                    _connectedPeerName,
                    _connectedPeerHost,
                    _channel != null,
                    _latencyMs,
                    hookActive,
                    clipActive,
                    _udpMouseActive,
                    _lastError);
            }
        }
    }

    public int Port => Math.Clamp(_settings().NativeKvmPort, 1024, 65500);
    public int UdpMousePort => Port == DefaultPort ? DefaultUdpMousePort : Port + 1;
    /// <summary>主控端当前是否正把键鼠控制权交在对端电脑（零延迟同步状态，供平板硬件光标直接查询）。</summary>
    public bool IsControllingRemote => _router.IsControllingRemote;

    /// <summary>刷新共享多屏布局到路由器，画布拖屏后立即生效。</summary>
    public void RefreshTopology() => _router.UpdateTopology(_trust.DisplayName, _layoutProvider());

    /// <summary>接收经独立 PeerLink 通道发来的原生剪贴板数据（与键鼠网络通道彻底隔离）。</summary>
    /// <param name="kind">数据类型（text 或 image）。</param>
    /// <param name="data">UTF-8 文本或 PNG 图片字节。</param>
    public async Task<(bool Ok, string Message)> ApplyExternalClipboardAsync(string kind, byte[] data)
    {
        if (!_settings().NativeClipboardSync) return (false, "本机未开启原生剪贴板同步");
        if (!OperatingSystem.IsWindows()) return (false, "当前平台暂不支持原生剪贴板写入");
        EnsureClipboardStarted();
        if (_clipboard is not NativeClipboardEngine clip) return (false, "原生剪贴板未就绪");
        if (string.Equals(kind, "text", StringComparison.OrdinalIgnoreCase))
        {
            var ok = await clip.ApplyRemoteTextAsync(Encoding.UTF8.GetString(data)).ConfigureAwait(false);
            return (ok, ok ? "已同步文本到剪贴板" : "本机剪贴板被占用");
        }
        if (string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase))
        {
            var ok = await clip.ApplyRemoteImageAsync(data).ConfigureAwait(false);
            return (ok, ok ? "已同步无损图片到剪贴板" : "图片解码或剪贴板写入失败");
        }
        return (false, "不支持的剪贴板类型");
    }

    /// <summary>切换到指定角色（服务端 / 客户端 / 关闭）。</summary>
    /// <param name="role">目标角色。</param>
    /// <param name="remoteHost">客户端模式的目标服务端 IP。</param>
    public Task<(bool Ok, string Message)> SetRoleAsync(DeskflowRole role, string? remoteHost = null)
    {
        StopInternal();
        if (role == DeskflowRole.Off)
        {
            lock (_gate) { _role = DeskflowRole.Off; _runningRole = DeskflowRole.Off; _lastError = string.Empty; }
            Changed?.Invoke();
            return Task.FromResult((true, "原生键鼠引擎已停止"));
        }

        var host = (remoteHost ?? _inputSettings().RemoteHost).Trim();
        if (role == DeskflowRole.Client && !DeskflowPeer.IsValidHost(host))
            return Task.FromResult((false, "客户端模式需要先设置有效的对端电脑 IP（或通过 6 位牵手码完成牵手）"));

        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _cts = cts;
            _role = role;
            _runningRole = role;
            _lastError = string.Empty;
        }
        RefreshTopology();
        EnsureClipboardStarted();
        TryRaiseProcessPriority();

        if (role == DeskflowRole.Server)
        {
            if (OperatingSystem.IsWindows()) EnsureFirewallRules(Port, UdpMousePort);
            try
            {
                var listener = new TcpListener(IPAddress.Any, Port);
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Start();
                lock (_gate) _listener = listener;
                StartServerHook();
                _ = Task.Run(() => ServerAcceptLoopAsync(listener, cts.Token), cts.Token);
                Changed?.Invoke();
                Log.Info($"原生键鼠引擎(服务端): 已监听 TCP {Port} + 独立鼠标 UDP {UdpMousePort}（统一密钥指纹 {_trust.KeyFingerprint}）");
                return Task.FromResult((true, $"原生引擎已作为主控端启动（TCP {Port} / 独立鼠标 UDP {UdpMousePort}）"));
            }
            catch (Exception ex)
            {
                StopInternal();
                lock (_gate) _lastError = ex.Message;
                Changed?.Invoke();
                return Task.FromResult((false, $"原生服务端启动失败: {ex.Message}"));
            }
        }
        else
        {
            if (OperatingSystem.IsWindows())
                _injector = (IWindowsInputSink?)WindowsSystemInputBridge.TryStart() ?? new WindowsInputInjector(switchInputDesktop: false);
            _ = Task.Run(() => ClientConnectLoopAsync(host, cts.Token), cts.Token);
            Changed?.Invoke();
            Log.Info($"原生键鼠引擎(客户端): 正在以统一密钥连接 {host}:{Port}（独立鼠标 UDP {UdpMousePort}）");
            return Task.FromResult((true, $"原生引擎正在加密连接 {host}:{Port}"));
        }
    }

    public void Stop()
    {
        StopInternal();
        lock (_gate) { _role = DeskflowRole.Off; _runningRole = DeskflowRole.Off; }
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ Server / Client loops

    private async Task ServerAcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                KvmSecureChannel.TryApplyLowLatencySocketOptions(tcp.Client, isTcp: true);
                var peerAddr = ((IPEndPoint?)tcp.Client.RemoteEndPoint)?.Address;
                if (peerAddr is { IsIPv4MappedToIPv6: true }) peerAddr = peerAddr.MapToIPv4();
                var remoteIp = peerAddr?.ToString() ?? string.Empty;
                var channel = await KvmSecureChannel.ServerHandshakeAsync(tcp.GetStream(), _trust, ct).ConfigureAwait(false);
                var udp = channel.CreateUdpMouseChannel(bindPort: UdpMousePort);
                AttachSession(channel, udp, remoteIp, isServer: true, ct);
                Log.Info($"原生键鼠引擎: 已加密接入受控端 {channel.PeerName} ({remoteIp})，独立鼠标 UDP {UdpMousePort} 已就绪");
                await RunSessionLoopsAsync(channel, udp, isServer: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                lock (_gate) _lastError = ex.Message;
                Log.Warn("原生键鼠服务端会话结束: " + ex.Message);
                Changed?.Invoke();
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            finally
            {
                DetachSession();
                try { tcp?.Dispose(); } catch { }
            }
        }
    }

    private async Task ClientConnectLoopAsync(string host, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = IPAddress.TryParse(host, out var parsedHost)
                    ? new TcpClient(parsedHost.AddressFamily)
                    : new TcpClient();
                await tcp.ConnectAsync(host, Port, ct).ConfigureAwait(false);
                KvmSecureChannel.TryApplyLowLatencySocketOptions(tcp.Client, isTcp: true);
                var channel = await KvmSecureChannel.ClientHandshakeAsync(tcp.GetStream(), _trust, ct).ConfigureAwait(false);
                var remoteIp = ((IPEndPoint?)tcp.Client.RemoteEndPoint)?.Address ?? IPAddress.Parse(host);
                if (remoteIp.IsIPv4MappedToIPv6) remoteIp = remoteIp.MapToIPv4();
                var udp = channel.CreateUdpMouseChannel(bindPort: 0, remoteEndPoint: new IPEndPoint(remoteIp, UdpMousePort));
                AttachSession(channel, udp, host, isServer: false, ct);
                Log.Info($"原生键鼠引擎: 已加密连接到主控端 {channel.PeerName} ({host}:{Port})，独立鼠标 UDP {UdpMousePort} 已激活");

                // 立即发送 3 帧 UDP 探测包让主控端锁定受控端 UDP 端口，实现毫秒级独立鼠标直通
                for (var i = 0; i < 3; i++) udp.Send(KvmUdpMousePacketType.Probe, 0, 0);
                if (OperatingSystem.IsWindows())
                {
                    var metrics = WindowsInputInjector.QueryVirtualScreen();
                    EnqueueReliable(new(KvmPacketType.ScreenMetrics, metrics.Left, metrics.Top, default, default));
                }
                await RunSessionLoopsAsync(channel, udp, isServer: false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                lock (_gate) _lastError = ex.Message;
                Log.Debug($"原生键鼠客户端重连 {host}:{Port}: {ex.Message}");
                Changed?.Invoke();
                try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch { break; }
            }
            finally
            {
                if (OperatingSystem.IsWindows() && _injector is IWindowsInputSink inj) inj.ReleaseAll();
                DetachSession();
                try { tcp?.Dispose(); } catch { }
            }
        }
    }

    private async Task RunSessionLoopsAsync(KvmSecureChannel channel, KvmUdpMouseChannel udp, bool isServer, CancellationToken parentCt)
    {
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        var ct = sessionCts.Token;

        // 1) 专用最高优先级 UDP 鼠标线程：服务端负责接收探测包并直发鼠标位移；受控端负责阻塞收包并直接 SendInput
        Thread? mouseSenderThread = null;
        if (isServer)
        {
            mouseSenderThread = new Thread(() => ServerMouseSenderLoop(channel, udp, ct))
            {
                IsBackground = true,
                Name = "NativeMouseUdpSender",
                Priority = ThreadPriority.Highest
            };
            mouseSenderThread.Start();
        }
        var udpRecvThread = new Thread(() => UdpMouseReceiveLoop(udp, isServer, ct))
        {
            IsBackground = true,
            Name = "NativeMouseUdpReceiver",
            Priority = ThreadPriority.Highest
        };
        udpRecvThread.Start();

        // 2) 专用最高优先级可靠输入 TCP 发送线程（按键 / 点击 / 滚轮 / 切屏）
        var queue = _reliableQueue!;
        var tcpWriterThread = new Thread(() => ReliableInputWriterLoop(channel, queue, ct))
        {
            IsBackground = true,
            Name = "NativeInputTcpWriter",
            Priority = ThreadPriority.Highest
        };
        tcpWriterThread.Start();

        // 3) 轻量级 RTT 心跳与 UDP 探测/保活（客户端前 10 秒高频探测确保服务端迅速锁定 UDP 端口）
        var pingTask = Task.Run(async () =>
        {
            var fastProbes = 12;
            while (!ct.IsCancellationRequested)
            {
                var delayMs = (!isServer && fastProbes > 0) ? 250 : 3000;
                if (!isServer && fastProbes > 0) fastProbes--;
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                if (isServer)
                    await channel.SendAsync(KvmPacketType.Ping, KvmSecureChannel.EncodePing(DateTime.UtcNow.Ticks), ct).ConfigureAwait(false);
                else
                    udp.Send(KvmUdpMousePacketType.Probe, 0, 0);
            }
        }, ct);

        try
        {
            // 4) 可靠输入 TCP 接收循环
            while (!ct.IsCancellationRequested)
            {
                var frame = await channel.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame == null) break;
                await DispatchTcpFrameAsync(channel, frame.Value, isServer, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            sessionCts.Cancel();
            _mouseDeltaSignal.Set();
            queue.Writer.TryComplete();
            try { udp.Dispose(); } catch { }
            try { await pingTask.ConfigureAwait(false); } catch { }
            try { mouseSenderThread?.Join(500); } catch { }
            try { udpRecvThread.Join(500); } catch { }
            try { tcpWriterThread.Join(500); } catch { }
        }
    }

    /// <summary>纯内存累加并消费待处理的 Raw Input 位移（零网络/系统调用，供发送线程与点击前同步复用）。</summary>
    private bool TryApplyPendingDelta(out KvmRouteDecision decision)
    {
        decision = default;
        lock (_deltaGate)
        {
            var dx = Interlocked.Exchange(ref _pendingDx, 0);
            var dy = Interlocked.Exchange(ref _pendingDy, 0);
            if (dx == 0 && dy == 0) return false;
            if (!_router.IsControllingRemote)
            {
                _fracDx = 0;
                _fracDy = 0;
                return false;
            }

            // Raw Input 绕过 Windows SPI_SETMOUSESPEED，此处按用户设定的对端分屏速度做亚像素累加缩放
            var scale = RemoteSpeedMultiplierProvider?.Invoke(_router.ActivePeerOwner) ?? 1.0;
            if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0) scale = 1.0;
            _fracDx += dx * scale;
            _fracDy += dy * scale;
            var scaledDx = (int)Math.Truncate(_fracDx);
            var scaledDy = (int)Math.Truncate(_fracDy);
            _fracDx -= scaledDx;
            _fracDy -= scaledDy;
            if (scaledDx == 0 && scaledDy == 0) return false;

            decision = _router.EvaluateRemoteDelta(scaledDx, scaledDy);
            if (decision.Kind == KvmRouteActionKind.ReturnLocal)
            {
                _fracDx = 0;
                _fracDy = 0;
            }
            return true;
        }
    }

    private void CompleteReturnLocal(KvmRouteDecision step)
    {
        FlushRemoteKeyReleases();
        EnqueueReliable(new(KvmPacketType.ScreenLeave, 0, 0, default, default));
        if (OperatingSystem.IsWindows()) WindowsInputHook.SetCursorPosition(step.TargetX, step.TargetY);
        NotifyRemoteScreenChangedAsync(null);
    }

    private void ServerMouseSenderLoop(KvmSecureChannel channel, KvmUdpMouseChannel udp, CancellationToken ct)
    {
        Span<byte> pairBuf = stackalloc byte[8];
        lock (_deltaGate) { _fracDx = 0; _fracDy = 0; }

        // Wi-Fi 低抖动高频节奏：停手后的首包 0ms 立刻发出，连续高速滑动时合并为 ~500Hz (2ms，超 143Hz 刷新率 3.5 倍)；
        // 停手后在 +4ms / +12ms 自动补发 2 帧相同终点的单调尾帧，即使 Wi-Fi 偶发丢弃尾包也绝不会出现“移动距离变短停半路”。
        var minSendIntervalTicks = Stopwatch.Frequency * 2 / 1000;
        var tailDelay1Ticks = Stopwatch.Frequency * 4 / 1000;
        var tailDelay2Ticks = Stopwatch.Frequency * 8 / 1000;
        var lastSendTimestamp = 0L;
        var tailResendsRemaining = 0;
        var nextTailResendTimestamp = 0L;

        while (!ct.IsCancellationRequested)
        {
            var waitTimeoutMs = 100;
            if (tailResendsRemaining > 0 && _router.IsControllingRemote)
            {
                var remainTicks = nextTailResendTimestamp - Stopwatch.GetTimestamp();
                waitTimeoutMs = remainTicks <= 0
                    ? 0
                    : Math.Clamp((int)Math.Ceiling(remainTicks * 1000.0 / Stopwatch.Frequency), 1, 12);
            }
            if (waitTimeoutMs > 0) _mouseDeltaSignal.WaitOne(waitTimeoutMs);
            if (ct.IsCancellationRequested) break;

            // 穿屏首帧由专用高优发送线程 0ms 直发（不在 WH_MOUSE_LL 钩子内做网络/锁操作），并无缝衔接首批位移
            if (Interlocked.Exchange(ref _hasPendingEnter, 0) != 0)
            {
                lastSendTimestamp = 0;
                lock (_deltaGate) { _fracDx = 0; _fracDy = 0; }
                if (_router.IsControllingRemote)
                {
                    var ex = Volatile.Read(ref _pendingEnterX);
                    var ey = Volatile.Read(ref _pendingEnterY);
                    if (TryApplyPendingDelta(out var enterStep))
                    {
                        if (enterStep.Kind == KvmRouteActionKind.ReturnLocal)
                        {
                            tailResendsRemaining = 0;
                            CompleteReturnLocal(enterStep);
                            continue;
                        }
                        ex = enterStep.TargetX;
                        ey = enterStep.TargetY;
                    }

                    lastSendTimestamp = Stopwatch.GetTimestamp();
                    if (udp.Send(KvmUdpMousePacketType.MouseMove, ex, ey))
                    {
                        tailResendsRemaining = 2;
                        nextTailResendTimestamp = lastSendTimestamp + tailDelay1Ticks;
                    }
                    else
                    {
                        tailResendsRemaining = 0;
                        EnqueueReliable(new(KvmPacketType.ScreenEnter, ex, ey, default, default));
                    }
                    continue;
                }
                tailResendsRemaining = 0;
            }

            if (Volatile.Read(ref _pendingDx) == 0 && Volatile.Read(ref _pendingDy) == 0)
            {
                if (tailResendsRemaining > 0)
                {
                    if (!_router.IsControllingRemote)
                    {
                        tailResendsRemaining = 0;
                        continue;
                    }
                    var nowTail = Stopwatch.GetTimestamp();
                    if (nowTail >= nextTailResendTimestamp)
                    {
                        var (tx, ty) = _router.RemoteCursor;
                        if (udp.Send(KvmUdpMousePacketType.MouseMove, tx, ty))
                        {
                            tailResendsRemaining--;
                            if (tailResendsRemaining > 0)
                                nextTailResendTimestamp = nowTail + tailDelay2Ticks;
                        }
                        else
                        {
                            tailResendsRemaining = 0;
                        }
                    }
                }
                continue;
            }

            var nowSw = Stopwatch.GetTimestamp();
            var elapsed = nowSw - lastSendTimestamp;
            if (lastSendTimestamp != 0 && elapsed < minSendIntervalTicks)
            {
                var remainingMs = (minSendIntervalTicks - elapsed) * 1000.0 / Stopwatch.Frequency;
                if (remainingMs >= 1.0) Thread.Sleep(1);
            }

            if (!TryApplyPendingDelta(out var step))
            {
                if (!_router.IsControllingRemote) tailResendsRemaining = 0;
                continue;
            }
            if (step.Kind == KvmRouteActionKind.ReturnLocal)
            {
                lastSendTimestamp = 0;
                tailResendsRemaining = 0;
                CompleteReturnLocal(step);
                continue;
            }

            lastSendTimestamp = Stopwatch.GetTimestamp();
            // 首选零延迟独立 UDP 通道；若 UDP 尚未完成对端端口探测则平滑退回专用输入 TCP
            if (udp.Send(KvmUdpMousePacketType.MouseMove, step.TargetX, step.TargetY))
            {
                tailResendsRemaining = 2;
                nextTailResendTimestamp = lastSendTimestamp + tailDelay1Ticks;
            }
            else
            {
                tailResendsRemaining = 0;
                KvmSecureChannel.WriteIntPair(pairBuf, step.TargetX, step.TargetY);
                try { channel.SendSync(KvmPacketType.MouseMove, pairBuf); } catch { break; }
            }
        }
    }

    private void UdpMouseReceiveLoop(KvmUdpMouseChannel udp, bool isServer, CancellationToken ct)
    {
        var clientProbeLogged = false;
        var clientMoveLogged = false;
        var lastStatsLogTick = Environment.TickCount64;
        var lastLoggedLost = 0L;
        var lastLoggedOoo = 0L;
        var coalescedBursts = 0L;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!udp.TryReceiveBlocking(out var type, out var x, out var y, out var source)) continue;
                if (isServer)
                {
                    if (type == KvmUdpMousePacketType.Probe)
                    {
                        var newlyBound = !udp.HasPeerEndpoint;
                        udp.SetRemoteEndPoint(source);
                        // 回发一帧 UDP 探测确认，双向验证 24993 连通性并打通有状态防火墙回程通道
                        udp.Send(KvmUdpMousePacketType.Probe, 0, 0);
                        if (newlyBound)
                        {
                            lock (_gate) _udpMouseActive = true;
                            Log.Info($"原生键鼠引擎: 独立鼠标 UDP 通道已锁定对端 {source}（零延迟模式激活）");
                            Changed?.Invoke();
                        }
                    }
                }
                else
                {
                    if (!_udpMouseActive)
                    {
                        lock (_gate) _udpMouseActive = true;
                        Changed?.Invoke();
                    }
                    if (type == KvmUdpMousePacketType.Probe)
                    {
                        if (!clientProbeLogged)
                        {
                            clientProbeLogged = true;
                            Log.Info($"原生键鼠引擎: 独立鼠标 UDP 双向通道已连通（主控端 {source}）");
                        }
                    }
                    else if (type == KvmUdpMousePacketType.MouseMove)
                    {
                        if (!clientMoveLogged)
                        {
                            clientMoveLogged = true;
                            Log.Info($"原生键鼠引擎: 已开始经独立 UDP 通道直收鼠标位移（来源 {source}）");
                        }

                        // 若 Wi-Fi 突发同时送达多帧已排队坐标，立即排空内核接收缓冲区直接注入最新绝对坐标，消除排队滞后
                        var drained = 0;
                        while (drained < 64 && udp.TryReceiveNonBlocking(out var nextType, out var nx, out var ny, out _))
                        {
                            if (nextType == KvmUdpMousePacketType.MouseMove)
                            {
                                x = nx;
                                y = ny;
                                drained++;
                            }
                            else if (nextType == KvmUdpMousePacketType.Probe && !clientProbeLogged)
                            {
                                clientProbeLogged = true;
                                Log.Info($"原生键鼠引擎: 独立鼠标 UDP 双向通道已连通（主控端 {source}）");
                            }
                        }
                        if (drained > 0) coalescedBursts += drained;

                        if (OperatingSystem.IsWindows() && _injector is IWindowsInputSink inj)
                            inj.MoveMouseAbsolute(x, y);

                        var nowTick = Environment.TickCount64;
                        if (nowTick - lastStatsLogTick >= 30_000)
                        {
                            lastStatsLogTick = nowTick;
                            var stats = udp.GetStats();
                            if (stats.LostSeqGaps > lastLoggedLost || stats.OutOfOrder > lastLoggedOoo)
                            {
                                Log.Info($"原生键鼠 UDP 链路统计: 收包={stats.Received}, 新增丢包缺口={stats.LostSeqGaps - lastLoggedLost} (累计 {stats.LostSeqGaps}), 乱序={stats.OutOfOrder - lastLoggedOoo}, 突发合并={coalescedBursts}");
                                lastLoggedLost = stats.LostSeqGaps;
                                lastLoggedOoo = stats.OutOfOrder;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                Log.Debug($"原生键鼠 UDP 接收异常: {ex.Message}");
                Thread.Sleep(50);
            }
        }
    }

    private static void TryRaiseProcessPriority()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var cur = Process.GetCurrentProcess();
            if (cur.PriorityClass is ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Normal)
                cur.PriorityClass = ProcessPriorityClass.AboveNormal;
        }
        catch { }
    }

    private void ReliableInputWriterLoop(KvmSecureChannel channel, Channel<QueuedInputEvent> queue, CancellationToken ct)
    {
        Span<byte> buf8 = stackalloc byte[8];
        Span<byte> buf6 = stackalloc byte[6];
        Span<byte> buf4 = stackalloc byte[4];
        Span<byte> buf2 = stackalloc byte[2];
        var reader = queue.Reader;
        try
        {
            while (!ct.IsCancellationRequested && reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var ev))
                {
                    switch (ev.Type)
                    {
                        case KvmPacketType.KeyEvent:
                            KvmSecureChannel.WriteKey(buf6, ev.Key);
                            channel.SendSync(KvmPacketType.KeyEvent, buf6);
                            break;
                        case KvmPacketType.MouseButton:
                            buf2[0] = (byte)ev.Button.Button;
                            buf2[1] = ev.Button.Down ? (byte)1 : (byte)0;
                            channel.SendSync(KvmPacketType.MouseButton, buf2);
                            break;
                        case KvmPacketType.MouseWheel:
                            System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(buf4[..2], (short)ev.A);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(buf4.Slice(2, 2), (short)ev.B);
                            channel.SendSync(KvmPacketType.MouseWheel, buf4);
                            break;
                        case KvmPacketType.ScreenEnter:
                        case KvmPacketType.MouseMove:
                            KvmSecureChannel.WriteIntPair(buf8, ev.A, ev.B);
                            channel.SendSync(ev.Type, buf8);
                            break;
                        case KvmPacketType.ScreenLeave:
                        case KvmPacketType.ReleaseAllKeys:
                            channel.SendSync(ev.Type, ReadOnlySpan<byte>.Empty);
                            break;
                    }
                }
            }
        }
        catch { }
    }

    private async Task DispatchTcpFrameAsync(KvmSecureChannel channel, KvmFrame frame, bool isServer, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case KvmPacketType.Ping:
                await channel.SendAsync(KvmPacketType.Pong, frame.Payload, ct).ConfigureAwait(false);
                break;
            case KvmPacketType.Pong:
                var sent = KvmSecureChannel.DecodePing(frame.Payload);
                lock (_gate) _latencyMs = Math.Max(0.1, (DateTime.UtcNow.Ticks - sent) / (double)TimeSpan.TicksPerMillisecond);
                Changed?.Invoke();
                break;
            case KvmPacketType.ClipboardText:
                if (_settings().NativeClipboardSync && OperatingSystem.IsWindows() && _clipboard is NativeClipboardEngine textClip)
                    await textClip.ApplyRemoteTextAsync(Encoding.UTF8.GetString(frame.Payload)).ConfigureAwait(false);
                break;
            case KvmPacketType.ClipboardImage:
                if (_settings().NativeClipboardSync && OperatingSystem.IsWindows() && _clipboard is NativeClipboardEngine imgClip)
                    await imgClip.ApplyRemoteImageAsync(frame.Payload).ConfigureAwait(false);
                break;
            case KvmPacketType.ScreenEnter:
                if (!isServer && OperatingSystem.IsWindows() && _injector is IWindowsInputSink enterInj)
                {
                    var (x, y) = KvmSecureChannel.DecodeIntPair(frame.Payload);
                    enterInj.MoveMouseAbsolute(x, y);
                }
                break;
            case KvmPacketType.ScreenLeave:
            case KvmPacketType.ReleaseAllKeys:
                if (!isServer && OperatingSystem.IsWindows() && _injector is IWindowsInputSink leaveInj)
                    leaveInj.ReleaseAll();
                break;
            case KvmPacketType.MouseMove:
                if (!isServer && OperatingSystem.IsWindows() && _injector is IWindowsInputSink moveInj)
                {
                    var (x, y) = KvmSecureChannel.DecodeIntPair(frame.Payload);
                    moveInj.MoveMouseAbsolute(x, y);
                }
                break;
            case KvmPacketType.MouseButton:
                if (!isServer && OperatingSystem.IsWindows() && _injector is IWindowsInputSink btnInj)
                    btnInj.SendMouseButton(KvmSecureChannel.DecodeMouseButton(frame.Payload));
                break;
            case KvmPacketType.MouseWheel:
                if (!isServer && OperatingSystem.IsWindows() && _injector is IWindowsInputSink wheelInj)
                {
                    var (dx, dy) = KvmSecureChannel.DecodeWheel(frame.Payload);
                    wheelInj.SendMouseWheel(dx, dy);
                }
                break;
            case KvmPacketType.KeyEvent:
                if (!isServer && OperatingSystem.IsWindows() && _injector is IWindowsInputSink keyInj)
                    keyInj.SendKey(KvmSecureChannel.DecodeKey(frame.Payload));
                break;
        }
    }

    // ------------------------------------------------------------------ Server hook callbacks（零锁/零网络 I/O 热路径）

    private void StartServerHook()
    {
        if (!OperatingSystem.IsWindows()) return;
        var hook = new WindowsInputHook(
            () => _router.IsControllingRemote,
            OnLocalEdgeCheck,
            OnRawMouseDelta,
            OnLocalMouseButton,
            OnLocalMouseWheel,
            OnLocalKey,
            OnForceReturnLocal,
            () => _inputSettings().TouchIsolation);
        hook.Start();
        _hook = hook;
    }

    private bool OnLocalEdgeCheck(int oldX, int oldY, int nextX, int nextY)
    {
        if (_channel == null) return false;
        var decision = _router.EvaluateLocalMotion(oldX, oldY, nextX, nextY);
        if (decision.Kind == KvmRouteActionKind.EnterPeer)
        {
            // 在 WH_MOUSE_LL 钩子内绝不做网络发送或跨线程同步：立即投递给高优鼠标线程零延迟直发
            Volatile.Write(ref _pendingEnterX, decision.TargetX);
            Volatile.Write(ref _pendingEnterY, decision.TargetY);
            Volatile.Write(ref _hasPendingEnter, 1);
            _mouseDeltaSignal.Set();
            NotifyRemoteScreenChangedAsync(decision.TargetOwner);
            return true;
        }
        return false;
    }

    private void NotifyRemoteScreenChangedAsync(string? targetOwner)
    {
        var handler = RemoteScreenChanged;
        if (handler == null) return;
        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            var (cb, owner) = ((Action<string?>, string?))state!;
            try { cb(owner); } catch { }
        }, (handler, targetOwner));
    }

    private void OnRawMouseDelta(int dx, int dy)
    {
        if (_channel == null || !_router.IsControllingRemote) return;
        Interlocked.Add(ref _pendingDx, dx);
        Interlocked.Add(ref _pendingDy, dy);
        _mouseDeltaSignal.Set();
    }

    private void FlushAndSyncPositionForReliableEvent()
    {
        if (TryApplyPendingDelta(out var step) && step.Kind == KvmRouteActionKind.ReturnLocal)
        {
            CompleteReturnLocal(step);
            return;
        }
        if (!_router.IsControllingRemote) return;
        var (tx, ty) = _router.RemoteCursor;
        // 点击/滚轮前经可靠 TCP 先同步权威终点坐标，彻底防止快甩即点因 UDP 尚未送达或丢包而点偏/停短
        EnqueueReliable(new(KvmPacketType.MouseMove, tx, ty, default, default));
        _mouseDeltaSignal.Set();
    }

    private bool OnLocalMouseButton(KvmMouseButtons button, bool down)
    {
        if (down)
        {
            _router.UpdateButton(button, true);
            if (!_router.IsControllingRemote || _channel == null) return false;
            FlushAndSyncPositionForReliableEvent();
            if (!_router.IsControllingRemote) return false;
            EnqueueReliable(new(KvmPacketType.MouseButton, 0, 0, default, new(button, true)));
            return true;
        }

        if (!_router.IsControllingRemote || _channel == null)
        {
            _router.UpdateButton(button, false);
            return false;
        }
        // 松开前先按按住状态冲刷最后一段拖动位移并同步坐标，确保拖放释放点 100% 精准
        FlushAndSyncPositionForReliableEvent();
        _router.UpdateButton(button, false);
        EnqueueReliable(new(KvmPacketType.MouseButton, 0, 0, default, new(button, false)));
        return true;
    }

    private bool OnLocalMouseWheel(short dx, short dy)
    {
        if (!_router.IsControllingRemote || _channel == null) return false;
        FlushAndSyncPositionForReliableEvent();
        if (!_router.IsControllingRemote) return false;
        EnqueueReliable(new(KvmPacketType.MouseWheel, dx, dy, default, default));
        return true;
    }

    private bool OnLocalKey(KvmKeyPacket key)
    {
        if (!_router.IsControllingRemote || _channel == null) return false;
        _router.TrackRemoteKey(key);
        EnqueueReliable(new(KvmPacketType.KeyEvent, 0, 0, key, default));
        return true;
    }

    private void OnForceReturnLocal()
    {
        if (!_router.IsControllingRemote) return;
        var ret = _router.ForceReturnLocal();
        FlushRemoteKeyReleases();
        EnqueueReliable(new(KvmPacketType.ScreenLeave, 0, 0, default, default));
        if (OperatingSystem.IsWindows()) WindowsInputHook.SetCursorPosition(ret.TargetX, ret.TargetY);
        RemoteScreenChanged?.Invoke(null);
    }

    private void FlushRemoteKeyReleases()
    {
        foreach (var k in _router.DrainRemoteKeyReleases())
            EnqueueReliable(new(KvmPacketType.KeyEvent, 0, 0, k, default));
    }

    private void EnqueueReliable(QueuedInputEvent ev)
    {
        _reliableQueue?.Writer.TryWrite(ev);
    }

    // ------------------------------------------------------------------ 独立剪贴板通道（经 PeerLink HTTP 隔离传输）

    private void EnsureClipboardStarted()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (_clipboard is not NativeClipboardEngine clip)
        {
            clip = new NativeClipboardEngine();
            clip.LocalTextCopied += text =>
            {
                if (!_settings().NativeClipboardSync) return;
                var target = ResolveClipboardTargetHost();
                if (!string.IsNullOrEmpty(target))
                    _ = PeerLink.SendClipboardAsync(target, "text", Encoding.UTF8.GetBytes(text));
            };
            clip.LocalImageCopied += png =>
            {
                if (!_settings().NativeClipboardSync) return;
                var target = ResolveClipboardTargetHost();
                if (!string.IsNullOrEmpty(target))
                    _ = PeerLink.SendClipboardAsync(target, "image", png);
            };
            clip.Start();
            _clipboard = clip;
        }
        clip.Enabled = _settings().NativeClipboardSync;
        if (clip.Enabled) NativeClipboardEngine.StopLegacyClipboardSidecars();
    }

    private string ResolveClipboardTargetHost()
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(_connectedPeerHost)) return _connectedPeerHost;
        }
        var configured = _inputSettings().RemoteHost.Trim();
        return DeskflowPeer.IsValidHost(configured) ? configured : string.Empty;
    }

    private void AttachSession(KvmSecureChannel channel, KvmUdpMouseChannel udp, string peerHost, bool isServer, CancellationToken ct)
    {
        lock (_gate)
        {
            _channel?.Dispose();
            _udpMouse?.Dispose();
            _channel = channel;
            _udpMouse = udp;
            _reliableQueue = Channel.CreateUnbounded<QueuedInputEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
            _connectedPeerHost = peerHost;
            _connectedPeerName = channel.PeerName;
            _udpMouseActive = !isServer;
            _lastError = string.Empty;
        }
        Changed?.Invoke();
    }

    private void DetachSession()
    {
        if (_router.IsControllingRemote)
        {
            var ret = _router.ForceReturnLocal();
            if (OperatingSystem.IsWindows()) WindowsInputHook.SetCursorPosition(ret.TargetX, ret.TargetY);
            RemoteScreenChanged?.Invoke(null);
        }
        lock (_gate)
        {
            _reliableQueue?.Writer.TryComplete();
            _reliableQueue = null;
            _udpMouse?.Dispose();
            _udpMouse = null;
            _channel?.Dispose();
            _channel = null;
            _connectedPeerHost = string.Empty;
            _connectedPeerName = string.Empty;
            _udpMouseActive = false;
            _latencyMs = 0;
        }
        Changed?.Invoke();
    }

    private void StopInternal()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
        lock (_gate)
        {
            try { _listener?.Stop(); } catch { }
            _listener = null;
            _runningRole = DeskflowRole.Off;
        }
        DetachSession();
        if (OperatingSystem.IsWindows() && _hook is WindowsInputHook h) { h.Dispose(); _hook = null; }
        if (OperatingSystem.IsWindows() && _injector is IWindowsInputSink sink) { sink.Dispose(); _injector = null; }
        if (OperatingSystem.IsWindows() && _clipboard is NativeClipboardEngine c) { c.Enabled = false; }
    }

    private static void EnsureFirewallRules(int tcpPort, int udpPort)
    {
        EnsureSingleRule("Moonlight Hub 原生键鼠", "TCP", tcpPort);
        EnsureSingleRule("Moonlight Hub 独立鼠标通道", "UDP", udpPort);
    }

    private static void EnsureSingleRule(string name, string protocol, int port)
    {
        var (code, _) = ProcessUtil.Run("netsh.exe", $"advfirewall firewall show rule name=\"{name}\"", 10000);
        if (code == 0) return;
        ProcessUtil.Run("netsh.exe", $"advfirewall firewall add rule name=\"{name}\" dir=in action=allow protocol={protocol} localport={port} profile=any", 10000);
    }

    public void Dispose()
    {
        StopInternal();
        _mouseDeltaSignal.Dispose();
        if (OperatingSystem.IsWindows() && _clipboard is NativeClipboardEngine c) { c.Dispose(); _clipboard = null; }
    }
}
