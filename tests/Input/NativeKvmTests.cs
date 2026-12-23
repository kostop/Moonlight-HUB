using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MoonlightHub.Core;

namespace MoonlightHub.Tests;

internal static class NativeKvmTests
{
    /// <summary>注册原生 KVM 加密传输与屏幕路由状态机的纯内存单元测试（零系统钩子与注入）。</summary>
    /// <param name="tests">全局测试列表。</param>
    internal static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("原生 KVM 统一密钥双向握手成功并端到端加密传输键鼠与剪贴板帧", EncryptedLoopbackHandshakeAndFrames));
        tests.Add(("原生 KVM 密钥不匹配时拒绝握手连接", RejectsMismatchedKeyHandshake));
        tests.Add(("原生 KVM 密文篡改时 AES-256-GCM 立即报错拦截", DetectsTamperedCiphertext));
        tests.Add(("跨屏路由按混合 DPI 逻辑边精确映射对端坐标并在离开边停车", MapsMixedDpiEdgeCrossingAndParksAtEdge));
        tests.Add(("按住任意鼠标按键时禁止跨电脑穿屏，松开后须新移动才允许切换", BlocksCrossingWhileMouseButtonHeld));
        tests.Add(("断连强制归位落点裁剪在有效本机显示器内且不落入空洞", ForceReturnClampsToActiveLocalMonitor));
        tests.Add(("离屏释放 Alt/Win 修饰键前自动插入 0xE8 菜单掩码并先松普通键", InsertsMenuMaskBeforeModifierRelease));
        tests.Add(("文件夹共享名称清洗过滤非法字符并截断长度", SanitizesFolderShareNames));
        tests.Add(("独立鼠标 UDP 通道端到端 AES-256-GCM 零分配加密收发与乱序防抖", UdpMouseChannelEncryptedAndMonotonic));
        tests.Add(("平板独立硬件光标归一化与 16 字节 UDP 报文编解码正确", TabletCursorPacketEncoding));
        tests.Add(("跨屏路由支持直向任意间隙穿越（水平与垂直间隙）且不跳过中间本机屏", CrossesStraightLineGapsAndRespectsLocalMonitors));
        tests.Add(("跨屏路由支持孤岛对角空隙布局双向穿屏（仅剩虚拟副屏 ↔ 对端主屏）", CrossesDiagonalIslandGapBidirectionally));
        tests.Add(("快速划边未裁剪过冲坐标首帧即刻穿屏且保留过冲位移", CrossesImmediatelyOnUnclampedFastSwipe));
        tests.Add(("SYSTEM 安全桌面注入管道 12 字节指令编解码与分发正确", SystemInputBridgeBinaryProtocolRoundTrip));
        tests.Add(("SYSTEM 注入管道批量合并连续鼠标移动并严格保持点击/滚轮顺序", SystemInputBridgeBatchCoalescesMovesPreservingOrder));
    }

    private static string TempTrust() =>
        Path.Combine(Path.GetTempPath(), "moonlight-hub-tests", Guid.NewGuid().ToString("N"), "trust.json");

    private static void EncryptedLoopbackHandshakeAndFrames()
    {
        var p1 = TempTrust();
        var p2 = TempTrust();
        try
        {
            var serverTrust = new HubTrustStore(p1, useDpapi: false);
            serverTrust.SetDisplayName("Desktop-Lin");
            var clientTrust = new HubTrustStore(p2, useDpapi: false);
            clientTrust.SetDisplayName("qingxian");
            clientTrust.AdoptClusterKey(serverTrust.ExportMasterKey());

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serverTask = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                using var ch = await KvmSecureChannel.ServerHandshakeAsync(accepted.GetStream(), serverTrust, CancellationToken.None);
                Program.Assert(ch.PeerName == "qingxian", "服务端应识别对端名称");
                await ch.SendAsync(KvmPacketType.MouseMove, KvmSecureChannel.EncodeIntPair(1234, 567));
                await ch.SendAsync(KvmPacketType.KeyEvent, KvmSecureChannel.EncodeKey(new(0x41, 0x1E, false, true)));
                await ch.SendAsync(KvmPacketType.ClipboardText, Encoding.UTF8.GetBytes("统一密钥剪贴板测试"));
                var pong = await ch.ReceiveAsync();
                Program.Assert(pong is { Type: KvmPacketType.Pong } && KvmSecureChannel.DecodePing(pong.Value.Payload) == 42L, "服务端应收到加密 Pong");
            });

            var clientTask = Task.Run(async () =>
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                using var ch = await KvmSecureChannel.ClientHandshakeAsync(client.GetStream(), clientTrust, CancellationToken.None);
                Program.Assert(ch.PeerName == "Desktop-Lin", "客户端应识别服务端名称");

                var f1 = await ch.ReceiveAsync();
                Program.Assert(f1 is { Type: KvmPacketType.MouseMove } && KvmSecureChannel.DecodeIntPair(f1.Value.Payload) == (1234, 567), "鼠标坐标解密不匹配");

                var f2 = await ch.ReceiveAsync();
                Program.Assert(f2 is { Type: KvmPacketType.KeyEvent } && KvmSecureChannel.DecodeKey(f2.Value.Payload) == new KvmKeyPacket(0x41, 0x1E, false, true), "按键事件解密不匹配");

                var f3 = await ch.ReceiveAsync();
                Program.Assert(f3 is { Type: KvmPacketType.ClipboardText } && Encoding.UTF8.GetString(f3.Value.Payload) == "统一密钥剪贴板测试", "文本剪贴板解密不匹配");

                await ch.SendAsync(KvmPacketType.Pong, KvmSecureChannel.EncodePing(42L));
            });

            Task.WaitAll([serverTask, clientTask], TimeSpan.FromSeconds(10));
        }
        finally
        {
            foreach (var p in new[] { p1, p2 })
            {
                var d = Path.GetDirectoryName(p);
                if (d != null && Directory.Exists(d)) Directory.Delete(d, true);
            }
        }
    }

    private static void RejectsMismatchedKeyHandshake()
    {
        var p1 = TempTrust();
        var p2 = TempTrust();
        try
        {
            var serverTrust = new HubTrustStore(p1, useDpapi: false);
            var wrongClientTrust = new HubTrustStore(p2, useDpapi: false); // 不同主密钥

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serverRejected = false;
            var serverTask = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                try { using var _ = await KvmSecureChannel.ServerHandshakeAsync(accepted.GetStream(), serverTrust, CancellationToken.None); }
                catch (UnauthorizedAccessException) { serverRejected = true; }
            });

            var clientFailed = false;
            var clientTask = Task.Run(async () =>
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                try { using var _ = await KvmSecureChannel.ClientHandshakeAsync(client.GetStream(), wrongClientTrust, CancellationToken.None); }
                catch { clientFailed = true; }
            });

            Task.WaitAll([serverTask, clientTask], TimeSpan.FromSeconds(10));
            Program.Assert(serverRejected && clientFailed, "密钥不一致的连接必须被双向拒绝");
        }
        finally
        {
            foreach (var p in new[] { p1, p2 })
            {
                var d = Path.GetDirectoryName(p);
                if (d != null && Directory.Exists(d)) Directory.Delete(d, true);
            }
        }
    }

    private static void DetectsTamperedCiphertext()
    {
        var p1 = TempTrust();
        var p2 = TempTrust();
        try
        {
            var t1 = new HubTrustStore(p1, useDpapi: false);
            var t2 = new HubTrustStore(p2, useDpapi: false);
            t2.AdoptClusterKey(t1.ExportMasterKey());

            // 使用内存流拦截密文帧并翻转一个字节
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            byte[] capturedFrame = [];
            var serverTask = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                using var ch = await KvmSecureChannel.ServerHandshakeAsync(accepted.GetStream(), t1, CancellationToken.None);
                await ch.SendAsync(KvmPacketType.ClipboardText, Encoding.UTF8.GetBytes("secret payload"));
                await Task.Delay(150);
            });

            var clientTask = Task.Run(async () =>
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                var rawStream = client.GetStream();
                using var ch = await KvmSecureChannel.ClientHandshakeAsync(rawStream, t2, CancellationToken.None);
                // 正常读取首帧后，构造一帧被篡改的密文直接喂给另一通道的逻辑验证：
                // 改为先捕获明文帧不现实，直接通过 TamperStream 代理测试
                var frame = await ch.ReceiveAsync();
                capturedFrame = frame?.Payload ?? [];
            });

            Task.WaitAll([serverTask, clientTask], TimeSpan.FromSeconds(10));
            Program.Assert(Encoding.UTF8.GetString(capturedFrame) == "secret payload", "基线帧应正常解密");

            // 再通过中间人篡改字节验证 AES-GCM 必抛 CryptographicException
            using var listener2 = new TcpListener(IPAddress.Loopback, 0);
            listener2.Start();
            var port2 = ((IPEndPoint)listener2.LocalEndpoint).Port;
            var tamperedCaught = false;

            var s2 = Task.Run(async () =>
            {
                using var accepted = await listener2.AcceptTcpClientAsync();
                using var ch = await KvmSecureChannel.ServerHandshakeAsync(accepted.GetStream(), t1, CancellationToken.None);
                await ch.SendAsync(KvmPacketType.ClipboardText, Encoding.UTF8.GetBytes("must fail when tampered"));
                await Task.Delay(200);
            });

            var c2 = Task.Run(async () =>
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port2);
                var tamper = new TamperAfterHandshakeStream(client.GetStream());
                using var ch = await KvmSecureChannel.ClientHandshakeAsync(tamper, t2, CancellationToken.None);
                tamper.EnableTamper = true;
                try { await ch.ReceiveAsync(); }
                catch (CryptographicException) { tamperedCaught = true; }
            });

            Task.WaitAll([s2, c2], TimeSpan.FromSeconds(10));
            Program.Assert(tamperedCaught, "被篡改的加密帧必须触发 CryptographicException");
        }
        finally
        {
            foreach (var p in new[] { p1, p2 })
            {
                var d = Path.GetDirectoryName(p);
                if (d != null && Directory.Exists(d)) Directory.Delete(d, true);
            }
        }
    }

    private sealed class TamperAfterHandshakeStream(Stream inner) : Stream
    {
        public bool EnableTamper { get; set; }
        private bool _flipped;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await inner.ReadAsync(buffer, ct);
            if (EnableTamper && !_flipped && n > 6)
            {
                buffer.Span[n - 1] ^= 0xFF;
                _flipped = true;
            }
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
    }

    private static SharedDisplayDocument BuildSampleDoc() => new()
    {
        Server = "Desktop-Lin",
        Monitors =
        [
            // 本机 2560x1600 @ 150% DPI => 逻辑宽 1707，高 1067，放在 (0, 0)
            new SharedMonitor("Desktop-Lin", "local-1", "内屏", 0, 0, 0, 0, 2560, 1600, true, false, true, WindowsScalePercent: 150),
            // 对端 1920x1080 @ 100% DPI => 逻辑宽 1920，高 1080，紧贴本机右侧 X=1707
            new SharedMonitor("qingxian", "peer-1", "主屏", 1707, 0, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 100)
        ]
    };

    private static void MapsMixedDpiEdgeCrossingAndParksAtEdge()
    {
        var router = new KvmRouter("Desktop-Lin");
        router.UpdateTopology("Desktop-Lin", BuildSampleDoc());

        // 中间位置不穿屏
        var stay = router.EvaluateLocalMotion(1200, 800);
        Program.Assert(stay.Kind == KvmRouteActionKind.StayLocal, "屏幕内部移动不应穿屏");

        // 到达右边缘中点 (2559, 800) => 逻辑 Y ≈ 533 => 对端 Y ≈ 533
        var enter = router.EvaluateLocalMotion(2559, 800);
        Program.Assert(enter.Kind == KvmRouteActionKind.EnterPeer && enter.TargetOwner == "qingxian", "触及共享右边界应进入对端");
        Program.Assert(enter.ParkLocalX == 2559 && enter.ParkLocalY == 800, "离开时应停在边缘而不是回中");
        Program.Assert(enter.TargetX == 4 && Math.Abs(enter.TargetY - 533) <= 5, $"混合 DPI 映射对端坐标偏差过大: ({enter.TargetX},{enter.TargetY})");

        // 在对端右移 100 像素
        var move = router.EvaluateRemoteDelta(100, 0);
        Program.Assert(move.Kind == KvmRouteActionKind.MovePeer && move.TargetX == 104, "对端相对位移计算错误");

        // 左移越过左边界返回本机
        var ret = router.EvaluateRemoteDelta(-120, 0);
        Program.Assert(ret.Kind == KvmRouteActionKind.ReturnLocal && !router.IsControllingRemote, "越过对端左边缘应返回本机");
    }

    private static void BlocksCrossingWhileMouseButtonHeld()
    {
        var router = new KvmRouter("Desktop-Lin");
        router.UpdateTopology("Desktop-Lin", BuildSampleDoc());

        router.UpdateButton(KvmMouseButtons.Left, true);
        var blocked = router.EvaluateLocalMotion(2559, 800);
        Program.Assert(blocked.Kind == KvmRouteActionKind.StayLocal && !router.IsControllingRemote, "按住左键拖动时严禁跨电脑穿屏");

        router.UpdateButton(KvmMouseButtons.Left, false);
        var afterRelease = router.EvaluateLocalMotion(2559, 800);
        Program.Assert(afterRelease.Kind == KvmRouteActionKind.EnterPeer, "松开按键并产生新移动后才允许穿屏");
    }

    private static void ForceReturnClampsToActiveLocalMonitor()
    {
        var router = new KvmRouter("Desktop-Lin");
        router.UpdateTopology("Desktop-Lin", BuildSampleDoc());
        router.EvaluateLocalMotion(2559, 800);
        Program.Assert(router.IsControllingRemote, "应已进入对端");

        // 模拟本机热插拔后分辨率缩小到 1920x1080，强退归位不得落在旧坐标 2559 处
        router.UpdateTopology("Desktop-Lin", new SharedDisplayDocument
        {
            Server = "Desktop-Lin",
            Monitors = [new SharedMonitor("Desktop-Lin", "local-1", "内屏", 0, 0, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 100)]
        });
        var back = router.ForceReturnLocal();
        Program.Assert(back.Kind == KvmRouteActionKind.ReturnLocal && back.TargetX == 1919 && back.TargetY == 800,
            $"断连归位必须裁剪进当前有效屏幕，实际 ({back.TargetX},{back.TargetY})");
    }

    private static void InsertsMenuMaskBeforeModifierRelease()
    {
        var router = new KvmRouter("Desktop-Lin");
        router.TrackRemoteKey(new(0xA4, 0x38, false, true)); // Left Alt down
        router.TrackRemoteKey(new(0x09, 0x0F, false, true)); // Tab down

        var releases = router.DrainRemoteKeyReleases();
        Program.Assert(releases.Count == 4, $"应输出 2 条 0xE8 掩码 + Tab 松开 + Alt 松开，实际 {releases.Count}");
        Program.Assert(releases[0].VirtualKey == KvmRouter.MenuMaskVirtualKey && releases[0].Down, "首条必须是 0xE8 按下掩码");
        Program.Assert(releases[1].VirtualKey == KvmRouter.MenuMaskVirtualKey && !releases[1].Down, "第二条必须是 0xE8 松开掩码");
        Program.Assert(releases[2].VirtualKey == 0x09 && !releases[2].Down, "普通键应先于修饰键松开");
        Program.Assert(releases[3].VirtualKey == 0xA4 && !releases[3].Down, "修饰键应最后松开");
    }

    private static void SanitizesFolderShareNames()
    {
        if (!OperatingSystem.IsWindows()) return;
        Program.Assert(FileClipboardBridge.SanitizeShareName(" 项目:共享/资料* ") == "项目共享资料", "应清洗 SMB 非法字符");
        Program.Assert(FileClipboardBridge.SanitizeShareName("...docs...") == "docs", "应去掉首尾句点");
        Program.Assert(FileClipboardBridge.SanitizeShareName(new string('a', 100)).Length == 64, "共享名应截断至 64 字符");
    }

    private static void UdpMouseChannelEncryptedAndMonotonic()
    {
        var p1 = TempTrust();
        var p2 = TempTrust();
        try
        {
            var t1 = new HubTrustStore(p1, useDpapi: false);
            var t2 = new HubTrustStore(p2, useDpapi: false);
            t2.AdoptClusterKey(t1.ExportMasterKey());

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            KvmSecureChannel? serverCh = null;
            KvmSecureChannel? clientCh = null;
            var sTask = Task.Run(async () =>
            {
                using var acc = await listener.AcceptTcpClientAsync();
                serverCh = await KvmSecureChannel.ServerHandshakeAsync(acc.GetStream(), t1, CancellationToken.None);
            });
            var cTask = Task.Run(async () =>
            {
                using var cli = new TcpClient();
                await cli.ConnectAsync(IPAddress.Loopback, port);
                clientCh = await KvmSecureChannel.ClientHandshakeAsync(cli.GetStream(), t2, CancellationToken.None);
            });
            Task.WaitAll([sTask, cTask], TimeSpan.FromSeconds(10));

            using (serverCh!)
            using (clientCh!)
            using (var serverUdp = serverCh.CreateUdpMouseChannel(bindPort: 0))
            // 故意传入 IPv4-mapped IPv6 地址（双栈 TcpClient.RemoteEndPoint 在 Windows 上的真实形态），验证自动归一化回 IPv4 不会抛 10047
            using (var clientUdp = clientCh.CreateUdpMouseChannel(bindPort: 0, remoteEndPoint: new IPEndPoint(IPAddress.Loopback.MapToIPv6(), serverUdp.LocalPort)))
            {
                Program.Assert(clientUdp.RemoteEndPoint?.AddressFamily == AddressFamily.InterNetwork, "IPv4-mapped IPv6 端点必须自动归一化为 IPv4");
                // 客户端发探测包，服务端自动学习对端 UDP 端点并回发探测确认
                Program.Assert(clientUdp.Send(KvmUdpMousePacketType.Probe, 0, 0), "客户端发送 UDP 探测包失败");
                Program.Assert(serverUdp.TryReceiveBlocking(out var pType, out _, out _, out var clientEp) && pType == KvmUdpMousePacketType.Probe, "服务端应解包 UDP 探测包");
                serverUdp.SetRemoteEndPoint(new IPEndPoint(clientEp.Address.MapToIPv6(), clientEp.Port));
                Program.Assert(serverUdp.RemoteEndPoint?.AddressFamily == AddressFamily.InterNetwork, "SetRemoteEndPoint 也必须自动归一化 IPv4-mapped IPv6");
                Program.Assert(serverUdp.Send(KvmUdpMousePacketType.Probe, 0, 0), "服务端回发 UDP 探测确认失败");
                Program.Assert(clientUdp.TryReceiveBlocking(out var ackType, out _, out _, out _) && ackType == KvmUdpMousePacketType.Probe, "客户端应收到服务端 UDP 探测确认");

                Program.Assert(serverUdp.SendBufferBytes >= 262144 && clientUdp.ReceiveBufferBytes >= 262144,
                    $"UDP 缓冲区应已扩容至 >=256KB，实际 send={serverUdp.SendBufferBytes}, recv={clientUdp.ReceiveBufferBytes}");

                // 服务端零分配连发坐标，客户端阻塞解包并验证非阻塞突发排空与统计计数
                Program.Assert(serverUdp.Send(KvmUdpMousePacketType.MouseMove, 1440, 720), "发送鼠标坐标 1 失败");
                Program.Assert(serverUdp.Send(KvmUdpMousePacketType.MouseMove, 1455, 735), "发送鼠标坐标 2 失败");
                Program.Assert(serverUdp.Send(KvmUdpMousePacketType.MouseMove, 1490, 760), "发送鼠标坐标 3 失败");

                Program.Assert(clientUdp.TryReceiveBlocking(out var tA, out var xA, out var yA, out _) && tA == KvmUdpMousePacketType.MouseMove && xA == 1440 && yA == 720, "坐标 1 解密不匹配");
                var latestX = xA;
                var latestY = yA;
                var deadline = DateTime.UtcNow.AddMilliseconds(500);
                while (latestX != 1490 && DateTime.UtcNow < deadline)
                {
                    if (clientUdp.TryReceiveNonBlocking(out var tNext, out var nx, out var ny, out _) && tNext == KvmUdpMousePacketType.MouseMove)
                    {
                        latestX = nx;
                        latestY = ny;
                    }
                    else
                    {
                        Thread.Sleep(5);
                    }
                }
                Program.Assert(latestX == 1490 && latestY == 760, $"非阻塞突发排空应落到最新坐标 (1490,760)，实际 ({latestX},{latestY})");
                var stats = clientUdp.GetStats();
                Program.Assert(stats.Received == 4 && stats.LostSeqGaps == 0 && stats.OutOfOrder == 0,
                    $"UDP 接收统计异常: recv={stats.Received}, lost={stats.LostSeqGaps}, ooo={stats.OutOfOrder}");
            }
        }
        finally
        {
            foreach (var p in new[] { p1, p2 })
            {
                var d = Path.GetDirectoryName(p);
                if (d != null && Directory.Exists(d)) Directory.Delete(d, true);
            }
        }
    }

    private static void TabletCursorPacketEncoding()
    {
        if (!OperatingSystem.IsWindows()) return;
        Program.Assert(TabletCursorStreamer.NormalizeCoordinate(2560, 2560, 2000) == 0, "左边缘应归一化为 0");
        Program.Assert(TabletCursorStreamer.NormalizeCoordinate(4559, 2560, 2000) == 65535, "右边缘应归一化为 65535");
        var mid = TabletCursorStreamer.NormalizeCoordinate(3560, 2560, 2000);
        Program.Assert(Math.Abs(mid - 32768) <= 32, $"中点应接近 32768，实际 {mid}");

        Span<byte> buf = stackalloc byte[TabletCursorStreamer.PacketSize];
        TabletCursorStreamer.EncodePacket(buf, 42u, 12345, 54321, true, TabletCursorStreamer.ShapeIBeam, 175);
        Program.Assert(buf[0] == (byte)'M' && buf[1] == (byte)'H' && buf[2] == (byte)'C' && buf[3] == (byte)'R', "魔数必须为 MHCR");
        Program.Assert(buf[12] == 1 && buf[13] == TabletCursorStreamer.ShapeIBeam && buf[14] == 175, "可见性、IBeam 形态与 DPI 编码错误");
    }

    private static void CrossesStraightLineGapsAndRespectsLocalMonitors()
    {
        var router = new KvmRouter("Desktop-Lin");
        // 本机笔记本 (10702, 2490, 1536x864) 与对端 V2719 (10922, 1234, 1920x1080) 之间存在 176px 垂直间隙；
        // 本机 Dell (8362, 1050, 2560x1440) 左侧与 V2719 有 0px 接缝，且在笔记本上方
        var doc = new SharedDisplayDocument
        {
            Server = "Desktop-Lin",
            Monitors =
            [
                new SharedMonitor("Desktop-Lin", "dell", "DELL", 8362, 1050, -2560, -1440, 2560, 1440, false, false, true, WindowsScalePercent: 100),
                new SharedMonitor("Desktop-Lin", "laptop", "笔记本", 10702, 2490, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 125),
                new SharedMonitor("qingxian", "v2719", "V2719", 10922, 1234, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 100)
            ]
        };
        router.UpdateTopology("Desktop-Lin", doc);

        // 1) 笔记本上边缘（位于 V2719 下方区域 X=500 -> logicalX=11102）向上跨越 176px 垂直间隙进入 V2719
        var upGap = router.EvaluateLocalMotion(500, 3, 500, -4);
        Program.Assert(upGap.Kind == KvmRouteActionKind.EnterPeer && upGap.TargetOwner == "qingxian",
            $"应跨越 176px 垂直间隙进入 qingxian，实际 {upGap.Kind}");
        Program.Assert(Math.Abs(upGap.TargetX - 180) <= 5 && upGap.TargetY >= 1060,
            $"跨越垂直间隙后落点异常: ({upGap.TargetX},{upGap.TargetY})");

        // 2) 从 V2719 下边缘向下跨越 176px 间隙回到笔记本
        var backDown = router.EvaluateRemoteDelta(0, 30);
        Program.Assert(backDown.Kind == KvmRouteActionKind.ReturnLocal && !router.IsControllingRemote,
            "从对端下边缘应跨越 176px 间隙返回本机笔记本");
        Program.Assert(backDown.TargetX >= 450 && backDown.TargetX <= 550 && backDown.TargetY <= 40,
            $"返回笔记本坐标异常: ({backDown.TargetX},{backDown.TargetY})");

        // 3) 笔记本上边缘左侧与 Dell 重叠区域（X=100 -> logicalX=10782）向上应交给本机 Dell，不跳到对端
        var toLocal = router.EvaluateLocalMotion(100, 2, 100, -3);
        Program.Assert(toLocal.Kind == KvmRouteActionKind.StayLocal, "正上方是本机 Dell 时必须留在本地");

        // 4) 水平大间隙：两屏相距 600px 且 Y 重叠时直接跨越
        var hGapDoc = new SharedDisplayDocument
        {
            Server = "Desktop-Lin",
            Monitors =
            [
                new SharedMonitor("Desktop-Lin", "l1", "主屏", 0, 0, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 100),
                new SharedMonitor("qingxian", "p1", "副机", 2520, 0, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 100)
            ]
        };
        router.UpdateTopology("Desktop-Lin", hGapDoc);
        var hCross = router.EvaluateLocalMotion(1915, 500, 1925, 500);
        Program.Assert(hCross.Kind == KvmRouteActionKind.EnterPeer && hCross.TargetOwner == "qingxian" && Math.Abs(hCross.TargetY - 500) <= 3,
            $"应跨越 600px 水平间隙进入对端，实际 {hCross}");
        var hBack = router.EvaluateRemoteDelta(-30, 0);
        Program.Assert(hBack.Kind == KvmRouteActionKind.ReturnLocal && Math.Abs(hBack.TargetY - 500) <= 3,
            $"应跨越 600px 水平间隙返回本机，实际 {hBack}");
    }

    private static void CrossesDiagonalIslandGapBidirectionally()
    {
        var router = new KvmRouter("Desktop-Lin");
        // 真实截图场景：主屏关闭后仅剩左下角虚拟副屏 (9242..10242, 2490..3090) 与右上角 V2719 (10922..12842, 1367..2447)，X/Y 均无重叠
        var islandDoc = new SharedDisplayDocument
        {
            Server = "Desktop-Lin",
            Monitors =
            [
                new SharedMonitor("Desktop-Lin", "vdd1", "虚拟副屏 #1", 9242, 2490, 0, 0, 2000, 1200, true, true, true, WindowsScalePercent: 200),
                new SharedMonitor("qingxian", "v2719", "V2719", 10922, 1367, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 100)
            ]
        };
        router.UpdateTopology("Desktop-Lin", islandDoc);

        // 从虚拟副屏左边缘或下边缘离开不误穿
        Program.Assert(router.EvaluateLocalMotion(2, 600, -5, 600).Kind == KvmRouteActionKind.StayLocal, "背向对端的左边缘不应穿屏");
        Program.Assert(router.EvaluateLocalMotion(1000, 1197, 1000, 1205).Kind == KvmRouteActionKind.StayLocal, "背向对端的下边缘不应穿屏");

        // 1) 从虚拟副屏右边缘（物理上位于 V2719 下方）向右跨空隙应落在 V2719 左下最近位置（不跳变到顶部）
        var rightEnter = router.EvaluateLocalMotion(1995, 100, 2005, 100);
        Program.Assert(rightEnter.Kind == KvmRouteActionKind.EnterPeer && rightEnter.TargetOwner == "qingxian",
            $"孤岛布局向右应穿到 V2719，实际 {rightEnter.Kind}");
        Program.Assert(rightEnter.TargetX >= 4 && rightEnter.TargetX <= 30 && rightEnter.TargetY >= 1060 && rightEnter.TargetY <= 1079,
            $"孤岛布局向右应落在物理最近的 V2719 左下位置，实际: ({rightEnter.TargetX},{rightEnter.TargetY})");

        // 2) 从 V2719 右边缘或上边缘背向移动应留在 V2719，不误返
        var stayRight = router.EvaluateRemoteDelta(3000, 0);
        Program.Assert(stayRight.Kind == KvmRouteActionKind.MovePeer && stayRight.TargetX == 1919, "对端背向边缘应裁剪停留在对端");

        // 3) 从 V2719 左边缘向左跨空隙返回虚拟副屏（V2719 在平板上方，应落在物理最近的平板右上位置，不跳变到底部）
        var leftBack = router.EvaluateRemoteDelta(-1930, 0);
        Program.Assert(leftBack.Kind == KvmRouteActionKind.ReturnLocal && !router.IsControllingRemote,
            "孤岛布局从 V2719 向左应返回虚拟副屏");
        Program.Assert(leftBack.TargetX >= 1950 && leftBack.TargetX <= 1995 && leftBack.TargetY >= 0 && leftBack.TargetY <= 20,
            $"孤岛布局返回虚拟副屏应落在物理最近的右上位置，实际: ({leftBack.TargetX},{leftBack.TargetY})");

        // 4) 主分离方向是水平 (680px >> 垂直 43px)，平板上边缘与 V2719 底部任务栏不应误穿
        var noFalseTop = router.EvaluateLocalMotion(1000, 2, 1000, -4);
        Program.Assert(noFalseTop.Kind == KvmRouteActionKind.StayLocal,
            $"水平为主分离方向时，平板顶部不应误穿到对端，实际 {noFalseTop}");
        router.EvaluateLocalMotion(1995, 600, 2005, 600);
        var noTaskbarEscape = router.EvaluateRemoteDelta(0, 600);
        Program.Assert(noTaskbarEscape.Kind == KvmRouteActionKind.MovePeer && router.IsControllingRemote,
            "在 V2719 底部任务栏向下移动不应误跳回平板");
        router.ForceReturnLocal();

        // 5) 三屏全开（主屏 Dell + 平板虚拟副屏 + 对端 V2719）：
        //    从平板右侧跨 680px 空隙仍可直接进入 V2719；而平板上边缘进入本机 Dell，V2719 左侧优先回到主屏 Dell
        var threeDoc = new SharedDisplayDocument
        {
            Server = "Desktop-Lin",
            Monitors =
            [
                new SharedMonitor("Desktop-Lin", "dell", "DELL", 8874, 1338, 0, 0, 2560, 1440, true, false, true, WindowsScalePercent: 125),
                new SharedMonitor("Desktop-Lin", "vdd1", "虚拟副屏 #1", 9242, 2490, 288, 1440, 2000, 1200, false, true, true, WindowsScalePercent: 200),
                new SharedMonitor("qingxian", "v2719", "V2719", 10922, 1367, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 100)
            ]
        };
        router.UpdateTopology("Desktop-Lin", threeDoc);

        // 平板上边缘 -> 本机 Dell（不跳过本机屏）
        var tabletToDell = router.EvaluateLocalMotion(1000, 1442, 1000, 1435);
        Program.Assert(tabletToDell.Kind == KvmRouteActionKind.StayLocal, "平板上方紧贴本机 Dell，应交给 Windows 原生切换");

        // 平板右侧 -> 跨 680px 空隙直达对端 V2719 左下角（保持物理相对位置最小跳变）！
        var tabletRightToPeer = router.EvaluateLocalMotion(2285, 1600, 2295, 1600);
        Program.Assert(tabletRightToPeer.Kind == KvmRouteActionKind.EnterPeer && tabletRightToPeer.TargetOwner == "qingxian",
            $"主屏打开时，从平板右侧跨 680px 空隙也必须能直接进入 V2719，实际 {tabletRightToPeer}");
        Program.Assert(tabletRightToPeer.TargetX >= 4 && tabletRightToPeer.TargetX <= 30 && tabletRightToPeer.TargetY >= 1060 && tabletRightToPeer.TargetY <= 1079,
            $"平板跨空隙到 V2719 应落在物理最近的左下位置，实际: ({tabletRightToPeer.TargetX},{tabletRightToPeer.TargetY})");

        // 从 V2719 左侧返回：优先回到紧贴的本机 Dell 主屏
        var peerLeftToDell = router.EvaluateRemoteDelta(-20, 0);
        Program.Assert(peerLeftToDell.Kind == KvmRouteActionKind.ReturnLocal && peerLeftToDell.TargetX >= 2530 && peerLeftToDell.TargetX <= 2559 && peerLeftToDell.TargetY < 1440,
            $"V2719 左侧应优先回到紧贴的主屏 Dell，实际 {peerLeftToDell}");

        // 主屏 Dell 右下角微小凸出区 (Y=2470，仅低于 V2719 底部 23px) 向右也连续过渡到 V2719，不撞墙
        var dellBottomRight = router.EvaluateLocalMotion(2555, 1420, 2565, 1420);
        Program.Assert(dellBottomRight.Kind == KvmRouteActionKind.EnterPeer && dellBottomRight.TargetOwner == "qingxian" && dellBottomRight.TargetY >= 1060,
            $"主屏右下角凸出区向右应连续过渡到 V2719 底部，实际 {dellBottomRight}");
    }

    private static void CrossesImmediatelyOnUnclampedFastSwipe()
    {
        var router = new KvmRouter("Desktop-Lin");
        var doc = new SharedDisplayDocument
        {
            Server = "Desktop-Lin",
            Monitors =
            [
                new SharedMonitor("Desktop-Lin", "dell", "DELL", 8874, 1338, 0, 0, 2560, 1440, true, false, true, WindowsScalePercent: 125),
                new SharedMonitor("qingxian", "v2719", "V2719", 10922, 1367, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 100)
            ]
        };
        router.UpdateTopology("Desktop-Lin", doc);

        // 快速右划：WH_MOUSE_LL 给出未裁剪的越界坐标 nextX=2584（超边界 25px），必须首帧立刻穿屏并保留过冲，不得返回 StayLocal
        var swipe = router.EvaluateLocalMotion(2540, 720, 2584, 720);
        Program.Assert(swipe.Kind == KvmRouteActionKind.EnterPeer && swipe.TargetOwner == "qingxian",
            $"快速右划越界坐标必须首帧穿屏，实际 {swipe.Kind}");
        Program.Assert(swipe.TargetX > 10 && swipe.TargetX < 60, $"应保留划边过冲避免停顿，实际 TargetX={swipe.TargetX}");
        Program.Assert(swipe.ParkLocalX == 2559, $"本地停驻坐标必须裁剪在有效屏幕内，实际 {swipe.ParkLocalX}");
    }

    private static void SystemInputBridgeBinaryProtocolRoundTrip()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sink = new RecordingInputSink();
        Span<byte> buf = stackalloc byte[WindowsSystemInputBridge.CommandSize];

        WindowsSystemInputBridge.EncodeMove(buf, 1234, 567);
        WindowsSystemInputBridge.DispatchDecoded(buf, sink, out var stop1);
        Program.Assert(!stop1 && sink.LastMove == (1234, 567), "Move 指令解码不匹配");

        WindowsSystemInputBridge.EncodeButton(buf, new(KvmMouseButtons.Right, true));
        WindowsSystemInputBridge.DispatchDecoded(buf, sink, out var stop2);
        Program.Assert(!stop2 && sink.LastButton == new KvmMouseButtonPacket(KvmMouseButtons.Right, true), "Button 指令解码不匹配");

        WindowsSystemInputBridge.EncodeWheel(buf, -120, 240);
        WindowsSystemInputBridge.DispatchDecoded(buf, sink, out var stop3);
        Program.Assert(!stop3 && sink.LastWheel == (-120, 240), "Wheel 指令解码不匹配");

        WindowsSystemInputBridge.EncodeKey(buf, new(0x0D, 0x1C, true, true));
        WindowsSystemInputBridge.DispatchDecoded(buf, sink, out var stop4);
        Program.Assert(!stop4 && sink.LastKey == new KvmKeyPacket(0x0D, 0x1C, true, true), "Key 指令解码不匹配");
    }

    private static void SystemInputBridgeBatchCoalescesMovesPreservingOrder()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sink = new RecordingInputSink();
        var batch = new byte[WindowsSystemInputBridge.CommandSize * 6];
        var span = batch.AsSpan();
        // 连续 3 条 Move -> 合并为 (300,350)，然后在 Button 前冲刷；接着 2 条 Move -> 合并为 (500,550)
        WindowsSystemInputBridge.EncodeMove(span.Slice(0, 12), 100, 150);
        WindowsSystemInputBridge.EncodeMove(span.Slice(12, 12), 200, 250);
        WindowsSystemInputBridge.EncodeMove(span.Slice(24, 12), 300, 350);
        WindowsSystemInputBridge.EncodeButton(span.Slice(36, 12), new(KvmMouseButtons.Left, true));
        WindowsSystemInputBridge.EncodeMove(span.Slice(48, 12), 400, 450);
        WindowsSystemInputBridge.EncodeMove(span.Slice(60, 12), 500, 550);

        WindowsSystemInputBridge.DispatchBatch(batch, sink, out var shutdown);
        Program.Assert(!shutdown, "正常批次不应触发 shutdown");
        Program.Assert(sink.Events.Count == 3, $"连续移动应合并为 3 次调用(Move/Button/Move)，实际 {sink.Events.Count}: {string.Join(", ", sink.Events)}");
        Program.Assert(sink.Events[0] == "M:300,350" && sink.Events[1] == "B:Left:1" && sink.Events[2] == "M:500,550",
            $"批量合并顺序或终点错误: {string.Join(" -> ", sink.Events)}");
    }

    private sealed class RecordingInputSink : IWindowsInputSink
    {
        public bool SupportsSecureDesktop => true;
        public (int X, int Y) LastMove;
        public KvmMouseButtonPacket LastButton;
        public (short Dx, short Dy) LastWheel;
        public KvmKeyPacket LastKey;
        public int ReleaseCount;
        public List<string> Events { get; } = [];
        public void MoveMouseAbsolute(int x, int y) { LastMove = (x, y); Events.Add($"M:{x},{y}"); }
        public void SendMouseButton(KvmMouseButtonPacket packet) { LastButton = packet; Events.Add($"B:{packet.Button}:{(packet.Down ? 1 : 0)}"); }
        public void SendMouseWheel(short dx, short dy) { LastWheel = (dx, dy); Events.Add($"W:{dx},{dy}"); }
        public void SendKey(KvmKeyPacket key) { LastKey = key; Events.Add($"K:{key.VirtualKey}:{(key.Down ? 1 : 0)}"); }
        public void ReleaseAll() { ReleaseCount++; Events.Add("R"); }
        public void Dispose() { }
    }
}
