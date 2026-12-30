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
        tests.Add(("平板独立硬件光标归一化与 20 字节 UDP 报文编解码正确", TabletCursorPacketEncoding));
        tests.Add(("平板独立硬件光标 250Hz 重发窗口与心跳回退调度正确", TabletCursorResendScheduling));
        tests.Add(("平板独立硬件光标直接坐标快路径边界与去重决策正确", TabletCursorLocalPositionFastPath));
        tests.Add(("平板独立硬件光标 WH_MOUSE_LL 新鲜度保护拦截陈旧 GetCursorPos", TabletCursorLocalHookFreshness));
        tests.Add(("平板独立硬件光标目标 IP 解析在无 TCP 且无 _target 时保留回执 IP", TabletCursorResolvePeerIp));
        tests.Add(("跨屏路由支持直向任意间隙穿越（水平与垂直间隙）且不跳过中间本机屏", CrossesStraightLineGapsAndRespectsLocalMonitors));
        tests.Add(("跨屏路由支持孤岛对角空隙布局双向穿屏（仅剩虚拟副屏 ↔ 对端主屏）", CrossesDiagonalIslandGapBidirectionally));
        tests.Add(("快速划边未裁剪过冲坐标首帧即刻穿屏且保留过冲位移", CrossesImmediatelyOnUnclampedFastSwipe));
        tests.Add(("SYSTEM 安全桌面注入管道 12 字节指令编解码与分发正确", SystemInputBridgeBinaryProtocolRoundTrip));
        tests.Add(("SYSTEM 注入管道批量合并连续鼠标移动并严格保持点击/滚轮顺序", SystemInputBridgeBatchCoalescesMovesPreservingOrder));
        tests.Add(("原生 KVM 开启 TCP KeepAlive 且半开心跳超时后 Abort 立即唤醒接收循环", SessionKeepAliveAndAbortUnblocksReceive));
        tests.Add(("网络低延迟守护覆盖原生 KVM/平板光标 DSCP 46 与串流视频 DSCP 34 QoS 规则", NetworkGuardQosRulesCoverKvmCursorAndStream));
        tests.Add(("原生 KVM UDP 序号回绕安全比较与 TCP 点击前同步载荷向后兼容", UdpSeqCompareAndSyncPayloadBackwardCompat));
        tests.Add(("原生 KVM 过期 UDP 过滤器正确拦截/观测迟到包并限流记录 >3px 回跳", StaleUdpFilterDropsAndTelemeters));
        tests.Add(("SYSTEM 注入管道 OpMoveAndButton 原子编解码与覆盖前序移动顺序正确", SystemInputBridgeAtomicMoveAndButton));
        tests.Add(("独立 UDP 发送通道 SendCurrent 暴露单调 LastSentMouseMoveSeq 并与收包 seq 一致", UdpMouseSendCurrentSeqMatchesReceived));
        tests.Add(("原生 KVM 自适应 UDP 发送间隔区分有线低延迟(2ms)与 Wi-Fi(4ms)", AdaptiveMouseSendIntervalByRtt));
        tests.Add(("原生 KVM ScreenMetrics 16 字节编解码与加密通道往返完整", ScreenMetricsRoundTrip));
        tests.Add(("原生 KVM 全链路压力测试: 2000次移动+100次点击+0.5%丢包+60ms突发合并零误差零回跳", FullStackSoakZeroErrorAndNoSnapBack));
        tests.Add(("对端锁屏/休眠上报 0 块活跃屏时保留已知对端显示器拓扑不覆盖", PeerLockScreenZeroActiveMonitorsPreserved));
        tests.Add(("对端显示器休眠仅剩记住的屏幕时 KVM 路由仍可穿屏唤醒对端", KvmRouterFallsBackToRememberedPeerMonitorsWhenSleeping));
        tests.Add(("SYSTEM 注入管道 OpScreenEnter 编解码正确且在批次中覆盖前序移动", SystemInputBridgeScreenEnterRoundTripAndBatchOrder));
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

        Program.Assert(TabletCursorStreamer.PacketSize == 20, $"报文长度应为 20 字节，实际 {TabletCursorStreamer.PacketSize}");
        Span<byte> buf = stackalloc byte[TabletCursorStreamer.PacketSize];
        const uint expectedTs = 0xDEADBEEFu;
        TabletCursorStreamer.EncodePacket(buf, 42u, 12345, 54321, true, TabletCursorStreamer.ShapeIBeam, 175, 2, expectedTs);
        Program.Assert(buf[0] == (byte)'M' && buf[1] == (byte)'H' && buf[2] == (byte)'C' && buf[3] == (byte)'R', "魔数必须为 MHCR");
        Program.Assert(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(4, 4)) == 42u, "序号 BE 编码错误");
        Program.Assert(System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(8, 2)) == 12345, "normX BE 编码错误");
        Program.Assert(System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(10, 2)) == 54321, "normY BE 编码错误");
        Program.Assert(buf[12] == 1 && buf[13] == TabletCursorStreamer.ShapeIBeam && buf[14] == 175 && buf[15] == 2,
            "可见性、IBeam 形态、DPI 与预旋转标记编码错误");
        var decodedTs = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(16, 4));
        Program.Assert(decodedTs == expectedTs, $"微秒时间戳 BE 编码错误: 期望 {expectedTs:X8}, 实际 {decodedTs:X8}");

        // 验证大 Stopwatch 计数转换为微秒时不会溢出且正常回绕 uint32
        const long freq = 10_000_000L; // 10MHz
        var bigTicks = freq * 5000L + 1230L; // 5000.000123s = 5_000_000_123 us（超过 uint32 上限）
        var wrapped = TabletCursorStreamer.StopwatchTicksToMicros(bigTicks, freq);
        Program.Assert(wrapped == unchecked((uint)5_000_000_123UL), $"大计数时间戳回绕错误: 实际 {wrapped}");
    }

    private static void TabletCursorResendScheduling()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 1) 刚移动后 2ms（仍在 50ms 窗口内，距上次发包未满 4ms）-> 不发送，剩余等待 2ms
        var d1 = TabletCursorStreamer.EvaluateSendSchedule(inTabletVisible: true, hasLastMove: true, sinceMoveUs: 2_000, sinceSentUs: 2_000);
        Program.Assert(!d1.ShouldSend && d1.InBurstWindow && d1.NextWaitUs == 2_000,
            $"突发窗口未满 4ms 时应等待 2000us: {d1}");

        // 2) 距上次移动 20ms、距上次发包满 4ms -> 立即重发并保持 4ms(250Hz) 周期
        var d2 = TabletCursorStreamer.EvaluateSendSchedule(inTabletVisible: true, hasLastMove: true, sinceMoveUs: 20_000, sinceSentUs: 4_000);
        Program.Assert(d2.ShouldSend && d2.InBurstWindow && d2.NextWaitUs == 4_000,
            $"突发窗口满 4ms 时应重发并保持 4000us: {d2}");

        // 3) 超过 50ms 后退出突发窗口，距上次发包 10ms（未满 120ms 心跳）-> 不发送
        var d3 = TabletCursorStreamer.EvaluateSendSchedule(inTabletVisible: true, hasLastMove: true, sinceMoveUs: 50_000, sinceSentUs: 10_000);
        Program.Assert(!d3.ShouldSend && !d3.InBurstWindow && d3.NextWaitUs == 50_000,
            $"满 50ms 后应退出突发窗口并回退到 50ms 轮询: {d3}");

        // 4) 副屏内静止满 120ms -> 发送副屏内心跳
        var d4 = TabletCursorStreamer.EvaluateSendSchedule(inTabletVisible: true, hasLastMove: true, sinceMoveUs: 200_000, sinceSentUs: 120_000);
        Program.Assert(d4.ShouldSend && !d4.InBurstWindow, $"副屏内静止满 120ms 应发心跳: {d4}");

        // 5) 在主屏/对端外 -> 仅满 500ms 才发送外屏心跳
        var d5 = TabletCursorStreamer.EvaluateSendSchedule(inTabletVisible: false, hasLastMove: false, sinceMoveUs: 0, sinceSentUs: 499_999);
        Program.Assert(!d5.ShouldSend && !d5.InBurstWindow, $"外屏未满 500ms 不应发心跳: {d5}");
        var d6 = TabletCursorStreamer.EvaluateSendSchedule(inTabletVisible: false, hasLastMove: false, sinceMoveUs: 0, sinceSentUs: 500_000);
        Program.Assert(d6.ShouldSend && !d6.InBurstWindow, $"外屏满 500ms 应发心跳: {d6}");
    }

    private static void TabletCursorLocalPositionFastPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        const int left = 288, top = 1440, width = 2000, height = 1200;

        // 1) 在主屏内且此前不可见 -> 不发包
        var outside = TabletCursorStreamer.EvaluateLocalPosition(500, 500, left, top, width, height, false, int.MinValue, int.MinValue, 0, 255);
        Program.Assert(!outside.ShouldSend, "外屏且此前不可见时不应发包");

        // 2) 首次进入平板虚拟屏 (288, 1440) -> 立即发可见包 + 边界冗余唤醒
        var enter = TabletCursorStreamer.EvaluateLocalPosition(288, 1440, left, top, width, height, false, int.MinValue, int.MinValue, TabletCursorStreamer.ShapeArrow, 255);
        Program.Assert(enter.ShouldSend && enter.Visible && enter.IsTransitionBurst && enter.NormX == 0 && enter.NormY == 0,
            $"首次进入平板应立即发包并触发冗余唤醒: {enter}");

        // 3) 位置与缓存形态均未变 -> 跳过发包
        var same = TabletCursorStreamer.EvaluateLocalPosition(288, 1440, left, top, width, height, true, 288, 1440, TabletCursorStreamer.ShapeArrow, TabletCursorStreamer.ShapeArrow);
        Program.Assert(!same.ShouldSend, "位置与形态未变时不应重复发包");

        // 4) 副屏内移动到右下角 (2287, 2639) -> 直接归一化 65535,65535，无冗余唤醒
        var move = TabletCursorStreamer.EvaluateLocalPosition(2287, 2639, left, top, width, height, true, 288, 1440, TabletCursorStreamer.ShapeArrow, TabletCursorStreamer.ShapeArrow);
        Program.Assert(move.ShouldSend && move.Visible && !move.IsTransitionBurst && move.NormX == 65535 && move.NormY == 65535,
            $"副屏内移动到右下角应直发 65535,65535: {move}");

        // 5) 离开平板边界 (2288, 2000) -> 立即发隐藏过渡包并唤醒
        var leave = TabletCursorStreamer.EvaluateLocalPosition(2288, 2000, left, top, width, height, true, 2287, 2639, TabletCursorStreamer.ShapeArrow, TabletCursorStreamer.ShapeArrow);
        Program.Assert(leave.ShouldSend && !leave.Visible && leave.IsTransitionBurst,
            $"离开平板边界应立即发隐藏包并唤醒: {leave}");
    }

    private static void TabletCursorLocalHookFreshness()
    {
        if (!OperatingSystem.IsWindows()) return;
        const long window = 200_000L; // 20ms @ 10MHz
        Program.Assert(!TabletCursorStreamer.IsLocalHookPositionFresh(1_000_000L, 0L, window),
            "尚未收到 WH_MOUSE_LL 坐标时应允许回退 GetCursorPos");
        Program.Assert(TabletCursorStreamer.IsLocalHookPositionFresh(1_000_000L, 1_000_000L, window),
            "同拍 WH_MOUSE_LL 坐标必须判定为新鲜，禁止 GetCursorPos 倒推");
        Program.Assert(TabletCursorStreamer.IsLocalHookPositionFresh(1_199_999L, 1_000_000L, window),
            "20ms 窗口内必须判定为新鲜，禁止陈旧 GetCursorPos 乒乓回跳");
        Program.Assert(!TabletCursorStreamer.IsLocalHookPositionFresh(1_200_000L, 1_000_000L, window),
            "达到 20ms 静默阈值后应允许回退 GetCursorPos");
        Program.Assert(!TabletCursorStreamer.IsLocalHookPositionFresh(999_999L, 1_000_000L, window),
            "时钟异常倒退时不应误拦截 GetCursorPos");
    }

    private static void TabletCursorResolvePeerIp()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ackIp = IPAddress.Parse("10.10.5.170");
        var targetIp = IPAddress.Parse("10.10.5.171");
        var tcpIp = IPAddress.Parse("10.10.5.172");

        // 关键回归场景：重启时 Sunshine 正在 UDP 串流，无 TCP 连接且 _target == null，收到回执后必须返回 lastAckIp
        Program.Assert(Equals(TabletCursorStreamer.ResolvePeerIp(ackIp, true, null, null), ackIp),
            "回执已确认且无 _target/TCP 时必须返回 lastAckIp");
        // 回执确认优先于旧 _target 与 TCP 探测结果
        Program.Assert(Equals(TabletCursorStreamer.ResolvePeerIp(ackIp, true, targetIp, tcpIp), ackIp),
            "回执已确认时应优先返回 lastAckIp");
        // 回执未确认时按 TCP -> currentTarget -> lastAckIp 顺序回退
        Program.Assert(Equals(TabletCursorStreamer.ResolvePeerIp(ackIp, false, targetIp, tcpIp), tcpIp),
            "回执未确认时应优先使用 TCP 探测 IP");
        Program.Assert(Equals(TabletCursorStreamer.ResolvePeerIp(ackIp, false, targetIp, null), targetIp),
            "无 TCP 时应回退到当前 _target IP");
        Program.Assert(Equals(TabletCursorStreamer.ResolvePeerIp(ackIp, false, null, null), ackIp),
            "无 TCP 且无 _target 时应回退到历史 lastAckIp");
        Program.Assert(TabletCursorStreamer.ResolvePeerIp(null, false, null, null) == null,
            "全部为空时应返回 null");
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

    private static void SessionKeepAliveAndAbortUnblocksReceive()
    {
        Program.Assert(!NativeKvmEngine.IsSessionTimedOut(1000, 9999), "8.999s 不应误判超时");
        Program.Assert(NativeKvmEngine.IsSessionTimedOut(1000, 10000), "9.000s 必须判定心跳超时");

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
            TcpClient? accepted = null;
            TcpClient? cli = null;

            var sTask = Task.Run(async () =>
            {
                accepted = await listener.AcceptTcpClientAsync();
                KvmSecureChannel.TryApplyLowLatencySocketOptions(accepted.Client, isTcp: true);
                serverCh = await KvmSecureChannel.ServerHandshakeAsync(accepted.GetStream(), t1, CancellationToken.None);
            });
            var cTask = Task.Run(async () =>
            {
                cli = new TcpClient();
                await cli.ConnectAsync(IPAddress.Loopback, port);
                KvmSecureChannel.TryApplyLowLatencySocketOptions(cli.Client, isTcp: true);
                clientCh = await KvmSecureChannel.ClientHandshakeAsync(cli.GetStream(), t2, CancellationToken.None);
            });
            Task.WaitAll([sTask, cTask], TimeSpan.FromSeconds(10));

            using (accepted)
            using (cli)
            using (serverCh!)
            using (clientCh!)
            {
                var keepAlive = Convert.ToInt32(cli!.Client.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive));
                Program.Assert(keepAlive != 0, "TCP 通道必须开启 OS KeepAlive 防止睡眠后永久半开");

                // 模拟对端静默黑洞：clientCh 阻塞在 ReceiveAsync，调用 Abort() 必须在 1 秒内立即唤醒退出
                var recvTask = Task.Run(async () =>
                {
                    try { return await clientCh.ReceiveAsync(CancellationToken.None) == null; }
                    catch { return true; }
                });
                Thread.Sleep(50);
                clientCh.Abort();
                Program.Assert(recvTask.Wait(TimeSpan.FromSeconds(2)) && recvTask.Result,
                    "调用 Abort() 后阻塞中的 ReceiveAsync 必须立刻解除以触发自动重连");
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

    private static void NetworkGuardQosRulesCoverKvmCursorAndStream()
    {
        if (!OperatingSystem.IsWindows()) return;
        var rules = NetworkLowLatencyGuard.RequiredQosRules;
        Program.Assert(rules.Any(r => r.Protocol == "UDP" && r.PortStart == 24993 && r.IsSourcePort && r.Dscp == 46), "缺少 UDP 24993 服务端 DSCP 46 规则");
        Program.Assert(rules.Any(r => r.Protocol == "UDP" && r.PortStart == 24993 && !r.IsSourcePort && r.Dscp == 46), "缺少 UDP 24993 客户端 DSCP 46 规则");
        Program.Assert(rules.Any(r => r.Protocol == "TCP" && r.PortStart == 24992 && r.IsSourcePort && r.Dscp == 46), "缺少 TCP 24992 服务端 DSCP 46 规则");
        Program.Assert(rules.Any(r => r.Protocol == "UDP" && r.PortStart == 24995 && !r.IsSourcePort && r.Dscp == 46), "缺少平板硬件光标 24995 DSCP 46 规则");
        Program.Assert(rules.Any(r => r.Protocol == "UDP" && r.PortStart == 47998 && r.PortEnd == 48000 && r.Dscp == 34), "缺少 Sunshine 视频流 47998-48000 DSCP 34 规则");

        var script = NetworkLowLatencyGuard.BuildQosApplyScript(rules);
        Program.Assert(script.Contains("MoonlightHubKvmUdpServer") && script.Contains("-DSCPAction 46") && script.Contains("-DSCPAction 34"),
            "QoS 应用脚本缺少预期规则或 DSCP 值");
    }

    private static void UdpSeqCompareAndSyncPayloadBackwardCompat()
    {
        Program.Assert(KvmUdpMouseChannel.IsUdpSeqAtOrBefore(5, 5), "相同序号应视为不晚于参考序号");
        Program.Assert(KvmUdpMouseChannel.IsUdpSeqAtOrBefore(4, 5), "较小序号应视为过期");
        Program.Assert(!KvmUdpMouseChannel.IsUdpSeqAtOrBefore(6, 5), "较大序号应视为更新");
        // uint32 回绕边界测试
        Program.Assert(KvmUdpMouseChannel.IsUdpSeqAtOrBefore(0xFFFFFFFEu, 0x00000002u), "回绕前的旧序号必须判为过期");
        Program.Assert(!KvmUdpMouseChannel.IsUdpSeqAtOrBefore(0x00000002u, 0xFFFFFFFEu), "回绕后的新序号必须判为更新");

        var oldPayload = KvmSecureChannel.EncodeIntPair(640, 480);
        var oldDecoded = KvmSecureChannel.DecodeMouseMoveSync(oldPayload);
        Program.Assert(oldDecoded == (640, 480, false, 0u), $"旧 8 字节载荷应兼容解码为无 syncSeq，实际 {oldDecoded}");

        var newPayload = KvmSecureChannel.EncodeMouseMoveWithSync(1280, 720, 0x00010203u);
        Program.Assert(newPayload.Length == KvmSecureChannel.MouseMoveSyncPayloadBytes, "新同步载荷应为 12 字节");
        var legacyRead = KvmSecureChannel.DecodeIntPair(newPayload);
        Program.Assert(legacyRead == (1280, 720), $"旧客户端 DecodeIntPair 必须兼容 12 字节载荷前 8 字节，实际 {legacyRead}");
        var newDecoded = KvmSecureChannel.DecodeMouseMoveSync(newPayload);
        Program.Assert(newDecoded == (1280, 720, true, 0x00010203u), $"新端应完整解码 syncSeq，实际 {newDecoded}");
    }

    private static void StaleUdpFilterDropsAndTelemeters()
    {
        var filter = new NativeKvmEngine.KvmStaleUdpFilter();
        // 未同步前不拦截
        Program.Assert(!filter.EvaluateUdpMove(10, 100, 100, dropEnabled: true, 1000, out _, out _, out _, out _, out _, out _), "未收到 TCP sync 前不应丢弃 UDP");

        // syncUdpSeq=0 表示尚未发出过 UDP MouseMove，不应开启过滤
        filter.RecordTcpSync(0, 200, 200);
        Program.Assert(!filter.EvaluateUdpMove(10, 100, 100, dropEnabled: true, 1000, out _, out _, out _, out _, out _, out _), "syncSeq=0 不应拦截 UDP");

        // 记录 TCP syncSeq=100 @ (500, 500)
        filter.RecordTcpSync(100, 500, 500);
        // 过期包 seq=99 @ (490, 500) -> 潜在回跳 10px，首次立即记录日志，开启过滤则丢弃
        var drop1 = filter.EvaluateUdpMove(99, 490, 500, dropEnabled: true, 2000, out var jump1, out var sSeq1, out var sx1, out var sy1, out var log1, out var sup1);
        Program.Assert(drop1 && Math.Abs(jump1 - 10.0) < 0.01 && sSeq1 == 100 && sx1 == 500 && sy1 == 500 && log1 && sup1 == 0, "过期 UDP seq=99 应被拦截并触发 >3px 即时日志");

        // 1s 内第二条过期包 seq=100 @ (480, 500) -> 被限流不立即打印
        var drop2 = filter.EvaluateUdpMove(100, 480, 500, dropEnabled: true, 2500, out var jump2, out _, out _, out _, out var log2, out _);
        Program.Assert(drop2 && Math.Abs(jump2 - 20.0) < 0.01 && !log2, "1s 内 >3px 过期包日志必须被限流");

        // 1s 后 A/B 关闭开关：仍观测、计入回跳与省略数，但不丢弃
        var drop3 = filter.EvaluateUdpMove(98, 495, 500, dropEnabled: false, 3100, out var jump3, out _, out _, out _, out var log3, out var sup3);
        Program.Assert(!drop3 && Math.Abs(jump3 - 5.0) < 0.01 && log3 && sup3 == 1, "A/B 关闭过滤时应放行但仍统计与报告省略数");

        // 更新包 seq=101 正常放行
        var drop4 = filter.EvaluateUdpMove(101, 510, 500, dropEnabled: true, 3200, out _, out _, out _, out _, out _, out _);
        Program.Assert(!drop4, "严格大于 syncSeq 的 UDP 包必须正常放行");

        var stats = filter.GetStatsSnapshot();
        Program.Assert(stats.StaleCount == 3 && stats.DroppedCount == 2 && stats.JumpOver3Count == 3 && Math.Abs(stats.MaxJumpPx - 20.0) < 0.01,
            $"过期 UDP 统计不匹配: {stats}");
    }

    private static void SystemInputBridgeAtomicMoveAndButton()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sink = new RecordingInputSink();
        Span<byte> buf = stackalloc byte[WindowsSystemInputBridge.CommandSize];
        WindowsSystemInputBridge.EncodeMoveAndButton(buf, 888, 444, new(KvmMouseButtons.Left, true));
        WindowsSystemInputBridge.DispatchDecoded(buf, sink, out var stop);
        Program.Assert(!stop && sink.Events.Count == 1 && sink.Events[0] == "MB:888,444:Left:1",
            $"OpMoveAndButton 应原子调用一次，实际: {string.Join(", ", sink.Events)}");

        // 批量分发中，OpMoveAndButton 应覆盖其前合并的普通 Move，避免多余定位
        sink.Events.Clear();
        var batch = new byte[WindowsSystemInputBridge.CommandSize * 3];
        var span = batch.AsSpan();
        WindowsSystemInputBridge.EncodeMove(span.Slice(0, 12), 100, 100);
        WindowsSystemInputBridge.EncodeMove(span.Slice(12, 12), 200, 200);
        WindowsSystemInputBridge.EncodeMoveAndButton(span.Slice(24, 12), 300, 300, new(KvmMouseButtons.Left, true));
        WindowsSystemInputBridge.DispatchBatch(batch, sink, out var stop2);
        Program.Assert(!stop2 && sink.Events.Count == 1 && sink.Events[0] == "MB:300,300:Left:1",
            $"OpMoveAndButton 应覆盖前序合并 Move，实际: {string.Join(", ", sink.Events)}");
    }

    private static void UdpMouseSendCurrentSeqMatchesReceived()
    {
        var p1 = TempTrust();
        var p2 = TempTrust();
        try
        {
            var serverTrust = new HubTrustStore(p1, useDpapi: false);
            var clientTrust = new HubTrustStore(p2, useDpapi: false);
            clientTrust.AdoptClusterKey(serverTrust.ExportMasterKey());

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            KvmSecureChannel? sCh = null;
            KvmSecureChannel? cCh = null;
            TcpClient? accepted = null;
            TcpClient? cli = null;
            var sTask = Task.Run(async () =>
            {
                accepted = await listener.AcceptTcpClientAsync();
                sCh = await KvmSecureChannel.ServerHandshakeAsync(accepted.GetStream(), serverTrust, CancellationToken.None);
            });
            var cTask = Task.Run(async () =>
            {
                cli = new TcpClient();
                await cli.ConnectAsync(IPAddress.Loopback, port);
                cCh = await KvmSecureChannel.ClientHandshakeAsync(cli.GetStream(), clientTrust, CancellationToken.None);
            });
            Task.WaitAll([sTask, cTask], TimeSpan.FromSeconds(10));

            using (accepted)
            using (cli)
            using (sCh!)
            using (cCh!)
            using (var sUdp = sCh.CreateUdpMouseChannel(bindPort: 0))
            using (var cUdp = cCh.CreateUdpMouseChannel(bindPort: 0, remoteEndPoint: new IPEndPoint(IPAddress.Loopback, sUdp.LocalPort)))
            {
                // 直接绑定回环接收端
                sUdp.SetRemoteEndPoint(new IPEndPoint(IPAddress.Loopback, cUdp.LocalPort));
                Program.Assert(sUdp.LastSentMouseMoveSeq == 0, "未发送 MouseMove 前序号应为 0");
                sUdp.Send(KvmUdpMousePacketType.Probe, 0, 0);
                Program.Assert(sUdp.LastSentMouseMoveSeq == 0, "Probe 不应推进 LastSentMouseMoveSeq");
                Program.Assert(cUdp.TryReceiveBlocking(out var pt, out _, out _, out _, out var pSeq) && pt == KvmUdpMousePacketType.Probe && pSeq == 1, "Probe 应收到 seq=1");

                var curX = 777;
                var curY = 333;
                var ok = sUdp.SendCurrent(KvmUdpMousePacketType.MouseMove, () => (true, curX, curY), out var sx, out var sy);
                Program.Assert(ok && sx == 777 && sy == 333 && sUdp.LastSentMouseMoveSeq == 2, "SendCurrent 应发送最新坐标并更新 LastSentMouseMoveSeq=2");
                Program.Assert(cUdp.TryReceiveBlocking(out var mt, out var rx, out var ry, out _, out var mSeq) && mt == KvmUdpMousePacketType.MouseMove && rx == 777 && ry == 333 && mSeq == 2,
                    "收包坐标与 seq 必须与 SendCurrent 一致");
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

    private static void AdaptiveMouseSendIntervalByRtt()
    {
        Program.Assert(NativeKvmEngine.ComputeMinMouseSendIntervalMs(0.5) == 2, "RTT 0.5ms 应使用 2ms 有线节奏");
        Program.Assert(NativeKvmEngine.ComputeMinMouseSendIntervalMs(1.5) == 2, "RTT 1.5ms 边界应使用 2ms 有线节奏");
        Program.Assert(NativeKvmEngine.ComputeMinMouseSendIntervalMs(1.51) == 4, "RTT > 1.5ms 应切换至 4ms Wi-Fi 节奏");
        Program.Assert(NativeKvmEngine.ComputeMinMouseSendIntervalMs(5.5) == 4, "Wi-Fi RTT 5.5ms 应使用 4ms 节奏");
        Program.Assert(NativeKvmEngine.ComputeMinMouseSendIntervalMs(0) == 4, "未测得 RTT (0) 应保守使用 4ms 节奏");
        Program.Assert(NativeKvmEngine.ComputeMinMouseSendIntervalMs(-1) == 4, "异常负 RTT 应使用 4ms 节奏");
        Program.Assert(NativeKvmEngine.ComputeMinMouseSendIntervalMs(double.NaN) == 4, "NaN RTT 应使用 4ms 节奏");
        Program.Assert(NativeKvmEngine.ComputeMinMouseSendIntervalMs(double.PositiveInfinity) == 4, "Infinity RTT 应使用 4ms 节奏");
        Program.Assert(NativeKvmEngine.ComputePacingSleepMs(3.5, 4) == 3, "4ms 节奏剩余 3.5ms 应休眠 3ms");
        Program.Assert(NativeKvmEngine.ComputePacingSleepMs(0.8, 4) == 0, "剩余 <1ms 不应休眠");
        Program.Assert(NativeKvmEngine.ComputePacingSleepMs(1.2, 2) == 1, "2ms 节奏剩余 1.2ms 应休眠 1ms");
        Program.Assert(NativeKvmEngine.ComputePacingSleepMs(10.0, 4) == 4, "休眠上限不应超过 minIntervalMs");
        Program.Assert(NativeKvmEngine.ComputePacingSleepMs(double.NaN, 4) == 0, "NaN 剩余时间应返回 0");
    }

    private static void ScreenMetricsRoundTrip()
    {
        var expected = new KvmScreenMetrics(-1920, -120, 3840, 1200);
        var encoded = KvmSecureChannel.EncodeMetrics(expected);
        Program.Assert(encoded.Length == 16, $"ScreenMetrics 载荷必须为 16 字节，实际 {encoded.Length}");
        var decoded = KvmSecureChannel.DecodeMetrics(encoded);
        Program.Assert(decoded == expected, $"ScreenMetrics 解码不匹配: {decoded}");

        var p1 = TempTrust();
        var p2 = TempTrust();
        try
        {
            var serverTrust = new HubTrustStore(p1, useDpapi: false);
            var clientTrust = new HubTrustStore(p2, useDpapi: false);
            clientTrust.AdoptClusterKey(serverTrust.ExportMasterKey());

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            KvmFrame? received = null;

            var sTask = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                using var sCh = await KvmSecureChannel.ServerHandshakeAsync(accepted.GetStream(), serverTrust, CancellationToken.None);
                received = sCh.ReceiveSync();
            });
            var cTask = Task.Run(async () =>
            {
                using var cli = new TcpClient();
                await cli.ConnectAsync(IPAddress.Loopback, port);
                using var cCh = await KvmSecureChannel.ClientHandshakeAsync(cli.GetStream(), clientTrust, CancellationToken.None);
                cCh.SendSync(KvmPacketType.ScreenMetrics, encoded);
            });
            Task.WaitAll([sTask, cTask], TimeSpan.FromSeconds(10));

            Program.Assert(received is { Type: KvmPacketType.ScreenMetrics } f && f.Payload.Length == 16
                && KvmSecureChannel.DecodeMetrics(f.Payload) == expected,
                "经加密通道 ReceiveSync 收到的 ScreenMetrics 必须完整保留 16 字节边界");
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

    private static void FullStackSoakZeroErrorAndNoSnapBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        var router = new KvmRouter("Desktop-Lin");
        router.UpdateTopology("Desktop-Lin", BuildSampleDoc());
        var enter = router.EvaluateLocalMotion(2559, 540);
        Program.Assert(enter.Kind == KvmRouteActionKind.EnterPeer, "应进入对端屏幕 qingxian");
        var center = router.EvaluateRemoteDelta(900, 0);
        Program.Assert(center.Kind == KvmRouteActionKind.MovePeer, "应移至对端屏幕内部");

        var staleFilter = new NativeKvmEngine.KvmStaleUdpFilter();
        var sink = new RecordingInputSink();
        var rng = new Random(20261224);

        const double scale = 0.75;
        double fracDx = 0, fracDy = 0;
        var dirX = 1;
        var dirY = 1;
        uint udpSeq = 0;
        uint lastAcceptedUdpSeq = 0;
        int lastInjectedX = center.TargetX;
        int lastInjectedY = center.TargetY;
        int droppedMoves = 0;
        int staleBlocked = 0;
        int backwardSnapBacks = 0;
        int oooRegressions = 0;
        int clicks = 0;
        int movesSent = 0;
        var burstQueue = new List<(uint Seq, int X, int Y)>();
        var pipeBatch = new List<byte>();
        var cmd12 = new byte[WindowsSystemInputBridge.CommandSize];

        void FlushPipe()
        {
            if (pipeBatch.Count == 0) return;
            WindowsSystemInputBridge.DispatchBatch(pipeBatch.ToArray(), sink, out _);
            pipeBatch.Clear();
        }

        void DeliverUdp(uint seq, int x, int y)
        {
            if (seq <= lastAcceptedUdpSeq) { oooRegressions++; return; }
            var dropStale = staleFilter.EvaluateUdpMove(seq, x, y, dropEnabled: true, nowTickMs: 10_000 + seq,
                out var jumpPx, out _, out _, out _, out _, out _);
            if (dropStale)
            {
                staleBlocked++;
                return;
            }
            lastAcceptedUdpSeq = seq;
            lastInjectedX = x;
            lastInjectedY = y;
            WindowsSystemInputBridge.EncodeMove(cmd12, x, y);
            pipeBatch.AddRange(cmd12);
        }

        for (var i = 1; i <= 2000; i++)
        {
            // 保持在对端内部来回小幅移动（近边反向，避免穿回本机）
            var (curX, curY) = router.RemoteCursor;
            if (curX < 200) dirX = 1;
            else if (curX > 1700) dirX = -1;
            if (curY < 150) dirY = 1;
            else if (curY > 930) dirY = -1;
            var rawDx = dirX * rng.Next(1, 5);
            var rawDy = dirY * rng.Next(0, 4);
            fracDx += rawDx * scale;
            fracDy += rawDy * scale;
            var sdx = (int)Math.Truncate(fracDx);
            var sdy = (int)Math.Truncate(fracDy);
            fracDx -= sdx;
            fracDy -= sdy;
            if (sdx != 0 || sdy != 0)
            {
                var step = router.EvaluateRemoteDelta(sdx, sdy);
                Program.Assert(step.Kind == KvmRouteActionKind.MovePeer, $"第 {i} 步应保持在对端，实际 {step.Kind}");
            }

            var (tx, ty) = router.RemoteCursor;
            udpSeq++;
            movesSent++;
            var simulatedDrop = (i % 200 == 17); // 0.5% 丢包
            if (simulatedDrop)
            {
                droppedMoves++;
            }
            else if (i % 20 == 19)
            {
                // 模拟 60ms Wi-Fi 突发滞留：暂存到 burstQueue，等点击前 TCP sync 后再迟到投递
                burstQueue.Add((udpSeq, tx, ty));
            }
            else if (i % 20 != 0)
            {
                DeliverUdp(udpSeq, tx, ty);
            }

            // 每 20 步发一次快速点击（共 100 次）
            if (i % 20 == 0)
            {
                clicks++;
                // 模拟 TCP 点击前同步 12B 载荷（附带当前已发最新 udpSeq）
                var tcpPayload = KvmSecureChannel.EncodeMouseMoveWithSync(tx, ty, udpSeq);
                var (sx, sy, hasSync, sSeq) = KvmSecureChannel.DecodeMouseMoveSync(tcpPayload);
                Program.Assert(hasSync && sSeq == udpSeq, "TCP 点击前同步载荷必须携带最新 udpSeq");
                staleFilter.RecordTcpSync(sSeq, sx, sy);

                // 原子 OpMoveAndButton 写入管道
                WindowsSystemInputBridge.EncodeMoveAndButton(cmd12, sx, sy, new(KvmMouseButtons.Left, true));
                pipeBatch.AddRange(cmd12);
                lastInjectedX = sx;
                lastInjectedY = sy;
                FlushPipe();

                // 点击完成后迟到的旧 UDP 突发帧到达 -> 必须全部被 staleFilter 拦截且不得发生回跳
                var afterClickX = lastInjectedX;
                var afterClickY = lastInjectedY;
                foreach (var (bSeq, bx, by) in burstQueue)
                    DeliverUdp(bSeq, bx, by);
                burstQueue.Clear();
                FlushPipe();
                if (lastInjectedX != afterClickX || lastInjectedY != afterClickY)
                    backwardSnapBacks++;
            }
        }

        // 末尾模拟尾帧补发，确保即使最后 1 帧丢包也能收敛到 0px 误差
        var (finalX, finalY) = router.RemoteCursor;
        udpSeq++;
        DeliverUdp(udpSeq, finalX, finalY);
        FlushPipe();

        Program.Assert(clicks == 100, $"应完成 100 次点击，实际 {clicks}");
        Program.Assert(droppedMoves == 10, $"0.5% 丢包应精确模拟 10 帧丢失，实际 {droppedMoves}");
        Program.Assert(staleBlocked == 100, $"迟到的 100 帧过期 UDP 必须全部被拦截，实际 {staleBlocked}");
        Program.Assert(backwardSnapBacks == 0, $"点击后发生回跳次数必须为 0，实际 {backwardSnapBacks}");
        Program.Assert(oooRegressions == 0, $"乱序回退次数必须为 0，实际 {oooRegressions}");
        Program.Assert(sink.LastMove == (finalX, finalY) && lastInjectedX == finalX && lastInjectedY == finalY,
            $"最终位移误差必须为 0px: expected=({finalX},{finalY}) actual=({lastInjectedX},{lastInjectedY}) sink={sink.LastMove}");

        // 校验 4 帧尾帧窗口 [+6, +16, +38, +60] 合计 120ms >= 100ms，足以覆盖实测 89ms AP 抖动窗
        var tailSpanMs = NativeKvmEngine.TailResendDelaysMs.Sum();
        Program.Assert(NativeKvmEngine.TailResendDelaysMs.Length == 4
                       && NativeKvmEngine.TailResendDelaysMs[0] == 6
                       && NativeKvmEngine.TailResendDelaysMs[1] == 16
                       && NativeKvmEngine.TailResendDelaysMs[2] == 38
                       && NativeKvmEngine.TailResendDelaysMs[3] == 60
                       && tailSpanMs >= 100,
            $"尾帧补发窗口应为 [6,16,38,60] (合计 120ms)，实际 [{string.Join(',', NativeKvmEngine.TailResendDelaysMs)}] (合计 {tailSpanMs}ms)");
        Program.Assert(movesSent == 2000, "应发送全部 2000 帧");
    }

    private static void PeerLockScreenZeroActiveMonitorsPreserved()
    {
        var activePeer = new SharedMonitor("qingxian", "peer-1", "V2719", 1707, 0, 0, 0, 2560, 1440, true, false, true, WindowsScalePercent: 100);
        var inactiveVirtual = new SharedMonitor("qingxian", "peer-vdd", "Parsec 虚拟副屏 #1", 1707, 0, 0, 0, 1920, 1080, false, true, false, WindowsScalePercent: 100);
        var existingActive = new List<SharedMonitor> { activePeer };
        var existingEmpty = new List<SharedMonitor>();

        // 锁屏/DPMS 休眠时对端仅回报未激活的虚拟屏或空列表，不得覆盖已有活跃屏
        Program.Assert(!SharedDisplayLayout.ShouldMergePeerMonitors(null, existingActive), "null 列表不得合并");
        Program.Assert(!SharedDisplayLayout.ShouldMergePeerMonitors([], existingActive), "空列表不得覆盖已有活跃屏");
        Program.Assert(!SharedDisplayLayout.ShouldMergePeerMonitors([inactiveVirtual], existingActive),
            "对端锁屏/休眠仅剩非活跃屏时必须保留已有活跃对端屏");

        // 对端恢复活跃或之前无活跃屏时正常合并
        Program.Assert(SharedDisplayLayout.ShouldMergePeerMonitors([activePeer, inactiveVirtual], existingActive),
            "包含活跃屏的新快照必须正常合并");
        Program.Assert(SharedDisplayLayout.ShouldMergePeerMonitors([inactiveVirtual], existingEmpty),
            "此前无活跃屏时允许合并初始快照");
    }

    private static void KvmRouterFallsBackToRememberedPeerMonitorsWhenSleeping()
    {
        var router = new KvmRouter("Desktop-Lin");
        // 模拟 Desktop-Lin 重启或对端锁屏休眠：Monitors 中 qingxian 只有未激活虚拟屏，但 RememberedMonitors 里保留了 V2719
        var sleepingDoc = new SharedDisplayDocument
        {
            Server = "Desktop-Lin",
            Monitors =
            [
                new SharedMonitor("Desktop-Lin", "local-1", "内屏", 0, 0, 0, 0, 2560, 1600, true, false, true, WindowsScalePercent: 150),
                new SharedMonitor("qingxian", "peer-vdd", "Parsec 虚拟副屏 #1", 1707, 0, 0, 0, 1920, 1080, false, true, false, WindowsScalePercent: 100)
            ],
            RememberedMonitors =
            [
                new SharedMonitor("qingxian", "peer-1", "V2719", 1707, 0, 0, 0, 1920, 1080, true, false, true, WindowsScalePercent: 100)
            ]
        };

        router.UpdateTopology("Desktop-Lin", sleepingDoc);
        var enter = router.EvaluateLocalMotion(2559, 800);
        Program.Assert(enter.Kind == KvmRouteActionKind.EnterPeer && enter.TargetOwner == "qingxian",
            $"对端锁屏休眠时应回退到 RememberedMonitors 允许穿屏唤醒，实际 {enter.Kind} ({enter.TargetOwner})");
        Program.Assert(enter.TargetX == 4 && Math.Abs(enter.TargetY - 533) <= 5,
            $"回退路由入屏坐标异常: ({enter.TargetX},{enter.TargetY})");
    }

    private static void SystemInputBridgeScreenEnterRoundTripAndBatchOrder()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sink = new RecordingInputSink();
        Span<byte> cmd = stackalloc byte[WindowsSystemInputBridge.CommandSize];
        WindowsSystemInputBridge.EncodeScreenEnter(cmd, 123, 456);
        WindowsSystemInputBridge.DispatchDecoded(cmd, sink, out var shutdown);
        Program.Assert(!shutdown && sink.LastEnter == (123, 456) && sink.Events.Count == 1 && sink.Events[0] == "E:123,456",
            $"OpScreenEnter 单条解码异常: {string.Join(", ", sink.Events)}");

        // 批次中前序待合并的 OpMoveAbsolute 应被 OpScreenEnter 直接覆盖，随后点击保持顺序
        sink.Events.Clear();
        var batch = new byte[WindowsSystemInputBridge.CommandSize * 4];
        var span = batch.AsSpan();
        WindowsSystemInputBridge.EncodeMove(span.Slice(0, 12), 10, 20);
        WindowsSystemInputBridge.EncodeMove(span.Slice(12, 12), 30, 40);
        WindowsSystemInputBridge.EncodeScreenEnter(span.Slice(24, 12), 50, 60);
        WindowsSystemInputBridge.EncodeButton(span.Slice(36, 12), new(KvmMouseButtons.Left, true));

        WindowsSystemInputBridge.DispatchBatch(batch, sink, out var stop2);
        Program.Assert(!stop2, "正常批次不应触发 shutdown");
        Program.Assert(sink.Events.Count == 2 && sink.Events[0] == "E:50,60" && sink.Events[1] == "B:Left:1",
            $"OpScreenEnter 应覆盖前序移动并先于点击执行，实际: {string.Join(" -> ", sink.Events)}");
    }

    private sealed class RecordingInputSink : IWindowsInputSink
    {
        public bool SupportsSecureDesktop => true;
        public (int X, int Y) LastEnter;
        public (int X, int Y) LastMove;
        public KvmMouseButtonPacket LastButton;
        public (short Dx, short Dy) LastWheel;
        public KvmKeyPacket LastKey;
        public int ReleaseCount;
        public List<string> Events { get; } = [];
        public void OnScreenEnter(int x, int y) { LastEnter = (x, y); LastMove = (x, y); Events.Add($"E:{x},{y}"); }
        public void MoveMouseAbsolute(int x, int y) { LastMove = (x, y); Events.Add($"M:{x},{y}"); }
        public void SendMouseButton(KvmMouseButtonPacket packet) { LastButton = packet; Events.Add($"B:{packet.Button}:{(packet.Down ? 1 : 0)}"); }
        public void MoveAndMouseButton(int x, int y, KvmMouseButtonPacket packet) { LastMove = (x, y); LastButton = packet; Events.Add($"MB:{x},{y}:{packet.Button}:{(packet.Down ? 1 : 0)}"); }
        public void SendMouseWheel(short dx, short dy) { LastWheel = (dx, dy); Events.Add($"W:{dx},{dy}"); }
        public void SendKey(KvmKeyPacket key) { LastKey = key; Events.Add($"K:{key.VirtualKey}:{(key.Down ? 1 : 0)}"); }
        public void ReleaseAll() { ReleaseCount++; Events.Add("R"); }
        public void Dispose() { }
    }
}
