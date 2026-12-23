using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MoonlightHub.Core;

/// <summary>What the other computer's hub reports about itself.</summary>
public sealed record PeerHubInfo(string Screen, string Os, string Version, DeskflowRole Role, DeskflowRole Running, List<string> Peers,
    double DpiScale = 0, int DesktopWidth = 0, int DesktopHeight = 0, List<SharedMonitor>? Monitors = null, bool DisplayBusy = false,
    bool FileClipboard = false, bool ProtectCore = true, string NodeId = "", string KeyFingerprint = "", string KvmEngine = "legacy",
    int KvmPort = 0, string VirtualBackend = "")
{
    public string Text => $"{Screen} ({Os}, v{Version}) · {DeskflowManager.RoleName(Running)}" + (Peers.Count > 0 ? " · 已连接 " + string.Join(", ", Peers) : string.Empty);
}

/// <summary>
/// Links the Moonlight Hubs of the two computers so that one click switches both: when this computer becomes a client,
/// the other hub is first told to become the server (and waits until it listens); when it becomes the server, the other
/// hub is told to connect as a client (to the address it was contacted from). Requests carry the Deskflow side-channel
/// token that both computers already share.
/// </summary>
public sealed class PeerLink : IDisposable
{
    public const int Port = 24990;
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(45) };
    private static readonly HttpClient ScaleHttp = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(3) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly DeskflowManager _deskflow;
    private HttpListener? _listener;
    private volatile bool _stopping;

    public string ListenError { get; private set; } = string.Empty;
    public bool Listening => _listener?.IsListening == true;

    public PeerLink(DeskflowManager deskflow) => _deskflow = deskflow;

    private static string LegacyToken()
    {
        try { return File.Exists(DeskflowPeer.TokenFile) ? File.ReadAllText(DeskflowPeer.TokenFile).Trim() : string.Empty; }
        catch { return string.Empty; }
    }

    private static bool AuthorizeRequest(string supplied)
    {
        var legacy = LegacyToken();
        if (Hub.Current?.Trust is { } trust) return trust.VerifyPeerLinkToken(supplied, legacy);
        return legacy.Length > 0 && CryptographicEquals(legacy, supplied);
    }

    private static List<string> OutgoingTokens()
    {
        var legacy = LegacyToken();
        if (Hub.Current?.Trust is { } trust) return trust.OutgoingPeerLinkTokens(legacy);
        return legacy.Length > 0 ? [legacy] : [];
    }

    // ------------------------------------------------------------------ server

    public void Start()
    {
        if (_listener != null) return;
        if (Hub.Current?.Trust == null && LegacyToken().Length == 0)
        {
            ListenError = "尚未初始化统一信任库或共享令牌，不接受对端联动请求";
            Log.Warn("Hub 联动: " + ListenError);
            return;
        }
        try
        {
            if (OperatingSystem.IsWindows()) EnsureFirewallRule();
            var listener = new HttpListener();
            // Windows: the "+" wildcard needs administrator rights (the hub runs elevated); Linux: the managed listener binds all addresses
            listener.Prefixes.Add(OperatingSystem.IsWindows() ? $"http://+:{Port}/" : $"http://*:{Port}/");
            listener.Start();
            _listener = listener;
            ListenError = string.Empty;
            new Thread(AcceptLoop) { IsBackground = true, Name = "PeerLink" }.Start();
            Log.Info($"Deskflow 联动: 监听端口 {Port}");
        }
        catch (Exception ex)
        {
            ListenError = $"无法监听端口 {Port}: {ex.Message}";
            Log.Warn("Deskflow 联动: " + ListenError);
        }
    }

    private static void EnsureFirewallRule()
    {
        const string name = "Moonlight Hub 键鼠联动";
        var (code, _) = ProcessUtil.Run("netsh.exe", $"advfirewall firewall show rule name=\"{name}\"", 15000);
        if (code == 0) return;
        var (addCode, output) = ProcessUtil.Run("netsh.exe", $"advfirewall firewall add rule name=\"{name}\" dir=in action=allow protocol=TCP localport={Port} profile=any", 15000);
        Log.Info($"Deskflow 联动: 添加防火墙规则 {(addCode == 0 ? "ok" : output.Trim())}");
    }

    private void AcceptLoop()
    {
        while (!_stopping && _listener is { IsListening: true } listener)
        {
            HttpListenerContext context;
            try { context = listener.GetContext(); }
            catch { if (_stopping) return; Thread.Sleep(500); continue; }
            _ = Task.Run(() => Handle(context));
        }
    }

    private async Task Handle(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            var path = request.Url?.AbsolutePath ?? "/";
            // 统一牵手端点通过一次性 6 位牵手码 + PBKDF2/HMAC/AES-GCM 保护，无需预先持有 Bearer 令牌
            if (request.HttpMethod == "POST" && (path == "/api/hub/handshake/hello" || path == "/api/hub/handshake/confirm"))
            {
                var handshake = Hub.Current?.Handshake;
                if (handshake == null)
                {
                    await Reply(response, 503, new { ok = false, message = "Hub 尚未就绪" }).ConfigureAwait(false);
                    return;
                }
                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                var bodyText = await reader.ReadToEndAsync().ConfigureAwait(false);
                if (path == "/api/hub/handshake/hello")
                {
                    var helloReq = JsonSerializer.Deserialize<HandshakeHelloRequest>(bodyText, Json)
                                   ?? throw new InvalidDataException("牵手请求为空");
                    var helloResp = handshake.HandleHello(helloReq);
                    await Reply(response, helloResp.Ok ? 200 : 409, helloResp).ConfigureAwait(false);
                    return;
                }
                var confirmReq = JsonSerializer.Deserialize<HandshakeConfirmRequest>(bodyText, Json)
                                 ?? throw new InvalidDataException("确认请求为空");
                var remoteIp = request.RemoteEndPoint?.Address is { } addr
                    ? (addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr).ToString()
                    : string.Empty;
                var confirmResp = handshake.HandleConfirm(confirmReq, remoteIp);
                if (confirmResp.Ok && !string.IsNullOrWhiteSpace(remoteIp) && DeskflowPeer.IsValidHost(remoteIp))
                {
                    // 牵手成功后自动记住对端地址，让键鼠与布局联动即刻可用
                    _deskflow.UpdateSettings(s => s.RemoteHost = remoteIp);
                    Hub.Current?.OnPeerHandshaked(remoteIp, confirmReq.DisplayName);
                }
                await Reply(response, confirmResp.Ok ? 200 : 403, confirmResp).ConfigureAwait(false);
                return;
            }

            var supplied = (request.Headers["Authorization"] ?? string.Empty).Replace("Bearer ", string.Empty).Trim();
            if (!AuthorizeRequest(supplied))
            {
                await Reply(response, 401, new { error = "unauthorized" }).ConfigureAwait(false);
                return;
            }
            if (request.HttpMethod == "GET" && path == "/api/hub/status")
            {
                await Reply(response, 200, StatusPayload()).ConfigureAwait(false);
                return;
            }
            // 本机 CLI 触发 6 位牵手会话或主动加入对端（仅允许 127.0.0.1 已认证请求）
            if (request.HttpMethod == "POST" && (path == "/api/hub/handshake/start" || path == "/api/hub/handshake/join"))
            {
                var fromLoopback = request.RemoteEndPoint?.Address is { } from && IPAddress.IsLoopback(from);
                var hub = Hub.Current;
                if (!fromLoopback || hub == null)
                {
                    await Reply(response, 403, new { ok = false, message = "仅允许本机管理请求" }).ConfigureAwait(false);
                    return;
                }
                if (path == "/api/hub/handshake/start")
                {
                    var session = hub.Handshake.StartSession();
                    var ip = Hub.GetHostAddresses().FirstOrDefault().Address ?? "127.0.0.1";
                    await Reply(response, 200, new
                    {
                        ok = true,
                        sessionId = session.SessionId,
                        code = session.Code,
                        formattedCode = session.FormattedCode,
                        invite = HandshakeService.FormatInvite(ip, session.Code),
                        expiresUtc = session.ExpiresUtc
                    }).ConfigureAwait(false);
                    return;
                }
                using var joinReader = new StreamReader(request.InputStream, Encoding.UTF8);
                var joinBody = JsonNode.Parse(await joinReader.ReadToEndAsync().ConfigureAwait(false)) as JsonObject;
                var targetHost = joinBody?["host"]?.GetValue<string>() ?? string.Empty;
                var targetCode = joinBody?["code"]?.GetValue<string>() ?? string.Empty;
                var (joinOk, joinMsg, peer) = await hub.Handshake.JoinPeerAsync(targetHost, targetCode).ConfigureAwait(false);
                if (joinOk)
                {
                    _deskflow.UpdateSettings(s => s.RemoteHost = targetHost.Trim());
                    hub.OnPeerHandshaked(targetHost.Trim(), peer?.Name ?? targetHost.Trim());
                }
                await Reply(response, joinOk ? 200 : 400, new
                {
                    ok = joinOk,
                    message = joinMsg,
                    keyFingerprint = hub.Trust.KeyFingerprint,
                    peerName = peer?.Name ?? string.Empty
                }).ConfigureAwait(false);
                return;
            }
            if (OperatingSystem.IsWindows() && path is "/api/hub/display-layout" or "/api/hub/displays")
            {
                var hub = Hub.Current ?? throw new InvalidOperationException("Hub is starting");
                if (request.HttpMethod == "GET")
                {
                    if (path == "/api/hub/displays") await Reply(response, 200, SharedDisplayLayout.LocalMonitors(hub)).ConfigureAwait(false);
                    else if (hub.Deskflow.Settings.Role == DeskflowRole.Server)
                        await Reply(response, 200, await SharedDisplayLayout.SnapshotAsync(hub).ConfigureAwait(false)).ConfigureAwait(false);
                    else await Reply(response, 409, new { error = "Shared layout is owned by the Deskflow server" }).ConfigureAwait(false);
                    return;
                }
                if (request.HttpMethod == "POST")
                {
                    using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                    var text = await reader.ReadToEndAsync().ConfigureAwait(false);
                    if (path == "/api/hub/displays")
                    {
                        var positions = JsonSerializer.Deserialize<List<MonitorPlacement>>(text, Json) ?? throw new InvalidDataException("Positions missing");
                        await Reply(response, 200, await SharedDisplayLayout.ApplyLocalAsync(hub, positions).ConfigureAwait(false)).ConfigureAwait(false);
                    }
                    else
                    {
                        if (hub.Deskflow.Settings.Role != DeskflowRole.Server) { await Reply(response, 409, new { error = "Only the Deskflow server can commit layouts" }).ConfigureAwait(false); return; }
                        var draft = JsonSerializer.Deserialize<SharedDisplayDocument>(text, Json) ?? throw new InvalidDataException("Layout missing");
                        await Reply(response, 200, await SharedDisplayLayout.ApplyAsync(hub, draft).ConfigureAwait(false)).ConfigureAwait(false);
                    }
                    return;
                }
            }
            if (request.HttpMethod == "POST" && path == "/api/hub/scale" && OperatingSystem.IsWindows())
            {
                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                var body = JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false)) as JsonObject;
                if (body?["slot"]?.GetValue<int>() is not { } slot || body?["percent"]?.GetValue<int>() is not { } percent)
                { await Reply(response, 400, new { error = "slot and percent are required" }).ConfigureAwait(false); return; }
                var hub = Hub.Current;
                if (hub == null) { await Reply(response, 503, new { error = "Hub is starting" }).ConfigureAwait(false); return; }
                var (ok, message) = await hub.Engine.SetVirtualContentScaleAsync(slot, percent).ConfigureAwait(false);
                await Reply(response, ok ? 200 : 400, new { ok, message }).ConfigureAwait(false);
                return;
            }
            if (request.HttpMethod == "GET" && path == "/api/hub/shares")
            {
                var shares = OperatingSystem.IsWindows() && Hub.Current?.FileClipboard is { } fc
                    ? fc.GetLocalShares(forceRefresh: true)
                    : Array.Empty<SharedFolderInfo>();
                await Reply(response, 200, shares).ConfigureAwait(false);
                return;
            }
            if (request.HttpMethod == "POST" && path == "/api/hub/clipboard")
            {
                var hub = Hub.Current;
                if (hub == null) { await Reply(response, 503, new { ok = false, message = "Hub 正在启动" }).ConfigureAwait(false); return; }
                var kind = request.Headers["X-MHub-Clipboard-Kind"] ?? "text";
                using var ms = new MemoryStream();
                await request.InputStream.CopyToAsync(ms).ConfigureAwait(false);
                if (ms.Length is 0 or > KvmSecureChannel.MaxPayloadBytes)
                {
                    await Reply(response, 400, new { ok = false, message = "剪贴板载荷大小无效" }).ConfigureAwait(false);
                    return;
                }
                var (ok, message) = await hub.Input.Native.ApplyExternalClipboardAsync(kind, ms.ToArray()).ConfigureAwait(false);
                await Reply(response, ok ? 200 : 409, new { ok, message }).ConfigureAwait(false);
                return;
            }
            if (request.HttpMethod == "POST" && path == "/api/hub/file-clipboard")
            {
                if (!OperatingSystem.IsWindows() || Hub.Current?.FileClipboard is not { } bridge)
                {
                    await Reply(response, 409, new { ok = false, message = "本机 Hub 没有运行文件快传" }).ConfigureAwait(false);
                    return;
                }
                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                var payload = JsonSerializer.Deserialize<FileClipboardPayload>(await reader.ReadToEndAsync().ConfigureAwait(false), Json)
                              ?? throw new InvalidDataException("File list missing");
                var source = request.RemoteEndPoint?.Address is { } a ? (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a) : IPAddress.None;
                var (ok, message) = await bridge.ApplyRemoteAsync(source, payload).ConfigureAwait(false);
                await Reply(response, ok ? 200 : 409, new { ok, message }).ConfigureAwait(false);
                return;
            }
            if (request.HttpMethod == "POST" && path == "/api/hub/role")
            {
                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                var body = JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false)) as JsonObject ?? new JsonObject();
                var role = ParseRoleName(body["role"]?.GetValue<string>());
                if (role == null)
                {
                    await Reply(response, 400, new { error = "role must be server, client or off" }).ConfigureAwait(false);
                    return;
                }
                // a client connects to the hub that asked, unless it named another server
                var host = body["remoteHost"]?.GetValue<string>();
                var caller = body["caller"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(host)) host = request.RemoteEndPoint?.Address is { } a ? (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString() : null;
                // requests from the other hub never cascade back; the local command line may ask this hub to switch both computers
                var fromHere = request.RemoteEndPoint?.Address is { } from && IPAddress.IsLoopback(from);
                if (role.Value == DeskflowRole.Off)
                {
                    var source = fromHere ? "本机 CLI/API (127.0.0.1)" : $"远程接口 ({request.RemoteEndPoint?.Address})";
                    var guard = _deskflow.EvaluateExternalStop("/api/hub/role (off)", source, caller);
                    if (!guard.Allowed)
                    {
                        await Reply(response, 403, new { ok = false, blocked = true, error = guard.WarningMessage, message = guard.WarningMessage, status = StatusPayload() }).ConfigureAwait(false);
                        return;
                    }
                }
                Log.Info($"Hub 联动: {request.RemoteEndPoint?.Address} 请求本机切换为{DeskflowManager.RoleName(role.Value)}" + (role == DeskflowRole.Client ? $"（服务端 {host}）" : string.Empty));
                var cascade = fromHere && body["cascade"]?.GetValue<bool>() == true;
                if (fromHere && role == DeskflowRole.Client && string.IsNullOrWhiteSpace(body["remoteHost"]?.GetValue<string>())) host = null;
                var (ok, message) = Hub.Current?.Input is { } input
                    ? await input.SetRoleAsync(role.Value, role == DeskflowRole.Client ? host : null, cascade).ConfigureAwait(false)
                    : await _deskflow.SetRoleAsync(role.Value, role == DeskflowRole.Client ? host : null, cascade).ConfigureAwait(false);
                await Reply(response, ok ? 200 : 500, new { ok, message, status = StatusPayload() }).ConfigureAwait(false);
                return;
            }
            await Reply(response, 404, new { error = "not found" }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { await Reply(response, 500, new { error = ex.Message }).ConfigureAwait(false); } catch { }
        }
    }

    private static readonly object StatusMonitorCacheGate = new();
    private static List<SharedMonitor>? _cachedStatusMonitors;
    private static long _cachedStatusMonitorsTicks;

    /// <summary>显示器拓扑变动时刷新 /api/hub/status 中的本机显示器列表缓存。</summary>
    public static void InvalidateMonitorCache() => Interlocked.Exchange(ref _cachedStatusMonitorsTicks, 0);

    private static List<SharedMonitor>? CachedLocalMonitors(Hub? hub)
    {
        if (!OperatingSystem.IsWindows() || hub == null) return null;
        var now = DateTime.UtcNow.Ticks;
        var cachedAt = Interlocked.Read(ref _cachedStatusMonitorsTicks);
        if (cachedAt > 0 && now - cachedAt < TimeSpan.FromSeconds(5).Ticks)
        {
            lock (StatusMonitorCacheGate)
                if (_cachedStatusMonitors != null) return _cachedStatusMonitors;
        }
        var fresh = SharedDisplayLayout.LocalMonitors(hub);
        lock (StatusMonitorCacheGate) _cachedStatusMonitors = fresh;
        Interlocked.Exchange(ref _cachedStatusMonitorsTicks, now);
        return fresh;
    }

    private object StatusPayload()
    {
        var hub = Hub.Current;
        var st = _deskflow.Status;
        var role = hub?.Input?.EffectiveRole ?? _deskflow.Settings.Role;
        var running = hub?.Input?.EffectiveRunningRole ?? st.RunningRole;
        var peers = hub?.Input?.EffectivePeers ?? st.Peers;
        return new
        {
            screen = _deskflow.LocalScreenName,
            os = OperatingSystem.IsWindows() ? "Windows" : "Linux",
            version = typeof(PeerLink).Assembly.GetName().Version?.ToString(3) ?? "?",
            displayBusy = hub?.Engine.IsBusy == true,
            role = role.ToString().ToLowerInvariant(),
            running = running.ToString().ToLowerInvariant(),
            peers,
            // 使用光标当前所在屏幕的真实 DPI，不能把整台对端都当作其主屏。
            dpiScale = PointerSpeedManager.CurrentCursorScale() is > 0 and var cursorScale ? cursorScale : PointerSpeedManager.PrimaryScale(),
            // the Deskflow screen of this computer is its whole desktop; a dual-boot machine has a different one per
            // system, so the other hub draws this screen from what is reported here rather than from a stored layout
            desktopWidth = PointerSpeedManager.DesktopSize().Width,
            desktopHeight = PointerSpeedManager.DesktopSize().Height,
            monitors = CachedLocalMonitors(hub),
            // this hub takes copied files as SMB paths (POST /api/hub/file-clipboard)
            fileClipboard = OperatingSystem.IsWindows() && hub?.FileClipboard != null && _deskflow.Settings.SmbFileClipboard,
            protectCore = _deskflow.Settings.ProtectCoreFromExternalStop,
            nodeId = hub?.Trust.NodeId ?? string.Empty,
            keyFingerprint = hub?.Trust.KeyFingerprint ?? string.Empty,
            kvmEngine = hub?.Input?.ActiveEngineMode.ToString().ToLowerInvariant() ?? "native",
            kvmPort = NativeKvmEngine.DefaultPort,
            virtualBackend = hub?.VirtualDisplays?.ActiveBackendName ?? string.Empty,
        };
    }

    private static bool CryptographicEquals(string a, string b) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static async Task Reply(HttpListenerResponse response, int status, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    public static DeskflowRole? ParseRoleName(string? role) => role?.Trim().ToLowerInvariant() switch
    {
        "server" => DeskflowRole.Server,
        "client" => DeskflowRole.Client,
        "off" => DeskflowRole.Off,
        _ => null
    };

    // ------------------------------------------------------------------ client

    private static HttpRequestMessage Request(HttpMethod method, string host, string path, object? body, string token)
    {
        var message = new HttpRequestMessage(method, $"http://{host}:{Port}{path}");
        if (!string.IsNullOrEmpty(token)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) message.Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
        return message;
    }

    /// <summary>依次使用统一密钥与兼容旧令牌发送联动请求，保证升级过渡期间无感互通。</summary>
    /// <param name="client">HTTP 客户端实例。</param>
    /// <param name="method">HTTP 方法。</param>
    /// <param name="host">对端主机地址。</param>
    /// <param name="path">接口路径。</param>
    /// <param name="body">可选 JSON 请求体。</param>
    /// <param name="ct">取消令牌。</param>
    private static async Task<HttpResponseMessage> SendAuthorizedAsync(
        HttpClient client, HttpMethod method, string host, string path, object? body, CancellationToken ct)
    {
        var tokens = OutgoingTokens();
        if (tokens.Count == 0) tokens.Add(string.Empty);
        HttpResponseMessage? last = null;
        for (var i = 0; i < tokens.Count; i++)
        {
            last?.Dispose();
            using var req = Request(method, host, path, body, tokens[i]);
            last = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (last.StatusCode != HttpStatusCode.Unauthorized || i == tokens.Count - 1) return last;
        }
        return last!;
    }

    public static async Task<PeerHubInfo?> GetStatusAsync(string host, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        using var response = await SendAuthorizedAsync(Http, HttpMethod.Get, host, "/api/hub/status", null, cts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"对端 Hub 返回 {(int)response.StatusCode}");
        var info = ParseInfo(JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)) as JsonObject);
        if (info != null) Hub.Current?.Trust.TouchPeerByHost(host, info.KeyFingerprint);
        return info;
    }

    /// <summary>查询对端电脑当前发布的 SMB 共享文件夹列表。</summary>
    /// <param name="host">对端电脑 IP。</param>
    /// <param name="timeout">超时时间。</param>
    public static async Task<List<SharedFolderInfo>> GetPeerSharesAsync(string host, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        using var response = await SendAuthorizedAsync(Http, HttpMethod.Get, host, "/api/hub/shares", null, cts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return [];
        var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<List<SharedFolderInfo>>(text, Json) ?? [];
    }

    /// <summary>通过独立通道向对端发送原生剪贴板数据（文本或无损 PNG），避免阻塞高频鼠标/键盘通道。</summary>
    /// <param name="host">对端 Hub IP。</param>
    /// <param name="kind">数据类型（text 或 image）。</param>
    /// <param name="data">原始字节。</param>
    public static async Task<(bool Ok, string Message)> SendClipboardAsync(string host, string kind, byte[] data)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var tokens = OutgoingTokens();
            if (tokens.Count == 0) tokens.Add(string.Empty);
            HttpResponseMessage? last = null;
            for (var i = 0; i < tokens.Count; i++)
            {
                last?.Dispose();
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{host}:{Port}/api/hub/clipboard");
                if (!string.IsNullOrEmpty(tokens[i])) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens[i]);
                req.Headers.Add("X-MHub-Clipboard-Kind", kind);
                req.Content = new ByteArrayContent(data);
                last = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (last.StatusCode != HttpStatusCode.Unauthorized || i == tokens.Count - 1) break;
            }
            using (last)
            {
                if (last == null) return (false, "发送失败");
                var node = JsonNode.Parse(await last.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)) as JsonObject;
                var msg = node?["message"]?.GetValue<string>() ?? ((int)last.StatusCode).ToString();
                return (last.IsSuccessStatusCode && node?["ok"]?.GetValue<bool>() == true, msg);
            }
        }
        catch (Exception ex)
        {
            return (false, ex.GetBaseException().Message);
        }
    }

    /// <summary>Hands the files copied here to the other hub, which puts their SMB paths on its clipboard.</summary>
    /// <param name="host">对端 Hub 地址</param>
    /// <param name="payload">复制的文件及其所在的本机共享</param>
    public static async Task<(bool Ok, string Message)> SendFileClipboardAsync(string host, FileClipboardPayload payload)
    {
        try
        {
            // the other hub first checks that it can open our shares (up to 8 s per unreachable share)
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = await SendAuthorizedAsync(Http, HttpMethod.Post, host, "/api/hub/file-clipboard", payload, cts.Token).ConfigureAwait(false);
            var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)) as JsonObject;
            var message = node?["message"]?.GetValue<string>() ?? node?["error"]?.GetValue<string>() ?? ((int)response.StatusCode).ToString();
            return (response.IsSuccessStatusCode && node?["ok"]?.GetValue<bool>() == true, message);
        }
        catch (Exception ex)
        {
            return (false, $"{host}:{Port} 没有响应（{ex.GetBaseException().Message}）");
        }
    }

    /// <summary>Asks the other hub to take a role; returns its answer (it only replies once its core is up).</summary>
    /// <param name="host">目标 Hub 主机地址。</param>
    /// <param name="role">期望切换的 Deskflow 角色。</param>
    /// <param name="remoteHost">客户端模式要连接的服务端地址。</param>
    /// <param name="cascade">是否联动切换对端角色。</param>
    /// <param name="caller">可选的本机调用方进程链路描述，用于审计告警。</param>
    public static async Task<(bool Ok, string Message)> RequestRoleAsync(string host, DeskflowRole role, string? remoteHost = null, bool cascade = false, string? caller = null)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(cascade ? 90 : 40));
            using var response = await SendAuthorizedAsync(Http, HttpMethod.Post, host, "/api/hub/role",
                new { role = role.ToString().ToLowerInvariant(), remoteHost, cascade, caller }, cts.Token).ConfigureAwait(false);
            var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)) as JsonObject;
            var message = node?["message"]?.GetValue<string>() ?? node?["error"]?.GetValue<string>() ?? ((int)response.StatusCode).ToString();
            return (response.IsSuccessStatusCode && node?["ok"]?.GetValue<bool>() == true, message);
        }
        catch (Exception ex)
        {
            return (false, "对端 Hub 无法连接: " + ex.GetBaseException().Message);
        }
    }

    /// <param name="host">运行 Hub 的主机地址。</param>
    /// <param name="slot">虚拟屏槽位，从零开始。</param>
    /// <param name="percent">额外画面大小百分比。</param>
    public static async Task<(bool Ok, string Message)> RequestContentScaleAsync(string host, int slot, int percent)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var response = await SendAuthorizedAsync(Http, HttpMethod.Post, host, "/api/hub/scale", new { slot, percent }, timeout.Token).ConfigureAwait(false);
            var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            return (response.IsSuccessStatusCode, node?["message"]?.GetValue<string>() ?? node?["error"]?.GetValue<string>() ?? "操作失败");
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message); }
    }

    /// <param name="host">共享布局服务端地址。</param>
    public static Task<SharedDisplayDocument> GetSharedDisplaysAsync(string host)
        => DisplayRequestAsync<SharedDisplayDocument>(host, "/api/hub/display-layout", null);

    /// <param name="host">显示器所属电脑的地址。</param>
    /// <param name="positions">期望的显示器位置。</param>
    public static Task<List<SharedMonitor>> ApplyMonitorPositionsAsync(string host, IReadOnlyList<MonitorPlacement> positions)
        => DisplayRequestAsync<List<SharedMonitor>>(host, "/api/hub/displays", positions);

    /// <param name="host">统一提交布局的服务端地址。</param>
    /// <param name="layout">界面生成的布局草稿。</param>
    public static Task<SharedDisplayDocument> ApplySharedDisplaysAsync(string host, SharedDisplayDocument layout)
        => DisplayRequestAsync<SharedDisplayDocument>(host, "/api/hub/display-layout", layout);

    /// <param name="host">这块虚拟屏所属电脑的 Hub 地址。</param>
    /// <param name="slot">虚拟屏槽位，从零开始。</param>
    /// <param name="percent">该虚拟屏真实的 Windows DPI 百分比。</param>
    public static async Task<string> SetContentScaleAsync(string host, int slot, int percent)
    {
        using var response = await SendAuthorizedAsync(ScaleHttp, HttpMethod.Post, host, "/api/hub/scale", new { slot, percent }, CancellationToken.None).ConfigureAwait(false);
        var result = JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        var message = result?["message"]?.ToString() ?? result?["error"]?.ToString() ?? "调整失败";
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(message);
        return message;
    }

    private static async Task<T> DisplayRequestAsync<T>(string host, string path, object? body)
    {
        using var response = await SendAuthorizedAsync(Http, body == null ? HttpMethod.Get : HttpMethod.Post, host, path, body, CancellationToken.None).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(JsonNode.Parse(text)?["error"]?.ToString() ?? text);
        return JsonSerializer.Deserialize<T>(text, Json) ?? throw new InvalidDataException("Empty layout response");
    }

    private static PeerHubInfo? ParseInfo(JsonObject? o)
    {
        if (o == null) return null;
        return new PeerHubInfo(
            o["screen"]?.GetValue<string>() ?? "?",
            o["os"]?.GetValue<string>() ?? "?",
            o["version"]?.GetValue<string>() ?? "?",
            ParseRoleName(o["role"]?.GetValue<string>()) ?? DeskflowRole.Off,
            ParseRoleName(o["running"]?.GetValue<string>()) ?? DeskflowRole.Off,
            (o["peers"] as JsonArray)?.Select(p => p?.GetValue<string>() ?? string.Empty).Where(p => p.Length > 0).ToList() ?? new List<string>(),
            o["dpiScale"] is JsonValue scale && scale.TryGetValue<double>(out var dpi) ? dpi : 0,
            o["desktopWidth"] is JsonValue dw && dw.TryGetValue<int>(out var w) ? w : 0,
            o["desktopHeight"] is JsonValue dh && dh.TryGetValue<int>(out var h) ? h : 0,
            o["monitors"]?.Deserialize<List<SharedMonitor>>(Json), o["displayBusy"]?.GetValue<bool>() == true,
            o["fileClipboard"]?.GetValue<bool>() == true,
            o["protectCore"] is JsonValue pc && pc.TryGetValue<bool>(out var protect) ? protect : true,
            o["nodeId"]?.GetValue<string>() ?? string.Empty,
            o["keyFingerprint"]?.GetValue<string>() ?? string.Empty,
            o["kvmEngine"]?.GetValue<string>() ?? "legacy",
            o["kvmPort"] is JsonValue kp && kp.TryGetValue<int>(out var port) ? port : 0,
            o["virtualBackend"]?.GetValue<string>() ?? string.Empty);
    }

    public void Dispose()
    {
        _stopping = true;
        try { _listener?.Stop(); _listener?.Close(); } catch { }
        _listener = null;
    }
}
