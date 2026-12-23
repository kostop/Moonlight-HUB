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
    }
}
