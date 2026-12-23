using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MoonlightHub.Core;

/// <summary>主机端当前激活的一次性 6 位牵手会话。</summary>
public sealed class HandshakeSession
{
    public string SessionId { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public byte[] Salt { get; init; } = [];
    public DateTime CreatedUtc { get; init; }
    public DateTime ExpiresUtc { get; init; }
    public int FailedAttempts { get; set; }
    public bool Consumed { get; set; }

    public string FormattedCode => Code.Length == 6 ? $"{Code[..3]} {Code[3..]}" : Code;
    public TimeSpan Remaining(DateTime nowUtc) => ExpiresUtc > nowUtc ? ExpiresUtc - nowUtc : TimeSpan.Zero;
}

public sealed record HandshakeHelloRequest(string ClientNodeId, string DisplayName, string Os, string ClientNonceBase64);

public sealed record HandshakeHelloResponse(
    bool Ok, string Message, string SessionId, string HostNodeId, string HostName, string HostOs,
    string ServerNonceBase64, string SaltBase64);

public sealed record HandshakeConfirmRequest(
    string SessionId, string ClientNodeId, string DisplayName, string Os,
    string ClientNonceBase64, string ServerNonceBase64, string ClientProofBase64);

public sealed record HandshakeConfirmResponse(
    bool Ok, string Message, string HostNodeId, string HostName, string HostOs, string KeyFingerprint,
    string NonceBase64, string CiphertextBase64, string TagBase64, string ServerProofBase64);

/// <summary>统一视角下的已配对移动端 / 投屏设备摘要。</summary>
public sealed record UnifiedStreamingClient(string Name, string Uuid, List<int> ChannelIds);

/// <summary>
/// 统一牵手服务：用 6 位一次性数字码完成两台电脑的双向认证与主密钥交换（PBKDF2-SHA256 + HMAC-SHA256 + AES-256-GCM），
/// 一次牵手同时打通联动接口、原生键鼠共享、剪贴板/文件同步与共享桌面布局；同时提供跨串流通道的投屏客户端信任同步。
/// </summary>
public sealed class HandshakeService
{
    private const int Pbkdf2Iterations = 100_000;
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    private static readonly Regex InvitePattern = new(@"^(?:mhub://)?(?<host>[A-Za-z0-9._-]+):(?<code>\d{6})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly HubTrustStore _trust;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private HandshakeSession? _active;
    private byte[] _lastServerNonce = [];

    public event Action? SessionChanged;

    /// <param name="trust">统一密钥与信任库。</param>
    /// <param name="clock">时钟源，测试时可注入模拟时间。</param>
    public HandshakeService(HubTrustStore trust, TimeProvider? clock = null)
    {
        _trust = trust;
        _clock = clock ?? TimeProvider.System;
    }

    public HandshakeSession? ActiveSession
    {
        get
        {
            lock (_gate)
            {
                if (_active == null) return null;
                if (_active.Consumed || _clock.GetUtcNow().UtcDateTime >= _active.ExpiresUtc || _active.FailedAttempts >= MaxFailedAttempts)
                {
                    _active = null;
                    return null;
                }
                return _active;
            }
        }
    }

    /// <summary>开启一次有效期 5 分钟的 6 位数字牵手会话。</summary>
    /// <param name="ttl">可选有效期，默认 5 分钟。</param>
    public HandshakeSession StartSession(TimeSpan? ttl = null)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var session = new HandshakeSession
        {
            SessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
            Code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6"),
            Salt = RandomNumberGenerator.GetBytes(16),
            CreatedUtc = now,
            ExpiresUtc = now + (ttl ?? DefaultTtl)
        };
        lock (_gate)
        {
            _active = session;
            _lastServerNonce = [];
        }
        SessionChanged?.Invoke();
        return session;
    }

    /// <summary>主动取消当前牵手码。</summary>
    public void CancelSession()
    {
        lock (_gate)
        {
            _active = null;
            _lastServerNonce = [];
        }
        SessionChanged?.Invoke();
    }

    /// <summary>构造单行可复制的牵手口令（例如 mhub://10.10.7.33:482917）。</summary>
    /// <param name="host">主机局域网 IP。</param>
    /// <param name="code">6 位数字牵手码。</param>
    public static string FormatInvite(string host, string code) =>
        $"mhub://{host.Trim()}:{NormalizeCode(code)}";

    /// <summary>解析单行牵手口令或独立的 IP + 6 位数字码。</summary>
    /// <param name="input">用户粘贴的牵手口令（支持 mhub://IP:码 或 IP:码）。</param>
    /// <param name="host">解析出的主机地址。</param>
    /// <param name="code">解析出的 6 位数字码。</param>
    public static bool TryParseInvite(string input, out string host, out string code)
    {
        host = string.Empty;
        code = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var compact = Regex.Replace(input.Trim(), @"\s+", string.Empty);
        var m = InvitePattern.Match(compact);
        if (!m.Success) return false;
        host = m.Groups["host"].Value;
        code = m.Groups["code"].Value;
        return DeskflowPeer.IsValidHost(host) && code.Length == 6;
    }

    /// <param name="code">可能带空格或分隔符的 6 位数字码。</param>
    public static string NormalizeCode(string code) =>
        new((code ?? string.Empty).Where(char.IsDigit).ToArray());

    // ------------------------------------------------------------------ 主机端（响应牵手）

    /// <summary>第一步：验证会话有效性并返回随机挑战盐，不暴露任何密钥。</summary>
    /// <param name="request">发起方节点身份与客户端随机数。</param>
    public HandshakeHelloResponse HandleHello(HandshakeHelloRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ClientNodeId) || !TryDecodeNonce(request.ClientNonceBase64, out _))
            return new(false, "牵手请求参数无效", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

        lock (_gate)
        {
            var session = ActiveSessionLocked();
            if (session == null)
                return new(false, "对方未开启牵手或牵手码已过期，请先在对方点击「生成牵手码」", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

            _lastServerNonce = RandomNumberGenerator.GetBytes(16);
            return new(
                true,
                "ok",
                session.SessionId,
                _trust.NodeId,
                _trust.DisplayName,
                CurrentOsName(),
                Convert.ToBase64String(_lastServerNonce),
                Convert.ToBase64String(session.Salt));
        }
    }

    /// <summary>第二步：校验牵手码证明并用临时会话密钥加密下发集群主密钥。</summary>
    /// <param name="request">发起方的 HMAC 证明请求。</param>
    /// <param name="remoteHost">发起方在网络上呈现的 IP 地址。</param>
    public HandshakeConfirmResponse HandleConfirm(HandshakeConfirmRequest request, string remoteHost)
    {
        if (!TryDecodeNonce(request.ClientNonceBase64, out var clientNonce) ||
            !TryDecodeNonce(request.ServerNonceBase64, out var serverNonce))
            return FailConfirm("随机数格式错误");

        byte[] clientProof;
        try { clientProof = Convert.FromBase64String(request.ClientProofBase64); }
        catch { return FailConfirm("认证证明格式错误"); }

        HandshakeSession session;
        lock (_gate)
        {
            var active = ActiveSessionLocked();
            if (active == null || !string.Equals(active.SessionId, request.SessionId, StringComparison.Ordinal))
                return FailConfirm("牵手会话已失效或已过期");
            if (_lastServerNonce.Length != 16 || !CryptographicOperations.FixedTimeEquals(_lastServerNonce, serverNonce))
                return FailConfirm("挑战随机数不匹配，请重试");

            var handshakeKey = DeriveHandshakeKey(active.Code, active.Salt, serverNonce, clientNonce);
            var expectedClientProof = ComputeClientProof(handshakeKey, active.SessionId, _trust.NodeId, request.ClientNodeId, serverNonce, clientNonce);
            if (!CryptographicOperations.FixedTimeEquals(expectedClientProof, clientProof))
            {
                active.FailedAttempts++;
                if (active.FailedAttempts >= MaxFailedAttempts) _active = null;
                SessionChanged?.Invoke();
                return FailConfirm(active.FailedAttempts >= MaxFailedAttempts
                    ? "牵手码连续错误过多，会话已自动锁定，请重新生成牵手码"
                    : $"牵手码不正确（还可重试 {MaxFailedAttempts - active.FailedAttempts} 次）");
            }

            session = active;
            session.Consumed = true;
            _active = null;
            _lastServerNonce = [];

            var masterKey = _trust.ExportMasterKey();
            var gcmNonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[masterKey.Length];
            var tag = new byte[16];
            var aad = Encoding.UTF8.GetBytes($"{session.SessionId}|{_trust.NodeId}|{request.ClientNodeId}");
            using (var aes = new AesGcm(handshakeKey, 16))
            {
                aes.Encrypt(gcmNonce, masterKey, ciphertext, tag, aad);
            }
            var serverProof = ComputeServerProof(handshakeKey, session.SessionId, _trust.NodeId, request.ClientNodeId, clientProof);
            var fingerprint = _trust.KeyFingerprint;

            _trust.UpsertPeer(new TrustedPeer
            {
                NodeId = request.ClientNodeId,
                Name = string.IsNullOrWhiteSpace(request.DisplayName) ? remoteHost : request.DisplayName.Trim(),
                Host = remoteHost,
                Os = string.IsNullOrWhiteSpace(request.Os) ? "Unknown" : request.Os.Trim(),
                KeyFingerprint = fingerprint,
                PairedUtc = _clock.GetUtcNow().UtcDateTime,
                LastSeenUtc = _clock.GetUtcNow().UtcDateTime
            });

            SessionChanged?.Invoke();
            return new(
                true,
                "牵手成功",
                _trust.NodeId,
                _trust.DisplayName,
                CurrentOsName(),
                fingerprint,
                Convert.ToBase64String(gcmNonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag),
                Convert.ToBase64String(serverProof));
        }
    }

    // ------------------------------------------------------------------ 发起端（加入牵手）

    /// <summary>纯内存构造第二步认证请求与临时对称密钥，供客户端与单元测试共用。</summary>
    /// <param name="hello">主机端第一步返回的挑战。</param>
    /// <param name="code">用户输入的 6 位牵手码。</param>
    /// <param name="clientNonce">发起端生成的 16 字节随机数。</param>
    public (HandshakeConfirmRequest Request, byte[] HandshakeKey, byte[] ClientProof) BuildConfirm(
        HandshakeHelloResponse hello, string code, byte[] clientNonce)
    {
        var digits = NormalizeCode(code);
        if (digits.Length != 6) throw new ArgumentException("牵手码必须是 6 位数字", nameof(code));
        var salt = Convert.FromBase64String(hello.SaltBase64);
        var serverNonce = Convert.FromBase64String(hello.ServerNonceBase64);
        var handshakeKey = DeriveHandshakeKey(digits, salt, serverNonce, clientNonce);
        var clientProof = ComputeClientProof(handshakeKey, hello.SessionId, hello.HostNodeId, _trust.NodeId, serverNonce, clientNonce);
        var req = new HandshakeConfirmRequest(
            hello.SessionId,
            _trust.NodeId,
            _trust.DisplayName,
            CurrentOsName(),
            Convert.ToBase64String(clientNonce),
            hello.ServerNonceBase64,
            Convert.ToBase64String(clientProof));
        return (req, handshakeKey, clientProof);
    }

    /// <summary>验证主机端证明、解密集群主密钥并落盘到统一信任库。</summary>
    /// <param name="response">主机端第二步响应。</param>
    /// <param name="handshakeKey">临时派生密钥。</param>
    /// <param name="clientProof">发起端发送的证明。</param>
    /// <param name="sessionId">本次牵手会话 ID。</param>
    /// <param name="hostIp">主机地址。</param>
    public (bool Ok, string Message, TrustedPeer? Peer) CompleteJoin(
        HandshakeConfirmResponse response, byte[] handshakeKey, byte[] clientProof, string sessionId, string hostIp)
    {
        if (!response.Ok) return (false, response.Message, null);
        try
        {
            var expectedServerProof = ComputeServerProof(handshakeKey, sessionId, response.HostNodeId, _trust.NodeId, clientProof);
            var actualServerProof = Convert.FromBase64String(response.ServerProofBase64);
            if (!CryptographicOperations.FixedTimeEquals(expectedServerProof, actualServerProof))
                return (false, "服务端身份校验失败，已中止牵手", null);

            var nonce = Convert.FromBase64String(response.NonceBase64);
            var ciphertext = Convert.FromBase64String(response.CiphertextBase64);
            var tag = Convert.FromBase64String(response.TagBase64);
            var aad = Encoding.UTF8.GetBytes($"{sessionId}|{response.HostNodeId}|{_trust.NodeId}");
            var masterKey = new byte[ciphertext.Length];
            using (var aes = new AesGcm(handshakeKey, 16))
            {
                aes.Decrypt(nonce, ciphertext, tag, masterKey, aad);
            }
            if (masterKey.Length != 32) return (false, "解密出的共享密钥长度无效", null);

            _trust.AdoptClusterKey(masterKey);
            var peer = new TrustedPeer
            {
                NodeId = response.HostNodeId,
                Name = string.IsNullOrWhiteSpace(response.HostName) ? hostIp : response.HostName.Trim(),
                Host = hostIp.Trim(),
                Os = string.IsNullOrWhiteSpace(response.HostOs) ? "Unknown" : response.HostOs.Trim(),
                KeyFingerprint = _trust.KeyFingerprint,
                PairedUtc = _clock.GetUtcNow().UtcDateTime,
                LastSeenUtc = _clock.GetUtcNow().UtcDateTime
            };
            _trust.UpsertPeer(peer);
            return (true, $"已与 {peer.Name}（{peer.Host}）完成统一牵手，密钥指纹 {peer.KeyFingerprint}", peer);
        }
        catch (CryptographicException)
        {
            return (false, "密钥解密或完整性校验失败，请确认牵手码正确", null);
        }
        catch (Exception ex)
        {
            return (false, "完成牵手失败: " + ex.Message, null);
        }
    }

    /// <summary>向对端电脑发起 HTTP 牵手（走 PeerLink 24990 端口）。</summary>
    /// <param name="host">对端电脑 IP 地址。</param>
    /// <param name="code">对方界面显示的 6 位牵手码。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<(bool Ok, string Message, TrustedPeer? Peer)> JoinPeerAsync(string host, string code, CancellationToken ct = default)
    {
        host = host.Trim();
        var digits = NormalizeCode(code);
        if (!DeskflowPeer.IsValidHost(host)) return (false, "请输入有效的对端 IP 地址", null);
        if (digits.Length != 6) return (false, "牵手码必须是 6 位数字", null);

        try
        {
            var clientNonce = RandomNumberGenerator.GetBytes(16);
            var helloReq = new HandshakeHelloRequest(_trust.NodeId, _trust.DisplayName, CurrentOsName(), Convert.ToBase64String(clientNonce));
            var hello = await PostJsonAsync<HandshakeHelloResponse>($"http://{host}:{PeerLink.Port}/api/hub/handshake/hello", helloReq, ct).ConfigureAwait(false);
            if (hello == null || !hello.Ok)
                return (false, hello?.Message ?? "对端未响应牵手请求", null);

            var (confirmReq, handshakeKey, clientProof) = BuildConfirm(hello, digits, clientNonce);
            var confirm = await PostJsonAsync<HandshakeConfirmResponse>($"http://{host}:{PeerLink.Port}/api/hub/handshake/confirm", confirmReq, ct).ConfigureAwait(false);
            if (confirm == null) return (false, "对端确认牵手失败", null);
            return CompleteJoin(confirm, handshakeKey, clientProof, hello.SessionId, host);
        }
        catch (Exception ex)
        {
            return (false, $"连接 {host}:{PeerLink.Port} 失败: {ex.GetBaseException().Message}", null);
        }
    }

    // ------------------------------------------------------------------ 跨串流通道投屏设备信任同步

    /// <summary>
    /// 将所有 Sunshine 通道的已配对客户端证书合并到同一信任集合（保留每个通道各自的 uniqueid 与管理凭据），
    /// 避免同一台平板在多块副屏通道之间重复配对。
    /// </summary>
    /// <param name="statePaths">参与同步的各通道 sunshine_state.json 路径。</param>
    public static (int MergedDevices, int UpdatedFiles) SyncStreamingClientTrust(IReadOnlyList<string> statePaths)
    {
        var existingPaths = statePaths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (existingPaths.Count == 0) return (0, 0);

        var docs = new List<(string Path, JsonObject Root, JsonArray Devices)>();
        var merged = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in existingPaths)
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject doc) continue;
                var root = doc["root"] as JsonObject ?? new JsonObject();
                doc["root"] = root;
                var devices = root["named_devices"] as JsonArray ?? new JsonArray();
                root["named_devices"] = devices;
                foreach (var item in devices.OfType<JsonObject>())
                {
                    var uuid = item["uuid"]?.GetValue<string>() ?? string.Empty;
                    var cert = item["cert"]?.GetValue<string>() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(cert)) continue;
                    merged.TryAdd(uuid, (JsonObject)item.DeepClone());
                }
                docs.Add((path, doc, devices));
            }
            catch (Exception ex)
            {
                Log.Warn($"读取串流状态文件 {path} 失败: {ex.Message}");
            }
        }

        if (merged.Count == 0) return (0, 0);
        var updated = 0;
        var writeOpts = new JsonSerializerOptions { WriteIndented = true };
        foreach (var (path, doc, devices) in docs)
        {
            var present = devices.OfType<JsonObject>()
                .Select(o => o["uuid"]?.GetValue<string>() ?? string.Empty)
                .Where(u => u.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = false;
            foreach (var (uuid, device) in merged)
            {
                if (present.Contains(uuid)) continue;
                devices.Add(device.DeepClone());
                added = true;
            }
            if (!added) continue;
            var tmp = path + ".trust.tmp";
            File.WriteAllText(tmp, doc.ToJsonString(writeOpts), new UTF8Encoding(false));
            File.Move(tmp, path, true);
            updated++;
        }
        return (merged.Count, updated);
    }

    /// <summary>聚合各串流通道中的已配对投屏设备列表。</summary>
    /// <param name="channelStatePaths">通道编号与 sunshine_state.json 路径对。</param>
    public static List<UnifiedStreamingClient> ReadUnifiedStreamingClients(IEnumerable<(int ChannelId, string StatePath)> channelStatePaths)
    {
        var map = new Dictionary<string, UnifiedStreamingClient>(StringComparer.OrdinalIgnoreCase);
        foreach (var (channelId, path) in channelStatePaths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject doc) continue;
                if (doc["root"]?["named_devices"] is not JsonArray devices) continue;
                foreach (var item in devices.OfType<JsonObject>())
                {
                    var uuid = item["uuid"]?.GetValue<string>() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(uuid)) continue;
                    var name = item["name"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(name)) name = "(未命名设备)";
                    if (!map.TryGetValue(uuid, out var entry))
                    {
                        entry = new UnifiedStreamingClient(name, uuid, []);
                        map[uuid] = entry;
                    }
                    if (!entry.ChannelIds.Contains(channelId)) entry.ChannelIds.Add(channelId);
                }
            }
            catch { }
        }
        return map.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ------------------------------------------------------------------ internals

    private HandshakeSession? ActiveSessionLocked()
    {
        if (_active == null) return null;
        if (_active.Consumed || _clock.GetUtcNow().UtcDateTime >= _active.ExpiresUtc || _active.FailedAttempts >= MaxFailedAttempts)
        {
            _active = null;
            return null;
        }
        return _active;
    }

    private static byte[] DeriveHandshakeKey(string code, byte[] salt, byte[] serverNonce, byte[] clientNonce)
    {
        var combinedSalt = new byte[salt.Length + serverNonce.Length + clientNonce.Length];
        Buffer.BlockCopy(salt, 0, combinedSalt, 0, salt.Length);
        Buffer.BlockCopy(serverNonce, 0, combinedSalt, salt.Length, serverNonce.Length);
        Buffer.BlockCopy(clientNonce, 0, combinedSalt, salt.Length + serverNonce.Length, clientNonce.Length);
        return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(code), combinedSalt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
    }

    private static byte[] ComputeClientProof(byte[] key, string sessionId, string hostNodeId, string clientNodeId, byte[] serverNonce, byte[] clientNonce)
    {
        var data = Encoding.UTF8.GetBytes($"client-proof|{sessionId}|{hostNodeId}|{clientNodeId}|{Convert.ToBase64String(serverNonce)}|{Convert.ToBase64String(clientNonce)}");
        return HMACSHA256.HashData(key, data);
    }

    private static byte[] ComputeServerProof(byte[] key, string sessionId, string hostNodeId, string clientNodeId, byte[] clientProof)
    {
        var data = Encoding.UTF8.GetBytes($"server-proof|{sessionId}|{hostNodeId}|{clientNodeId}|{Convert.ToBase64String(clientProof)}");
        return HMACSHA256.HashData(key, data);
    }

    private static bool TryDecodeNonce(string base64, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(base64)) return false;
        try
        {
            bytes = Convert.FromBase64String(base64);
            return bytes.Length == 16;
        }
        catch { return false; }
    }

    private static HandshakeConfirmResponse FailConfirm(string message) =>
        new(false, message, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

    private static string CurrentOsName() => OperatingSystem.IsWindows() ? "Windows" : "Linux";

    private static async Task<T?> PostJsonAsync<T>(string url, object body, CancellationToken ct)
    {
        using var content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
        using var response = await Http.PostAsync(url, content, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(text, Json);
    }
}
