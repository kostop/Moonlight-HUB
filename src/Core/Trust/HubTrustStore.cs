using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MoonlightHub.Core;

/// <summary>本机在 Moonlight Hub 统一信任体系中的节点身份与主密钥元数据。</summary>
public sealed class HubIdentity
{
    public string NodeId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>32 字节主密钥（Windows 下经 DPAPI 保护存储，Linux 下为 Base64）。</summary>
    public string MasterKeyProtected { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>已通过统一牵手协议建立信任的对端电脑节点。</summary>
public sealed class TrustedPeer
{
    public string NodeId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string Os { get; set; } = string.Empty;
    public string KeyFingerprint { get; set; } = string.Empty;
    public List<string> Capabilities { get; set; } = ["kvm", "clipboard", "files", "layout", "control"];
    public DateTime PairedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;

    public TrustedPeer Clone() => new()
    {
        NodeId = NodeId,
        Name = Name,
        Host = Host,
        Os = Os,
        KeyFingerprint = KeyFingerprint,
        Capabilities = [.. Capabilities],
        PairedUtc = PairedUtc,
        LastSeenUtc = LastSeenUtc
    };
}

/// <summary>
/// 统一密钥与信任库（单一事实源）：由同一份 256 位主密钥经 HKDF-SHA256 派生出联动接口、
/// 原生键鼠共享认证、原生会话加密、剪贴板/文件互通以及内置串流管理凭据，彻底消除多套密钥并存。
/// </summary>
public sealed class HubTrustStore
{
    private const int MasterKeyBytes = 32;
    private static readonly byte[] HkdfSalt = "MoonlightHub-UnifiedTrust-v1"u8.ToArray();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class TrustDocument
    {
        public int Version { get; set; } = 1;
        public HubIdentity Identity { get; set; } = new();
        public List<TrustedPeer> Peers { get; set; } = [];
    }

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly bool _useDpapi;
    private TrustDocument _doc = new();
    private byte[] _masterKey = [];

    public static string DefaultFilePath => Path.Combine(Paths.DataDir, "trust.json");

    public event Action? Changed;

    /// <param name="filePath">信任库文件路径；测试时可传入临时路径，空值默认使用 Hub 数据目录。</param>
    /// <param name="useDpapi">是否在 Windows 上使用 DPAPI 保护主密钥；纯内存测试可设为 false。</param>
    public HubTrustStore(string? filePath = null, bool? useDpapi = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        _useDpapi = useDpapi ?? OperatingSystem.IsWindows();
        LoadOrInitialize();
    }

    public string NodeId { get { lock (_gate) return _doc.Identity.NodeId; } }
    public string DisplayName { get { lock (_gate) return _doc.Identity.DisplayName; } }
    public string KeyFingerprint { get { lock (_gate) return ComputeFingerprint(_masterKey); } }

    /// <summary>返回本机当前主密钥的只读副本（32 字节）。</summary>
    public byte[] ExportMasterKey()
    {
        lock (_gate) return _masterKey.ToArray();
    }

    /// <summary>当前所有已牵手对端节点的快照副本。</summary>
    public List<TrustedPeer> Peers
    {
        get { lock (_gate) return _doc.Peers.Select(p => p.Clone()).ToList(); }
    }

    /// <summary>由主密钥派生的 PeerLink HTTP Bearer 令牌（24990 端口统一鉴权）。</summary>
    public string PeerLinkToken => DeriveToken(ExportMasterKey(), "moonlight-hub/peerlink/v1");

    /// <summary>由主密钥派生的原生键鼠共享握手 MAC 密钥（32 字节）。</summary>
    public byte[] KvmAuthKey => DeriveSubKey(ExportMasterKey(), "moonlight-hub/kvm-auth/v1", 32);

    /// <summary>由主密钥派生的原生键鼠共享加密根密钥（32 字节）。</summary>
    public byte[] KvmCipherKey => DeriveSubKey(ExportMasterKey(), "moonlight-hub/kvm-cipher/v1", 32);

    /// <summary>由主密钥派生的内部 Sunshine Web 管理密码，所有串流通道自动共用同一套托管凭据。</summary>
    public string StreamingAdminPassword => DerivePassword(ExportMasterKey(), "moonlight-hub/streaming-admin/v1");

    /// <summary>计算 32 字节密钥的短指纹（例如 A3F8-19C2），用于界面与牵手核对。</summary>
    /// <param name="key">原始主密钥字节。</param>
    public static string ComputeFingerprint(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty) return "----";
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(key, hash);
        var hex = Convert.ToHexString(hash[..4]);
        return $"{hex[..4]}-{hex[4..8]}";
    }

    /// <summary>通过 HKDF-SHA256 从统一主密钥派生指定用途的子密钥。</summary>
    /// <param name="masterKey">32 字节主密钥。</param>
    /// <param name="purpose">域分离用途标签。</param>
    /// <param name="length">派生字节长度。</param>
    public static byte[] DeriveSubKey(ReadOnlySpan<byte> masterKey, string purpose, int length = 32)
    {
        var output = new byte[length];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, output, HkdfSalt, Encoding.UTF8.GetBytes(purpose));
        return output;
    }

    /// <param name="masterKey">32 字节主密钥。</param>
    /// <param name="purpose">域分离用途标签。</param>
    public static string DeriveToken(ReadOnlySpan<byte> masterKey, string purpose)
    {
        var bytes = DeriveSubKey(masterKey, purpose, 32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <param name="masterKey">32 字节主密钥。</param>
    /// <param name="purpose">域分离用途标签。</param>
    private static string DerivePassword(ReadOnlySpan<byte> masterKey, string purpose)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var bytes = DeriveSubKey(masterKey, purpose, 24);
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++) chars[i] = alphabet[bytes[i] % alphabet.Length];
        return new string(chars);
    }

    /// <summary>常时间校验入站 PeerLink 令牌（优先匹配统一密钥，可选兼容过渡期旧令牌）。</summary>
    /// <param name="supplied">请求头传入的 Bearer 令牌。</param>
    /// <param name="legacyToken">可选的旧版旁路共享令牌文件值。</param>
    public bool VerifyPeerLinkToken(string supplied, string? legacyToken = null)
    {
        if (string.IsNullOrWhiteSpace(supplied)) return false;
        if (FixedTimeEquals(PeerLinkToken, supplied)) return true;
        return !string.IsNullOrWhiteSpace(legacyToken) && FixedTimeEquals(legacyToken.Trim(), supplied);
    }

    /// <summary>返回出站请求应依次尝试的令牌列表（统一密钥优先，兼容未升级旧对端）。</summary>
    /// <param name="legacyToken">可选的旧版旁路共享令牌。</param>
    public List<string> OutgoingPeerLinkTokens(string? legacyToken = null)
    {
        var list = new List<string> { PeerLinkToken };
        if (!string.IsNullOrWhiteSpace(legacyToken))
        {
            var trimmed = legacyToken.Trim();
            if (!list.Any(x => string.Equals(x, trimmed, StringComparison.Ordinal))) list.Add(trimmed);
        }
        return list;
    }

    /// <summary>重新生成本机主密钥（旧对端需通过牵手码重新牵手）。</summary>
    public string RotateMasterKey()
    {
        lock (_gate)
        {
            _masterKey = RandomNumberGenerator.GetBytes(MasterKeyBytes);
            _doc.Identity.MasterKeyProtected = ProtectKey(_masterKey);
            _doc.Identity.CreatedUtc = DateTime.UtcNow;
            SaveLocked();
        }
        Changed?.Invoke();
        return KeyFingerprint;
    }

    /// <summary>在完成牵手后采纳集群共享主密钥，使两台电脑共享完全一致的密钥源。</summary>
    /// <param name="sharedKey">牵手协商得到的 32 字节集群主密钥。</param>
    public void AdoptClusterKey(byte[] sharedKey)
    {
        if (sharedKey.Length != MasterKeyBytes) throw new ArgumentException("共享主密钥必须为 32 字节", nameof(sharedKey));
        lock (_gate)
        {
            _masterKey = sharedKey.ToArray();
            _doc.Identity.MasterKeyProtected = ProtectKey(_masterKey);
            SaveLocked();
        }
        Changed?.Invoke();
    }

    /// <summary>更新本机显示名称。</summary>
    /// <param name="displayName">新的节点显示名称。</param>
    public void SetDisplayName(string displayName)
    {
        var cleaned = string.IsNullOrWhiteSpace(displayName) ? Environment.MachineName : displayName.Trim();
        lock (_gate)
        {
            if (string.Equals(_doc.Identity.DisplayName, cleaned, StringComparison.Ordinal)) return;
            _doc.Identity.DisplayName = cleaned;
            SaveLocked();
        }
        Changed?.Invoke();
    }

    /// <summary>登记或刷新一个已信任的对端电脑节点。</summary>
    /// <param name="peer">已通过牵手验证的对端信息。</param>
    public void UpsertPeer(TrustedPeer peer)
    {
        if (string.IsNullOrWhiteSpace(peer.NodeId)) throw new ArgumentException("节点 ID 不能为空", nameof(peer));
        lock (_gate)
        {
            var idx = _doc.Peers.FindIndex(p => string.Equals(p.NodeId, peer.NodeId, StringComparison.OrdinalIgnoreCase));
            var copy = peer.Clone();
            if (idx >= 0)
            {
                copy.PairedUtc = _doc.Peers[idx].PairedUtc;
                _doc.Peers[idx] = copy;
            }
            else
            {
                _doc.Peers.Add(copy);
            }
            SaveLocked();
        }
        Changed?.Invoke();
    }

    /// <summary>移除指定已信任的对端节点。</summary>
    /// <param name="nodeId">要移除的节点 ID。</param>
    public bool RemovePeer(string nodeId)
    {
        bool removed;
        lock (_gate)
        {
            removed = _doc.Peers.RemoveAll(p => string.Equals(p.NodeId, nodeId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) SaveLocked();
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    /// <summary>按主机地址查找已信任节点并刷新活跃时间。</summary>
    /// <param name="host">对端 IP 或主机名。</param>
    /// <param name="fingerprint">可选的对端密钥指纹。</param>
    public void TouchPeerByHost(string host, string? fingerprint = null)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        lock (_gate)
        {
            var peer = _doc.Peers.FirstOrDefault(p => string.Equals(p.Host, host, StringComparison.OrdinalIgnoreCase));
            if (peer == null) return;
            peer.LastSeenUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(fingerprint)) peer.KeyFingerprint = fingerprint;
            SaveLocked();
        }
    }

    private void LoadOrInitialize()
    {
        lock (_gate)
        {
            var loaded = false;
            try
            {
                if (File.Exists(_filePath))
                {
                    var doc = JsonSerializer.Deserialize<TrustDocument>(File.ReadAllText(_filePath), JsonOptions);
                    if (doc?.Identity != null)
                    {
                        _doc = doc;
                        _masterKey = UnprotectKey(doc.Identity.MasterKeyProtected);
                        loaded = _masterKey.Length == MasterKeyBytes;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("统一信任库读取失败，将重新初始化: " + ex.Message);
            }

            if (string.IsNullOrWhiteSpace(_doc.Identity.NodeId))
                _doc.Identity.NodeId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(_doc.Identity.DisplayName))
                _doc.Identity.DisplayName = Environment.MachineName;

            if (!loaded)
            {
                _masterKey = RandomNumberGenerator.GetBytes(MasterKeyBytes);
                _doc.Identity.MasterKeyProtected = ProtectKey(_masterKey);
                _doc.Identity.CreatedUtc = DateTime.UtcNow;
                SaveLocked();
            }
        }
    }

    private string ProtectKey(byte[] raw)
    {
        var b64 = Convert.ToBase64String(raw);
        return _useDpapi ? Dpapi.Protect(b64) : "raw:" + b64;
    }

    private byte[] UnprotectKey(string stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return [];
        try
        {
            var b64 = stored.StartsWith("raw:", StringComparison.Ordinal)
                ? stored[4..]
                : _useDpapi ? Dpapi.Unprotect(stored) : stored;
            return Convert.FromBase64String(b64);
        }
        catch
        {
            return [];
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_doc, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, _filePath, true);
        }
        catch (Exception ex)
        {
            Log.Warn("保存统一信任库失败: " + ex.Message);
        }
    }

    internal static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
