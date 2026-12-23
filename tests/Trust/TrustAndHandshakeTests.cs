using System.Security.Cryptography;
using System.Text.Json.Nodes;
using MoonlightHub.Core;

namespace MoonlightHub.Tests;

internal static class TrustAndHandshakeTests
{
    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    /// <summary>注册统一密钥库、6 位牵手协议与多通道投屏信任合并的纯内存测试。</summary>
    /// <param name="tests">全局测试列表。</param>
    internal static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("统一主密钥经 HKDF 派生出独立子密钥，轮换后指纹与全部子密钥同步更新", DerivesDistinctSubKeysAndRotates));
        tests.Add(("6 位一次性牵手码端到端交换统一主密钥并建立双向信任", FullSixDigitHandshakeSynchronizesKey));
        tests.Add(("错误牵手码拒绝认证并在连续失败 5 次后自动锁定会话", RejectsWrongCodeAndLocksOutAfterFiveFailures));
        tests.Add(("已消费或过期的牵手会话拒绝重放", RejectsReplayedOrExpiredSession));
        tests.Add(("牵手口令 mhub://IP:码 格式化与解析正确", ParsesAndFormatsInviteStrings));
        tests.Add(("跨通道同步投屏客户端证书保留各通道独立 uniqueid 与凭据", SyncsStreamingClientsWithoutClobberingUniqueId));
    }

    private static string TempPath(string name) =>
        Path.Combine(Path.GetTempPath(), "moonlight-hub-tests", Guid.NewGuid().ToString("N"), name);

    private static void DerivesDistinctSubKeysAndRotates()
    {
        var path = TempPath("trust.json");
        try
        {
            var store = new HubTrustStore(path, useDpapi: false);
            var fp1 = store.KeyFingerprint;
            var peer1 = store.PeerLinkToken;
            var auth1 = store.KvmAuthKey;
            var cipher1 = store.KvmCipherKey;
            var admin1 = store.StreamingAdminPassword;

            Program.Assert(fp1.Length == 9 && fp1[4] == '-', $"指纹格式异常: {fp1}");
            Program.Assert(!auth1.SequenceEqual(cipher1), "认证密钥与加密密钥必须通过域分离完全不同");
            Program.Assert(store.VerifyPeerLinkToken(peer1), "应通过自身派生的 PeerLink 令牌");
            Program.Assert(store.VerifyPeerLinkToken("legacy-tok", "legacy-tok"), "过渡期应兼容旧旁路令牌");
            Program.Assert(!store.VerifyPeerLinkToken("wrong-tok", "legacy-tok"), "错误令牌必须拒绝");

            var fp2 = store.RotateMasterKey();
            Program.Assert(fp2 != fp1, "轮换后密钥指纹必须改变");
            Program.Assert(store.PeerLinkToken != peer1, "轮换后 PeerLink 令牌必须更新");
            Program.Assert(!store.KvmAuthKey.SequenceEqual(auth1), "轮换后原生 KVM 认证密钥必须更新");
            Program.Assert(store.StreamingAdminPassword != admin1, "轮换后内部串流管理密码必须更新");

            // 重新从磁盘加载，验证持久化一致
            var reloaded = new HubTrustStore(path, useDpapi: false);
            Program.Assert(reloaded.NodeId == store.NodeId && reloaded.KeyFingerprint == fp2, "持久化重载后身份和指纹必须一致");
        }
        finally
        {
            var dir = Path.GetDirectoryName(path);
            if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static void FullSixDigitHandshakeSynchronizesKey()
    {
        var hostPath = TempPath("host-trust.json");
        var joinPath = TempPath("join-trust.json");
        try
        {
            var clock = new FakeClock();
            var hostStore = new HubTrustStore(hostPath, useDpapi: false);
            hostStore.SetDisplayName("Desktop-Lin");
            var joinStore = new HubTrustStore(joinPath, useDpapi: false);
            joinStore.SetDisplayName("qingxian");

            Program.Assert(hostStore.KeyFingerprint != joinStore.KeyFingerprint, "牵手前两台电脑应有各自独立主密钥");

            var hostHs = new HandshakeService(hostStore, clock);
            var joinHs = new HandshakeService(joinStore, clock);

            var session = hostHs.StartSession();
            var clientNonce = RandomNumberGenerator.GetBytes(16);
            var hello = hostHs.HandleHello(new(joinStore.NodeId, joinStore.DisplayName, "Windows", Convert.ToBase64String(clientNonce)));
            Program.Assert(hello.Ok, "第一步挑战响应应成功");

            var (confirmReq, hsKey, clientProof) = joinHs.BuildConfirm(hello, session.Code, clientNonce);
            var confirmResp = hostHs.HandleConfirm(confirmReq, "10.10.3.136");
            Program.Assert(confirmResp.Ok, $"第二步确认应成功，实际：{confirmResp.Message}");

            var (ok, _, peer) = joinHs.CompleteJoin(confirmResp, hsKey, clientProof, hello.SessionId, "10.10.7.33");
            Program.Assert(ok && peer != null, "发起端应成功解密并落盘统一主密钥");

            // 牵手后两台电脑共用完全一致的主密钥、指纹与全部派生子密钥
            Program.Assert(hostStore.KeyFingerprint == joinStore.KeyFingerprint, "牵手后两端密钥指纹必须完全一致");
            Program.Assert(hostStore.PeerLinkToken == joinStore.PeerLinkToken, "牵手后两端 PeerLink 令牌必须一致");
            Program.Assert(hostStore.KvmAuthKey.SequenceEqual(joinStore.KvmAuthKey), "牵手后两端 KVM 认证密钥必须一致");
            Program.Assert(hostStore.KvmCipherKey.SequenceEqual(joinStore.KvmCipherKey), "牵手后两端 KVM 加密密钥必须一致");
            Program.Assert(hostStore.Peers.Count == 1 && hostStore.Peers[0].Name == "qingxian", "主机端应记录已牵手对端");
            Program.Assert(joinStore.Peers.Count == 1 && joinStore.Peers[0].Name == "Desktop-Lin", "加入端应记录已牵手主机");
        }
        finally
        {
            foreach (var p in new[] { hostPath, joinPath })
            {
                var dir = Path.GetDirectoryName(p);
                if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }

    private static void RejectsWrongCodeAndLocksOutAfterFiveFailures()
    {
        var hostPath = TempPath("lock-host.json");
        var joinPath = TempPath("lock-join.json");
        try
        {
            var hostHs = new HandshakeService(new HubTrustStore(hostPath, useDpapi: false), new FakeClock());
            var joinStore = new HubTrustStore(joinPath, useDpapi: false);
            var joinHs = new HandshakeService(joinStore, new FakeClock());

            var session = hostHs.StartSession();
            var wrongCode = session.Code == "000000" ? "111111" : "000000";

            for (var i = 0; i < 5; i++)
            {
                var nonce = RandomNumberGenerator.GetBytes(16);
                var hello = hostHs.HandleHello(new(joinStore.NodeId, "bad-client", "Windows", Convert.ToBase64String(nonce)));
                Program.Assert(hello.Ok, $"第 {i + 1} 次仍应允许挑战");
                var (req, _, _) = joinHs.BuildConfirm(hello, wrongCode, nonce);
                var resp = hostHs.HandleConfirm(req, "10.10.3.99");
                Program.Assert(!resp.Ok, "错误牵手码必须被拒绝");
            }

            Program.Assert(hostHs.ActiveSession == null, "连续失败 5 次后会话必须自动销毁锁定");
            var after = hostHs.HandleHello(new(joinStore.NodeId, "bad-client", "Windows", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))));
            Program.Assert(!after.Ok, "锁定后不得再响应新的挑战");
        }
        finally
        {
            foreach (var p in new[] { hostPath, joinPath })
            {
                var dir = Path.GetDirectoryName(p);
                if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }

    private static void RejectsReplayedOrExpiredSession()
    {
        var hostPath = TempPath("exp-host.json");
        var joinPath = TempPath("exp-join.json");
        try
        {
            var clock = new FakeClock();
            var hostHs = new HandshakeService(new HubTrustStore(hostPath, useDpapi: false), clock);
            var joinStore = new HubTrustStore(joinPath, useDpapi: false);
            var joinHs = new HandshakeService(joinStore, clock);

            // 过期检查
            hostHs.StartSession(TimeSpan.FromMinutes(1));
            clock.Advance(TimeSpan.FromMinutes(2));
            var expiredHello = hostHs.HandleHello(new(joinStore.NodeId, "peer", "Windows", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))));
            Program.Assert(!expiredHello.Ok, "过期牵手会话必须拒绝");

            // 一次性消费检查（防重放）
            var session = hostHs.StartSession();
            var nonce = RandomNumberGenerator.GetBytes(16);
            var hello = hostHs.HandleHello(new(joinStore.NodeId, "peer", "Windows", Convert.ToBase64String(nonce)));
            var (req, _, _) = joinHs.BuildConfirm(hello, session.Code, nonce);
            Program.Assert(hostHs.HandleConfirm(req, "10.10.3.136").Ok, "首次确认应成功");
            Program.Assert(!hostHs.HandleConfirm(req, "10.10.3.136").Ok, "同一确认请求重放必须被拒绝");
        }
        finally
        {
            foreach (var p in new[] { hostPath, joinPath })
            {
                var dir = Path.GetDirectoryName(p);
                if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }

    private static void ParsesAndFormatsInviteStrings()
    {
        var formatted = HandshakeService.FormatInvite("10.10.7.33", "482 917");
        Program.Assert(formatted == "mhub://10.10.7.33:482917", $"口令格式错误: {formatted}");
        Program.Assert(HandshakeService.TryParseInvite(formatted, out var host, out var code) && host == "10.10.7.33" && code == "482917", "标准口令解析失败");
        Program.Assert(HandshakeService.TryParseInvite("10.10.3.136:123 456", out host, out code) && host == "10.10.3.136" && code == "123456", "无前缀带空格口令解析失败");
        Program.Assert(!HandshakeService.TryParseInvite("not-valid", out _, out _), "非法口令不应解析成功");
    }

    private static void SyncsStreamingClientsWithoutClobberingUniqueId()
    {
        var dir = Path.Combine(Path.GetTempPath(), "moonlight-hub-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var s1 = Path.Combine(dir, "ch1.json");
            var s2 = Path.Combine(dir, "ch2.json");
            File.WriteAllText(s1, """
            {
              "username": "hub",
              "root": {
                "uniqueid": "UID-CHANNEL-1",
                "named_devices": [
                  { "name": "iPad-Pro", "cert": "CERT-IPAD", "uuid": "uuid-ipad" }
                ]
              }
            }
            """);
            File.WriteAllText(s2, """
            {
              "username": "hub",
              "root": {
                "uniqueid": "UID-CHANNEL-2",
                "named_devices": [
                  { "name": "Galaxy-Tab", "cert": "CERT-TAB", "uuid": "uuid-tab" }
                ]
              }
            }
            """);

            var (merged, updated) = HandshakeService.SyncStreamingClientTrust([s1, s2]);
            Program.Assert(merged == 2 && updated == 2, $"应合并 2 台设备并更新 2 个通道，实际 merged={merged}, updated={updated}");

            var d1 = JsonNode.Parse(File.ReadAllText(s1))!.AsObject();
            var d2 = JsonNode.Parse(File.ReadAllText(s2))!.AsObject();
            Program.Assert(d1["root"]!["uniqueid"]!.GetValue<string>() == "UID-CHANNEL-1", "通道 1 的 uniqueid 不得被覆盖");
            Program.Assert(d2["root"]!["uniqueid"]!.GetValue<string>() == "UID-CHANNEL-2", "通道 2 的 uniqueid 不得被覆盖");

            var unified = HandshakeService.ReadUnifiedStreamingClients([(1, s1), (2, s2)]);
            Program.Assert(unified.Count == 2 && unified.All(c => c.ChannelIds.Count == 2), "同步后两个通道都应包含全部 2 台已配对设备");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
