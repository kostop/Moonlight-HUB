using MoonlightHub.Core;

namespace MoonlightHub.Tests;

internal static class SunshineLogTests
{
    public static void AddTo(List<(string Name, Action Run)> tests)
    {
        tests.Add(("Sunshine 日志最后事件为断开时返回未连接", () =>
        {
            const string log = "CLIENT CONNECTED\n...\nCLIENT DISCONNECTED\n";
            Program.Assert(SunshineInstanceManager.ParseLastClientConnection(log) == false, "最后断开事件未被识别");
        }));

        tests.Add(("Sunshine 日志最后事件为连接时返回已连接", () =>
        {
            const string log = "CLIENT DISCONNECTED\n...\nCLIENT CONNECTED\n";
            Program.Assert(SunshineInstanceManager.ParseLastClientConnection(log) == true, "最后连接事件未被识别");
        }));

        tests.Add(("Sunshine 日志没有连接事件时返回未知", () =>
        {
            Program.Assert(SunshineInstanceManager.ParseLastClientConnection("no client events") == null, "无事件时不应猜测状态");
        }));

        tests.Add(("重连瞬间旧会话断开时仍保持已连接状态（防止误停虚拟副屏）", () =>
        {
            const string log = "New streaming session started [active sessions: 2]\nCLIENT CONNECTED\nCLIENT DISCONNECTED\n";
            Program.Assert(SunshineInstanceManager.ParseLastClientConnection(log) == true, "还有 1 个活跃会话时不应误判为空闲");
        }));

        tests.Add(("重连后两个会话全部断开时返回未连接", () =>
        {
            const string log = "New streaming session started [active sessions: 2]\nCLIENT CONNECTED\nCLIENT DISCONNECTED\nCLIENT DISCONNECTED\n";
            Program.Assert(SunshineInstanceManager.ParseLastClientConnection(log) == false, "全部会话断开后应返回未连接");
        }));

        tests.Add(("日志被超过 200KB WSASendMsg 刷屏后仍准确识别在线会话", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                var spam = string.Concat(Enumerable.Repeat("[2026-12-24 20:16:13.346]: Warning: WSASendMsg() failed: 10022\n", 4000));
                Program.Assert(spam.Length > 200 * 1024, "刷屏载荷应大于 200KB");
                File.WriteAllText(path, "New streaming session started [active sessions: 1]\nCLIENT CONNECTED\n" + spam);
                var filtered = SunshineInstanceManager.ReadFilteredTail(path);
                Program.Assert(SunshineInstanceManager.ParseLastClientConnection(filtered) == true, "刷屏噪音不得把 CLIENT CONNECTED 挤出窗口");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }));

        tests.Add(("USB 切 Wi-Fi 重叠会话夹杂超过 200KB 刷屏且旧会话断开后仍返回已连接", () =>
        {
            var path = Path.GetTempFileName();
            try
            {
                var spam = string.Concat(Enumerable.Repeat("[2026-12-24 20:16:13.346]: Warning: WSASendMsg() failed: 10022\n", 4000));
                File.WriteAllText(path,
                    "New streaming session started [active sessions: 1]\nCLIENT CONNECTED\n"
                    + "New streaming session started [active sessions: 2]\n"
                    + spam
                    + "CLIENT DISCONNECTED\n");
                var filtered = SunshineInstanceManager.ReadFilteredTail(path);
                Program.Assert(SunshineInstanceManager.ParseLastClientConnection(filtered) == true, "旧 USB 会话断开后 Wi-Fi 会话仍在线");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }));

        tests.Add(("独立传输层存活时 ProfileEngine.IsInstanceStreaming 始终返回 true", () =>
        {
            var settings = new HubSettings { Instances = [new InstanceSpec { Id = 1, Port = 47989 }] };
            var state = new HubState();
            using var vdd = new ParsecVdd();
            var instances = new SunshineInstanceManager(settings);
            var engine = new ProfileEngine(settings, state, vdd, instances);
            Program.Assert(!engine.IsInstanceStreaming(1), "无传输存活且实例未在串流时应为 false");
            engine.AttachTransportAliveCheck(id => id == 1);
            Program.Assert(engine.IsInstanceStreaming(1), "平板硬件光标回执存活时必须返回 true，防止误停副屏");
        }));
    }
}
