using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace MoonlightHub.Core;

/// <summary>键鼠与剪贴板共享引擎模式。</summary>
public enum InputEngineMode
{
    /// <summary>Moonlight Hub 内置原生引擎（独立 UDP 鼠标通道 + 专用低延迟输入 TCP + 独立剪贴板通道）。</summary>
    Native,
    /// <summary>兼容旧版 Deskflow 核心与旁路脚本。</summary>
    LegacyDeskflow
}

/// <summary>原生 KVM 加密协议帧类型。</summary>
public enum KvmPacketType : byte
{
    HelloChallenge = 0x01,
    HelloAuth = 0x02,
    HelloAck = 0x03,
    Ping = 0x10,
    Pong = 0x11,
    ScreenMetrics = 0x12,
    ScreenEnter = 0x20,
    ScreenLeave = 0x21,
    MouseMove = 0x22,
    MouseButton = 0x23,
    MouseWheel = 0x24,
    KeyEvent = 0x25,
    ReleaseAllKeys = 0x26,
    ClipboardText = 0x30,
    ClipboardImage = 0x31,
    ClipboardFileRef = 0x32
}

/// <summary>独立 UDP 鼠标低延迟数据报类型。</summary>
public enum KvmUdpMousePacketType : byte
{
    MouseMove = 0x01,
    Probe = 0x02
}

/// <summary>鼠标按键标识（与跨屏拖动锁及输入注入共用）。</summary>
[Flags]
public enum KvmMouseButtons : byte
{
    None = 0,
    Left = 1 << 0,
    Right = 1 << 1,
    Middle = 1 << 2,
    X1 = 1 << 3,
    X2 = 1 << 4
}

/// <summary>对端上报的虚拟桌面物理边界。</summary>
public readonly record struct KvmScreenMetrics(int Left, int Top, int Width, int Height);

/// <summary>单条键盘事件载荷。</summary>
public readonly record struct KvmKeyPacket(ushort VirtualKey, ushort ScanCode, bool Extended, bool Down);

/// <summary>单条鼠标按键事件载荷。</summary>
public readonly record struct KvmMouseButtonPacket(KvmMouseButtons Button, bool Down);

/// <summary>已解包的一条协议消息。</summary>
public readonly record struct KvmFrame(KvmPacketType Type, byte[] Payload);

/// <summary>
/// 独立 UDP 鼠标零延迟加密通道（端口 24993）：
/// 与键鼠可靠控制流及剪贴板大流量完全物理分离；使用持久 AesGcm 与固定 64 字节缓冲区实现零堆分配发送/接收，
/// 开启 DSCP EF (0xB8) 映射至 Wi-Fi WMM 最高优先级队列，单调序号自动丢弃乱序旧包，消除 TCP 重传卡顿。
/// </summary>
public sealed class KvmUdpMouseChannel : IDisposable
{
    public const int DefaultPort = 24993;
    public const int DatagramSize = 37; // [4B magic][1B type][8B seq][16B tag][4B x][4B y]
    private const uint Magic = 0x4D48554Du; // "MHUM"
    private const int TagBytes = 16;
    private const int NonceBytes = 12;

    private readonly Socket _socket;
    private readonly AesGcm _sendAes;
    private readonly AesGcm _recvAes;
    private readonly byte[] _sendNoncePrefix;
    private readonly byte[] _recvNoncePrefix;
    private readonly byte[] _sendBuf = new byte[DatagramSize];
    private readonly byte[] _sendPlain = new byte[8];
    private readonly byte[] _sendNonce = new byte[NonceBytes];
    private readonly byte[] _sendAad = new byte[13];
    private readonly byte[] _recvBuf = new byte[64];
    private readonly byte[] _recvPlain = new byte[8];
    private readonly byte[] _recvNonce = new byte[NonceBytes];
    private readonly byte[] _recvAad = new byte[13];
    private readonly object _sendGate = new();
    private long _sendSeq;
    private long _lastAssignedMoveSeq;
    private long _lastRecvSeq;
    private long _sentPackets;
    private long _receivedPackets;
    private long _lostSeqGaps;
    private long _outOfOrderPackets;
    private int _sendErrorLogged;
    private volatile IPEndPoint? _remoteEndPoint;
    private volatile bool _disposed;

    public int LocalPort => ((IPEndPoint)_socket.LocalEndPoint!).Port;
    public IPEndPoint? RemoteEndPoint => _remoteEndPoint;
    public bool HasPeerEndpoint => _remoteEndPoint != null;
    public int SendBufferBytes => _socket.SendBufferSize;
    public int ReceiveBufferBytes => _socket.ReceiveBufferSize;
    /// <summary>已分配并准备发送/已发出的最新 MouseMove 序号（低 32 位，0 表示尚未发送过 MouseMove）。</summary>
    public uint LastSentMouseMoveSeq => unchecked((uint)Volatile.Read(ref _lastAssignedMoveSeq));

    /// <summary>回绕安全的 uint32 序号比较：判断 <paramref name="seq"/> 是否不晚于 <paramref name="referenceSeq"/>。</summary>
    public static bool IsUdpSeqAtOrBefore(uint seq, uint referenceSeq) =>
        unchecked((int)(seq - referenceSeq)) <= 0;

    /// <summary>返回当前独立 UDP 鼠标通道的收发与丢包统计（原子快照）。</summary>
    public (long Sent, long Received, long LostSeqGaps, long OutOfOrder) GetStats() => (
        Volatile.Read(ref _sentPackets),
        Volatile.Read(ref _receivedPackets),
        Volatile.Read(ref _lostSeqGaps),
        Volatile.Read(ref _outOfOrderPackets));

    /// <param name="sendKey">发送方向 256 位 AES-GCM 密钥。</param>
    /// <param name="recvKey">接收方向 256 位 AES-GCM 密钥。</param>
    /// <param name="sendNoncePrefix">发送方向 4 字节 Nonce 前缀。</param>
    /// <param name="recvNoncePrefix">接收方向 4 字节 Nonce 前缀。</param>
    /// <param name="bindPort">本地绑定端口（0 表示系统分配）。</param>
    /// <param name="remoteEndPoint">可选初始对端 UDP 地址。</param>
    internal KvmUdpMouseChannel(
        byte[] sendKey, byte[] recvKey, byte[] sendNoncePrefix, byte[] recvNoncePrefix,
        int bindPort = 0, IPEndPoint? remoteEndPoint = null)
    {
        _sendAes = new AesGcm(sendKey, TagBytes);
        _recvAes = new AesGcm(recvKey, TagBytes);
        _sendNoncePrefix = sendNoncePrefix;
        _recvNoncePrefix = recvNoncePrefix;
        _remoteEndPoint = NormalizeEndPoint(remoteEndPoint);

        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        // 关闭 Windows SIO_UDP_CONNRESET，防止握手期偶发 ICMP Port Unreachable 导致后续 UDP ReceiveFrom 持续抛 10054
        if (OperatingSystem.IsWindows())
        {
            try { _socket.IOControl((IOControlCode)(-1744830452), [0, 0, 0, 0], null); } catch { }
        }
        TrySetSocketBuffers(_socket, 1024 * 1024);
        KvmSecureChannel.TryApplyLowLatencySocketOptions(_socket, isTcp: false);
        _socket.Bind(new IPEndPoint(IPAddress.Any, bindPort));
    }

    public void SetRemoteEndPoint(IPEndPoint endpoint) => _remoteEndPoint = NormalizeEndPoint(endpoint);

    private static IPEndPoint? NormalizeEndPoint(IPEndPoint? ep)
    {
        if (ep == null) return null;
        return ep.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(ep.Address.MapToIPv4(), ep.Port) : ep;
    }

    /// <summary>零堆分配发送单条加密鼠标坐标或探测帧。</summary>
    /// <param name="type">数据报类型（MouseMove 或 Probe）。</param>
    /// <param name="x">目标 X 坐标。</param>
    /// <param name="y">目标 Y 坐标。</param>
    public bool Send(KvmUdpMousePacketType type, int x, int y)
    {
        var ep = _remoteEndPoint;
        if (_disposed || ep == null) return false;
        lock (_sendGate)
        {
            if (_disposed) return false;
            return SendLocked(ep, type, x, y);
        }
    }

    /// <summary>在发送锁内读取最新权威坐标并分配单调序号发送，确保旧坐标绝不可能获得比 TCP syncSeq 更大的 UDP 序号。</summary>
    public bool SendCurrent(KvmUdpMousePacketType type, Func<(bool Ok, int X, int Y)> readTarget, out int sentX, out int sentY)
    {
        sentX = 0;
        sentY = 0;
        var ep = _remoteEndPoint;
        if (_disposed || ep == null) return false;
        lock (_sendGate)
        {
            if (_disposed) return false;
            var (ok, x, y) = readTarget();
            if (!ok) return false;
            sentX = x;
            sentY = y;
            return SendLocked(ep, type, x, y);
        }
    }

    private bool SendLocked(IPEndPoint ep, KvmUdpMousePacketType type, int x, int y)
    {
        var seq = Interlocked.Increment(ref _sendSeq);
        if (type == KvmUdpMousePacketType.MouseMove)
            Volatile.Write(ref _lastAssignedMoveSeq, seq);
        BinaryPrimitives.WriteUInt32BigEndian(_sendBuf.AsSpan(0, 4), Magic);
        _sendBuf[4] = (byte)type;
        BinaryPrimitives.WriteInt64BigEndian(_sendBuf.AsSpan(5, 8), seq);

        Buffer.BlockCopy(_sendNoncePrefix, 0, _sendNonce, 0, 4);
        BinaryPrimitives.WriteInt64BigEndian(_sendNonce.AsSpan(4, 8), seq);
        Buffer.BlockCopy(_sendBuf, 0, _sendAad, 0, 13);

        BinaryPrimitives.WriteInt32BigEndian(_sendPlain.AsSpan(0, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(_sendPlain.AsSpan(4, 4), y);

        _sendAes.Encrypt(
            _sendNonce,
            _sendPlain,
            _sendBuf.AsSpan(29, 8),
            _sendBuf.AsSpan(13, TagBytes),
            _sendAad);

        try
        {
            _socket.SendTo(_sendBuf, 0, DatagramSize, SocketFlags.None, ep);
            Interlocked.Increment(ref _sentPackets);
            return true;
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _sendErrorLogged, 1) == 0)
                Log.Warn($"原生键鼠 UDP 发送失败 ({ep}): {ex.Message}");
            return false;
        }
    }

    /// <summary>同步阻塞接收并验证下一条有效 UDP 鼠标帧（乱序旧包与伪造篡改包自动丢弃）。</summary>
    public bool TryReceiveBlocking(out KvmUdpMousePacketType type, out int x, out int y, out IPEndPoint source) =>
        TryReceiveBlocking(out type, out x, out y, out source, out _);

    /// <summary>同步阻塞接收并验证下一条有效 UDP 鼠标帧，同时返回低 32 位单调序号。</summary>
    public bool TryReceiveBlocking(out KvmUdpMousePacketType type, out int x, out int y, out IPEndPoint source, out uint seq)
    {
        type = default;
        x = 0;
        y = 0;
        seq = 0;
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        var n = _socket.ReceiveFrom(_recvBuf, 0, _recvBuf.Length, SocketFlags.None, ref from);
        source = (IPEndPoint)from;
        return DecodeAndValidate(n, out type, out x, out y, out seq);
    }

    /// <summary>非阻塞读取内核接收缓冲区中已就绪的下一条 UDP 鼠标帧，用于 Wi-Fi 突发到达时即时合并到最新坐标。</summary>
    public bool TryReceiveNonBlocking(out KvmUdpMousePacketType type, out int x, out int y, out IPEndPoint source) =>
        TryReceiveNonBlocking(out type, out x, out y, out source, out _);

    /// <summary>非阻塞读取下一条就绪 UDP 鼠标帧，同时返回低 32 位单调序号。</summary>
    public bool TryReceiveNonBlocking(out KvmUdpMousePacketType type, out int x, out int y, out IPEndPoint source, out uint seq)
    {
        type = default;
        x = 0;
        y = 0;
        seq = 0;
        source = null!;
        if (_disposed || _socket.Available < DatagramSize) return false;
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        var n = _socket.ReceiveFrom(_recvBuf, 0, _recvBuf.Length, SocketFlags.None, ref from);
        source = (IPEndPoint)from;
        return DecodeAndValidate(n, out type, out x, out y, out seq);
    }

    private bool DecodeAndValidate(int n, out KvmUdpMousePacketType type, out int x, out int y, out uint seq32)
    {
        type = default;
        x = 0;
        y = 0;
        seq32 = 0;
        if (n != DatagramSize) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(_recvBuf.AsSpan(0, 4)) != Magic) return false;

        var pktType = (KvmUdpMousePacketType)_recvBuf[4];
        var seq = BinaryPrimitives.ReadInt64BigEndian(_recvBuf.AsSpan(5, 8));
        if (seq <= _lastRecvSeq)
        {
            Interlocked.Increment(ref _outOfOrderPackets);
            return false; // 严格单调递增：丢弃迟到乱序包，防止光标回跳
        }

        Buffer.BlockCopy(_recvNoncePrefix, 0, _recvNonce, 0, 4);
        BinaryPrimitives.WriteInt64BigEndian(_recvNonce.AsSpan(4, 8), seq);
        Buffer.BlockCopy(_recvBuf, 0, _recvAad, 0, 13);

        try
        {
            _recvAes.Decrypt(
                _recvNonce,
                _recvBuf.AsSpan(29, 8),
                _recvBuf.AsSpan(13, TagBytes),
                _recvPlain,
                _recvAad);
        }
        catch (CryptographicException)
        {
            return false;
        }

        if (_lastRecvSeq > 0 && seq > _lastRecvSeq + 1)
            Interlocked.Add(ref _lostSeqGaps, seq - _lastRecvSeq - 1);
        _lastRecvSeq = seq;
        Interlocked.Increment(ref _receivedPackets);
        type = pktType;
        x = BinaryPrimitives.ReadInt32BigEndian(_recvPlain.AsSpan(0, 4));
        y = BinaryPrimitives.ReadInt32BigEndian(_recvPlain.AsSpan(4, 4));
        seq32 = unchecked((uint)seq);
        return true;
    }

    private static void TrySetSocketBuffers(Socket socket, int targetBytes)
    {
        foreach (var size in new[] { targetBytes, 262144, 65536 })
        {
            try
            {
                socket.SendBufferSize = size;
                socket.ReceiveBufferSize = size;
                return;
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _socket.Close(); } catch { }
        try { _socket.Dispose(); } catch { }
        lock (_sendGate)
        {
            try { _sendAes.Dispose(); } catch { }
        }
        try { _recvAes.Dispose(); } catch { }
    }
}

/// <summary>
/// 原生 KVM 专用低延迟可靠控制通道（TCP 24992）：
/// 使用 <see cref="HubTrustStore"/> 统一主密钥完成双向 HMAC-SHA256 握手，随后以持久 AesGcm + 可复用缓冲区
/// 实现极低延迟的按键/点击/滚轮加密收发，并派生同会话独立 UDP 鼠标密钥材料。
/// </summary>
public sealed class KvmSecureChannel : IDisposable
{
    public const byte ProtocolVersion = 1;
    public const int MaxPayloadBytes = 32 * 1024 * 1024;
    private const int HandshakeMagic = 0x4D484B56; // "MHKV"
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private readonly Stream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly AesGcm _sendAes;
    private readonly AesGcm _recvAes;
    private readonly byte[] _sendNoncePrefix;
    private readonly byte[] _recvNoncePrefix;
    private readonly byte[] _udpSendKey;
    private readonly byte[] _udpRecvKey;
    private readonly byte[] _udpSendNoncePrefix;
    private readonly byte[] _udpRecvNoncePrefix;
    private readonly byte[] _smallSendFrame = new byte[128];
    private readonly byte[] _sendNonceBuf = new byte[NonceBytes];
    private readonly byte[] _sendAadBuf = new byte[9];
    private readonly byte[] _recvHeaderBuf = new byte[4];
    private readonly byte[] _recvNonceBuf = new byte[NonceBytes];
    private readonly byte[] _recvAadBuf = new byte[9];
    private long _sendSeq;
    private long _recvSeq;
    private bool _disposed;

    public string PeerNodeId { get; }
    public string PeerName { get; }

    private KvmSecureChannel(Stream stream, string peerNodeId, string peerName,
        byte[] sendKey, byte[] recvKey, byte[] sendNoncePrefix, byte[] recvNoncePrefix,
        byte[] udpSendKey, byte[] udpRecvKey, byte[] udpSendNoncePrefix, byte[] udpRecvNoncePrefix)
    {
        _stream = stream;
        PeerNodeId = peerNodeId;
        PeerName = peerName;
        _sendAes = new AesGcm(sendKey, TagBytes);
        _recvAes = new AesGcm(recvKey, TagBytes);
        _sendNoncePrefix = sendNoncePrefix;
        _recvNoncePrefix = recvNoncePrefix;
        _udpSendKey = udpSendKey;
        _udpRecvKey = udpRecvKey;
        _udpSendNoncePrefix = udpSendNoncePrefix;
        _udpRecvNoncePrefix = udpRecvNoncePrefix;
    }

    /// <summary>为本会话创建共享同一统一主密钥派生的独立 UDP 鼠标通道。</summary>
    /// <param name="bindPort">本地绑定 UDP 端口（0 表示自动）。</param>
    /// <param name="remoteEndPoint">对端 UDP 地址（服务端可先留空等待客户端探测包）。</param>
    public KvmUdpMouseChannel CreateUdpMouseChannel(int bindPort = 0, IPEndPoint? remoteEndPoint = null) =>
        new(_udpSendKey, _udpRecvKey, _udpSendNoncePrefix, _udpRecvNoncePrefix, bindPort, remoteEndPoint);

    /// <summary>为底层套接字开启低延迟选项（TCP NoDelay + DSCP EF 0xB8 语音级 Wi-Fi WMM 优先级）。</summary>
    /// <param name="socket">目标套接字。</param>
    /// <param name="isTcp">是否为 TCP 套接字。</param>
    public static void TryApplyLowLatencySocketOptions(Socket socket, bool isTcp)
    {
        try
        {
            if (isTcp)
            {
                socket.NoDelay = true;
                socket.SendBufferSize = 262144;
                socket.ReceiveBufferSize = 262144;
                // 开启内核级 TCP KeepAlive（5s 空闲探测、每 2s 重试 3 次），防止睡眠唤醒后出现永久半开僵尸连接
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                try { socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5); } catch { }
                try { socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2); } catch { }
                try { socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3); } catch { }
            }
        }
        catch { }
        try { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, 0xB8); } catch { }
    }

    // ------------------------------------------------------------------ 双向认证握手

    /// <summary>服务端接受客户端连接并完成基于统一密钥的双向认证握手。</summary>
    /// <param name="stream">底层 TCP 流。</param>
    /// <param name="trust">提供统一认证与加密密钥的信任库。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task<KvmSecureChannel> ServerHandshakeAsync(Stream stream, HubTrustStore trust, CancellationToken ct)
    {
        var serverNonce = RandomNumberGenerator.GetBytes(16);
        var challenge = EncodeHelloChallenge(trust.NodeId, trust.DisplayName, serverNonce);
        await WritePlainFrameAsync(stream, KvmPacketType.HelloChallenge, challenge, ct).ConfigureAwait(false);

        var authFrame = await ReadPlainFrameAsync(stream, ct).ConfigureAwait(false);
        if (authFrame.Type != KvmPacketType.HelloAuth)
            throw new InvalidOperationException("握手协议顺序无效");

        var (clientNodeId, clientName, clientNonce, clientMac) = DecodeHelloAuth(authFrame.Payload);
        var authKey = trust.KvmAuthKey;
        var expectedClientMac = ComputeAuthMac(authKey, "kvm-client", trust.NodeId, clientNodeId, serverNonce, clientNonce);
        if (!CryptographicOperations.FixedTimeEquals(expectedClientMac, clientMac))
            throw new UnauthorizedAccessException("统一密钥认证失败：请先通过 6 位牵手码完成两台电脑牵手");

        var serverMac = ComputeAuthMac(authKey, "kvm-server", trust.NodeId, clientNodeId, serverNonce, clientNonce);
        await WritePlainFrameAsync(stream, KvmPacketType.HelloAck, serverMac, ct).ConfigureAwait(false);

        var cipherRoot = trust.KvmCipherKey;
        var m = DeriveSessionMaterial(cipherRoot, serverNonce, clientNonce);
        return new KvmSecureChannel(stream, clientNodeId, clientName,
            m.S2CKey, m.C2SKey, m.S2CPrefix, m.C2SPrefix,
            m.UdpS2CKey, m.UdpC2SKey, m.UdpS2CPrefix, m.UdpC2SPrefix);
    }

    /// <summary>客户端向服务端发起基于统一密钥的双向认证握手。</summary>
    /// <param name="stream">底层 TCP 流。</param>
    /// <param name="trust">提供统一认证与加密密钥的信任库。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task<KvmSecureChannel> ClientHandshakeAsync(Stream stream, HubTrustStore trust, CancellationToken ct)
    {
        var challengeFrame = await ReadPlainFrameAsync(stream, ct).ConfigureAwait(false);
        if (challengeFrame.Type != KvmPacketType.HelloChallenge)
            throw new InvalidOperationException("未收到服务端握手挑战");

        var (serverNodeId, serverName, serverNonce) = DecodeHelloChallenge(challengeFrame.Payload);
        var clientNonce = RandomNumberGenerator.GetBytes(16);
        var authKey = trust.KvmAuthKey;
        var clientMac = ComputeAuthMac(authKey, "kvm-client", serverNodeId, trust.NodeId, serverNonce, clientNonce);
        var authPayload = EncodeHelloAuth(trust.NodeId, trust.DisplayName, clientNonce, clientMac);
        await WritePlainFrameAsync(stream, KvmPacketType.HelloAuth, authPayload, ct).ConfigureAwait(false);

        var ackFrame = await ReadPlainFrameAsync(stream, ct).ConfigureAwait(false);
        if (ackFrame.Type != KvmPacketType.HelloAck)
            throw new UnauthorizedAccessException("服务端拒绝了本次连接（密钥不一致）");

        var expectedServerMac = ComputeAuthMac(authKey, "kvm-server", serverNodeId, trust.NodeId, serverNonce, clientNonce);
        if (ackFrame.Payload.Length != 32 || !CryptographicOperations.FixedTimeEquals(expectedServerMac, ackFrame.Payload))
            throw new UnauthorizedAccessException("服务端身份验证失败");

        var cipherRoot = trust.KvmCipherKey;
        var m = DeriveSessionMaterial(cipherRoot, serverNonce, clientNonce);
        return new KvmSecureChannel(stream, serverNodeId, serverName,
            m.C2SKey, m.S2CKey, m.C2SPrefix, m.S2CPrefix,
            m.UdpC2SKey, m.UdpS2CKey, m.UdpC2SPrefix, m.UdpS2CPrefix);
    }

    // ------------------------------------------------------------------ 加密帧收发（零每帧 AesGcm 分配）

    /// <summary>加密并发送一条协议消息（线程安全；小帧走零分配热路径）。</summary>
    /// <param name="type">消息类型。</param>
    /// <param name="payload">明文载荷。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task SendAsync(KvmPacketType type, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        if (payload.Length > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload), "载荷超过 32 MiB 上限");

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            var bodyLen = 1 + TagBytes + payload.Length;
            var totalLen = 4 + bodyLen;
            var frame = totalLen <= _smallSendFrame.Length ? _smallSendFrame : new byte[totalLen];
            EncryptFrameInto(type, payload.Span, frame);
            await _stream.WriteAsync(frame.AsMemory(0, totalLen), ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>供专用高优先级发送线程使用的同步零分配发送方法。</summary>
    /// <param name="type">消息类型。</param>
    /// <param name="payload">明文载荷。</param>
    public void SendSync(KvmPacketType type, ReadOnlySpan<byte> payload)
    {
        _sendLock.Wait();
        try
        {
            if (_disposed) return;
            var bodyLen = 1 + TagBytes + payload.Length;
            var totalLen = 4 + bodyLen;
            var frame = totalLen <= _smallSendFrame.Length ? _smallSendFrame : new byte[totalLen];
            EncryptFrameInto(type, payload, frame);
            _stream.Write(frame, 0, totalLen);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void EncryptFrameInto(KvmPacketType type, ReadOnlySpan<byte> payload, byte[] frame)
    {
        var seq = Interlocked.Increment(ref _sendSeq);
        Buffer.BlockCopy(_sendNoncePrefix, 0, _sendNonceBuf, 0, 4);
        BinaryPrimitives.WriteInt64BigEndian(_sendNonceBuf.AsSpan(4, 8), seq);
        _sendAadBuf[0] = (byte)type;
        BinaryPrimitives.WriteInt64BigEndian(_sendAadBuf.AsSpan(1, 8), seq);

        var bodyLen = 1 + TagBytes + payload.Length;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), bodyLen);
        frame[4] = (byte)type;
        _sendAes.Encrypt(
            _sendNonceBuf,
            payload,
            frame.AsSpan(5 + TagBytes, payload.Length),
            frame.AsSpan(5, TagBytes),
            _sendAadBuf);
    }

    /// <summary>接收并认证解密下一条协议消息；连接关闭返回 null。</summary>
    /// <param name="ct">取消令牌。</param>
    public async Task<KvmFrame?> ReceiveAsync(CancellationToken ct = default)
    {
        if (!await ReadExactOrEofAsync(_stream, _recvHeaderBuf, ct).ConfigureAwait(false)) return null;
        var bodyLen = BinaryPrimitives.ReadInt32BigEndian(_recvHeaderBuf);
        if (bodyLen < 1 + TagBytes || bodyLen > 1 + TagBytes + MaxPayloadBytes)
            throw new InvalidDataException($"加密帧长度非法: {bodyLen}");

        var body = new byte[bodyLen];
        if (!await ReadExactOrEofAsync(_stream, body, ct).ConfigureAwait(false)) return null;

        var type = (KvmPacketType)body[0];
        var seq = Interlocked.Increment(ref _recvSeq);
        Buffer.BlockCopy(_recvNoncePrefix, 0, _recvNonceBuf, 0, 4);
        BinaryPrimitives.WriteInt64BigEndian(_recvNonceBuf.AsSpan(4, 8), seq);
        _recvAadBuf[0] = (byte)type;
        BinaryPrimitives.WriteInt64BigEndian(_recvAadBuf.AsSpan(1, 8), seq);

        var tag = body.AsSpan(1, TagBytes);
        var ciphertext = body.AsSpan(1 + TagBytes);
        var plaintext = new byte[ciphertext.Length];
        _recvAes.Decrypt(_recvNonceBuf, ciphertext, tag, plaintext, _recvAadBuf);
        return new KvmFrame(type, plaintext);
    }

    /// <summary>同步阻塞接收并认证解密下一条协议消息（供专用高优 TCP 接收线程使用，消除 ThreadPool 切换与乱序抖动）。</summary>
    public KvmFrame? ReceiveSync()
    {
        if (!ReadExactOrEofSync(_stream, _recvHeaderBuf)) return null;
        var bodyLen = BinaryPrimitives.ReadInt32BigEndian(_recvHeaderBuf);
        if (bodyLen < 1 + TagBytes || bodyLen > 1 + TagBytes + MaxPayloadBytes)
            throw new InvalidDataException($"加密帧长度非法: {bodyLen}");

        var body = new byte[bodyLen];
        if (!ReadExactOrEofSync(_stream, body)) return null;

        var type = (KvmPacketType)body[0];
        var seq = Interlocked.Increment(ref _recvSeq);
        Buffer.BlockCopy(_recvNoncePrefix, 0, _recvNonceBuf, 0, 4);
        BinaryPrimitives.WriteInt64BigEndian(_recvNonceBuf.AsSpan(4, 8), seq);
        _recvAadBuf[0] = (byte)type;
        BinaryPrimitives.WriteInt64BigEndian(_recvAadBuf.AsSpan(1, 8), seq);

        var tag = body.AsSpan(1, TagBytes);
        var ciphertext = body.AsSpan(1 + TagBytes);
        var plaintext = new byte[ciphertext.Length];
        _recvAes.Decrypt(_recvNonceBuf, ciphertext, tag, plaintext, _recvAadBuf);
        return new KvmFrame(type, plaintext);
    }

    private static bool ReadExactOrEofSync(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0) return false;
            total += n;
        }
        return true;
    }

    // ------------------------------------------------------------------ 载荷编解码

    public const int MouseMoveSyncPayloadBytes = 12;

    public static byte[] EncodeIntPair(int a, int b)
    {
        var buf = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), a);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4, 4), b);
        return buf;
    }

    public static void WriteIntPair(Span<byte> buf, int a, int b)
    {
        BinaryPrimitives.WriteInt32BigEndian(buf[..4], a);
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(4, 4), b);
    }

    public static (int A, int B) DecodeIntPair(ReadOnlySpan<byte> data) =>
        (BinaryPrimitives.ReadInt32BigEndian(data[..4]), BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4)));

    /// <summary>向后兼容的点击前同步坐标编码：前 8 字节保持 (x, y) 供旧端 DecodeIntPair 读取，后 4 字节追加最新已发 UDP MouseMove 序号。</summary>
    public static byte[] EncodeMouseMoveWithSync(int x, int y, uint syncUdpSeq)
    {
        var buf = new byte[MouseMoveSyncPayloadBytes];
        WriteMouseMoveWithSync(buf, x, y, syncUdpSeq);
        return buf;
    }

    public static void WriteMouseMoveWithSync(Span<byte> buf, int x, int y, uint syncUdpSeq)
    {
        BinaryPrimitives.WriteInt32BigEndian(buf[..4], x);
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(4, 4), y);
        BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(8, 4), syncUdpSeq);
    }

    /// <summary>解码 TCP MouseMove：兼容旧端 8 字节载荷（HasSyncSeq=false）与新端 12 字节带 UDP syncSeq 载荷。</summary>
    public static (int X, int Y, bool HasSyncSeq, uint SyncUdpSeq) DecodeMouseMoveSync(ReadOnlySpan<byte> data)
    {
        var x = BinaryPrimitives.ReadInt32BigEndian(data[..4]);
        var y = BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4));
        if (data.Length >= MouseMoveSyncPayloadBytes)
            return (x, y, true, BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4)));
        return (x, y, false, 0);
    }

    public static byte[] EncodeKey(KvmKeyPacket key)
    {
        var buf = new byte[6];
        WriteKey(buf, key);
        return buf;
    }

    public static void WriteKey(Span<byte> buf, KvmKeyPacket key)
    {
        BinaryPrimitives.WriteUInt16BigEndian(buf[..2], key.VirtualKey);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(2, 2), key.ScanCode);
        buf[4] = key.Extended ? (byte)1 : (byte)0;
        buf[5] = key.Down ? (byte)1 : (byte)0;
    }

    public static KvmKeyPacket DecodeKey(ReadOnlySpan<byte> data) =>
        new(BinaryPrimitives.ReadUInt16BigEndian(data[..2]), BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2)), data[4] != 0, data[5] != 0);

    public static byte[] EncodeMouseButton(KvmMouseButtonPacket packet) => [(byte)packet.Button, packet.Down ? (byte)1 : (byte)0];

    public static KvmMouseButtonPacket DecodeMouseButton(ReadOnlySpan<byte> data) =>
        new((KvmMouseButtons)data[0], data[1] != 0);

    public static byte[] EncodeWheel(short dx, short dy)
    {
        var buf = new byte[4];
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(0, 2), dx);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(2, 2), dy);
        return buf;
    }

    public static (short Dx, short Dy) DecodeWheel(ReadOnlySpan<byte> data) =>
        (BinaryPrimitives.ReadInt16BigEndian(data[..2]), BinaryPrimitives.ReadInt16BigEndian(data.Slice(2, 2)));

    public static byte[] EncodeMetrics(KvmScreenMetrics m)
    {
        var buf = new byte[16];
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), m.Left);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4, 4), m.Top);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(8, 4), m.Width);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(12, 4), m.Height);
        return buf;
    }

    public static KvmScreenMetrics DecodeMetrics(ReadOnlySpan<byte> data) => new(
        BinaryPrimitives.ReadInt32BigEndian(data[..4]),
        BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4)),
        BinaryPrimitives.ReadInt32BigEndian(data.Slice(8, 4)),
        BinaryPrimitives.ReadInt32BigEndian(data.Slice(12, 4)));

    public static byte[] EncodePing(long ticks)
    {
        var buf = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, ticks);
        return buf;
    }

    public static long DecodePing(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt64BigEndian(data);

    // ------------------------------------------------------------------ 内部加密辅助

    private readonly record struct SessionMaterial(
        byte[] S2CKey, byte[] C2SKey, byte[] S2CPrefix, byte[] C2SPrefix,
        byte[] UdpS2CKey, byte[] UdpC2SKey, byte[] UdpS2CPrefix, byte[] UdpC2SPrefix);

    private static SessionMaterial DeriveSessionMaterial(byte[] cipherRoot, byte[] serverNonce, byte[] clientNonce)
    {
        var salt = new byte[serverNonce.Length + clientNonce.Length];
        Buffer.BlockCopy(serverNonce, 0, salt, 0, serverNonce.Length);
        Buffer.BlockCopy(clientNonce, 0, salt, serverNonce.Length, clientNonce.Length);
        var material = HKDF.DeriveKey(HashAlgorithmName.SHA256, cipherRoot, 144, salt, Encoding.UTF8.GetBytes("moonlight-hub-kvm-session-v2"));
        return new(
            material[..32], material[32..64], material[64..68], material[68..72],
            material[72..104], material[104..136], material[136..140], material[140..144]);
    }

    private static byte[] ComputeAuthMac(byte[] authKey, string label, string serverId, string clientId, byte[] serverNonce, byte[] clientNonce)
    {
        var text = $"{label}|{serverId}|{clientId}|{Convert.ToHexString(serverNonce)}|{Convert.ToHexString(clientNonce)}";
        return HMACSHA256.HashData(authKey, Encoding.UTF8.GetBytes(text));
    }

    private static byte[] EncodeHelloChallenge(string nodeId, string name, byte[] nonce)
    {
        var idBytes = Encoding.UTF8.GetBytes(nodeId);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var buf = new byte[4 + 1 + 2 + idBytes.Length + 2 + nameBytes.Length + nonce.Length];
        var offset = 0;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(offset, 4), HandshakeMagic); offset += 4;
        buf[offset++] = ProtocolVersion;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), (ushort)idBytes.Length); offset += 2;
        Buffer.BlockCopy(idBytes, 0, buf, offset, idBytes.Length); offset += idBytes.Length;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), (ushort)nameBytes.Length); offset += 2;
        Buffer.BlockCopy(nameBytes, 0, buf, offset, nameBytes.Length); offset += nameBytes.Length;
        Buffer.BlockCopy(nonce, 0, buf, offset, nonce.Length);
        return buf;
    }

    private static (string NodeId, string Name, byte[] Nonce) DecodeHelloChallenge(byte[] data)
    {
        var offset = 0;
        if (data.Length < 4 + 1 + 4 + 16 || BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(0, 4)) != HandshakeMagic)
            throw new InvalidDataException("无效的 KVM 握手魔数");
        offset += 4;
        var ver = data[offset++];
        if (ver != ProtocolVersion) throw new InvalidDataException($"不支持的 KVM 协议版本 {ver}");
        var idLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2)); offset += 2;
        var id = Encoding.UTF8.GetString(data, offset, idLen); offset += idLen;
        var nameLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2)); offset += 2;
        var name = Encoding.UTF8.GetString(data, offset, nameLen); offset += nameLen;
        var nonce = data[offset..(offset + 16)];
        return (id, name, nonce);
    }

    private static byte[] EncodeHelloAuth(string nodeId, string name, byte[] nonce, byte[] mac)
    {
        var idBytes = Encoding.UTF8.GetBytes(nodeId);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var buf = new byte[2 + idBytes.Length + 2 + nameBytes.Length + nonce.Length + mac.Length];
        var offset = 0;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), (ushort)idBytes.Length); offset += 2;
        Buffer.BlockCopy(idBytes, 0, buf, offset, idBytes.Length); offset += idBytes.Length;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), (ushort)nameBytes.Length); offset += 2;
        Buffer.BlockCopy(nameBytes, 0, buf, offset, nameBytes.Length); offset += nameBytes.Length;
        Buffer.BlockCopy(nonce, 0, buf, offset, nonce.Length); offset += nonce.Length;
        Buffer.BlockCopy(mac, 0, buf, offset, mac.Length);
        return buf;
    }

    private static (string NodeId, string Name, byte[] Nonce, byte[] Mac) DecodeHelloAuth(byte[] data)
    {
        var offset = 0;
        var idLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2)); offset += 2;
        var id = Encoding.UTF8.GetString(data, offset, idLen); offset += idLen;
        var nameLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2)); offset += 2;
        var name = Encoding.UTF8.GetString(data, offset, nameLen); offset += nameLen;
        var nonce = data[offset..(offset + 16)]; offset += 16;
        var mac = data[offset..(offset + 32)];
        return (id, name, nonce, mac);
    }

    private static async Task WritePlainFrameAsync(Stream stream, KvmPacketType type, byte[] payload, CancellationToken ct)
    {
        var frame = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), 1 + payload.Length);
        frame[4] = (byte)type;
        Buffer.BlockCopy(payload, 0, frame, 5, payload.Length);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<KvmFrame> ReadPlainFrameAsync(Stream stream, CancellationToken ct)
    {
        var hdr = new byte[4];
        if (!await ReadExactOrEofAsync(stream, hdr, ct).ConfigureAwait(false))
            throw new EndOfStreamException("握手阶段连接中断");
        var len = BinaryPrimitives.ReadInt32BigEndian(hdr);
        if (len < 1 || len > 8192) throw new InvalidDataException($"握手帧长度异常: {len}");
        var body = new byte[len];
        if (!await ReadExactOrEofAsync(stream, body, ct).ConfigureAwait(false))
            throw new EndOfStreamException("握手帧体不完整");
        return new KvmFrame((KvmPacketType)body[0], body[1..]);
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0) return false;
            total += n;
        }
        return true;
    }

    /// <summary>立即中断底层流以唤醒阻塞中的 ReceiveAsync/SendAsync（不释放锁与加密器，由会话退出后统一 Dispose）。</summary>
    public void Abort()
    {
        try { _stream.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream.Dispose(); } catch { }
        try { _sendAes.Dispose(); } catch { }
        try { _recvAes.Dispose(); } catch { }
        _sendLock.Dispose();
    }
}
