using System.Text.RegularExpressions;

namespace MoonlightHub.Core;

/// <summary>Operations that need administrator rights; the hub re-launches itself with "--elevated &lt;op&gt;".</summary>
public static class ElevatedOps
{
    private static int RunDeviceCommand(string action, string instance)
    {
        var (code, output) = ProcessUtil.Run("pnputil.exe", $"{action} \"{instance}\"", 60000);
        Log.Info($"[elevated] pnputil {action} {instance} => {code}: {output.Replace(Environment.NewLine, " ")}");
        return code;
    }

    /// <param name="expectedId">提权前识别出的 Parsec 实例，不能用枚举顺序推断。</param>
    /// <param name="manual">只有用户明确重启才允许启用原本已禁用的设备。</param>
    /// <param name="query">每一步操作前重新按硬件 ID 查询，防止热插拔后实例编号被复用。</param>
    /// <param name="run">对已核实的设备执行命令，保留原始退出码。</param>
    /// <param name="wait">等待设备重新枚举。</param>
    internal static int RestartParsecAdapter(string expectedId, bool manual, Func<ParsecVdd.DeviceState> query,
        Func<string, string, int> run, Action<int> wait)
    {
        bool Matches(ParsecVdd.DeviceState device) => device.Verified &&
            string.Equals(device.InstanceId, expectedId, StringComparison.OrdinalIgnoreCase);

        var state = query();
        if (!Matches(state)) return 1168;
        if (state.Health == ParsecVdd.DeviceHealth.Disabled)
            return manual ? run("/enable-device", state.InstanceId) : 1058;

        var code = run("/restart-device", state.InstanceId);
        if (code != 0) return code;
        wait(1500);
        state = query();
        if (!Matches(state)) return 1168;
        if (state.Health == ParsecVdd.DeviceHealth.Ok) return 0;
        if (state.Health == ParsecVdd.DeviceHealth.Disabled) return 1058;

        // 仅在重启已执行但驱动仍报故障时，尝试原有的禁用/启用恢复。
        code = run("/disable-device", state.InstanceId);
        if (code != 0) return code;
        wait(1500);
        state = query();
        return Matches(state) ? run("/enable-device", state.InstanceId) : 1168;
    }

    public static int Run(string[] args)
    {
        if (args.Length == 0) return 1;
        try
        {
            switch (args[0])
            {
                case "add-parsec-mode":
                    {
                        var m = Regex.Match(args.Length > 1 ? args[1] : string.Empty, @"^(\d+)x(\d+)@(\d+)$");
                        if (!m.Success) return 1;
                        var (ok, msg) = ParsecModes.WriteElevated(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
                        Log.Info("[elevated] add-parsec-mode: " + msg);
                        return ok ? 0 : 2;
                    }
                case "update-parsec-mode":
                    {
                        var m = Regex.Match(args.Length > 2 ? args[2] : string.Empty, @"^(\d+)x(\d+)@(\d+)$");
                        if (!m.Success || !int.TryParse(args[1], out var index)) return 1;
                        var (ok, msg) = ParsecModes.Update(index, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
                        Log.Info("[elevated] update-parsec-mode: " + msg);
                        return ok ? 0 : 2;
                    }
                case "remove-parsec-mode":
                    {
                        if (args.Length < 2 || !int.TryParse(args[1], out var index)) return 1;
                        var (ok, msg) = ParsecModes.Remove(index);
                        Log.Info("[elevated] remove-parsec-mode: " + msg);
                        return ok ? 0 : 2;
                    }
                case "restart-parsec-adapter":
                    return args.Length != 3 ? 1168 : RestartParsecAdapter(args[1], args[2] == "manual",
                        ParsecVdd.QueryDeviceState, RunDeviceCommand, Thread.Sleep);
                case "install-idd-driver":
                    {
                        var (ok, msg) = new IddVirtualDisplayBackend().Install();
                        Log.Info("[elevated] install-idd-driver: " + msg);
                        return ok ? 0 : 2;
                    }
                case "install-parsec-driver":
                    {
                        var (ok, msg) = ParsecVdd.InstallDriver();
                        Log.Info("[elevated] install-parsec-driver: " + msg);
                        return ok ? 0 : 2;
                    }
                case "disable-fast-startup":
                    {
                        var (code, output) = ProcessUtil.Run("reg.exe", @"add ""HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power"" /v HiberbootEnabled /t REG_DWORD /d 0 /f", 15000);
                        Log.Info($"[elevated] disable-fast-startup => {code}: {output.Replace(Environment.NewLine, " ")}");
                        return code == 0 ? 0 : 2;
                    }
                case "disable-legacy-tasks":
                    {
                        var allOk = true;
                        foreach (var name in TaskSchedulerHelper.LegacyTaskNames)
                        {
                            if (!TaskSchedulerHelper.Query(name).Exists) continue;
                            TaskSchedulerHelper.End(name);
                            var r = TaskSchedulerHelper.Disable(name);
                            Log.Info($"[elevated] disable {name}: {(r.Ok ? "ok" : r.Message)}");
                            allOk &= r.Ok;
                        }
                        return allOk ? 0 : 2;
                    }
                case "enable-legacy-tasks":
                    {
                        var allOk = true;
                        foreach (var name in new[] { "Moonlight Parsec Display Controller", "Sunshine Connection Guard", "Sunshine User Session" })
                        {
                            if (!TaskSchedulerHelper.Query(name).Exists) continue;
                            var r = TaskSchedulerHelper.Enable(name);
                            allOk &= r.Ok;
                        }
                        return allOk ? 0 : 2;
                    }
                default:
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Log.Error("[elevated] 操作失败", ex);
            return 3;
        }
    }
}
