namespace MoonlightHub.Core;

internal readonly record struct VddResult(bool Ok, string Message, int? ExitCode = null);

/// <summary>设备操作边界。状态查询不启动外部进程，只有明确的手动重启才允许请求提权。</summary>
internal interface IVddDriver
{
    bool IsOpen { get; }
    bool Faulted { get; }
    bool Elevated { get; }
    bool CanInstall { get; }
    string? LastError { get; }
    ParsecVdd.DeviceState Query();
    bool Open();
    void Close();
    int AddDisplay();
    VddResult Install();
    VddResult Restart(ParsecVdd.DeviceState device, bool manual);
}

/// <summary>同一台 Hub 的启动、守护、方案应用和失效句柄恢复共用一份驱动状态和退避时间。</summary>
internal sealed class VddRecovery(HubSettings settings, IVddDriver driver, TimeProvider clock)
{
    private enum Request { Automatic, FailedAdd, ManualRestart }
    private readonly object _gate = new();
    private DateTimeOffset _probeAt;
    private DateTimeOffset _retryAt;
    private int _failures;
    private VddResult? _failure;
    private ParsecVdd.DeviceState? _device;

    public bool Ready => driver.IsOpen && !driver.Faulted;

    /// <param name="profile">仅主屏不依赖虚拟屏驱动，不能被暂停的恢复任务挡住。</param>
    public bool CanApply(Profile profile) => profile.VirtualCount == 0 || Ready;

    public VddResult EnsureReady() => Recover(Request.Automatic);
    public VddResult RestartManually() => Recover(Request.ManualRestart);

    public int AddDisplay()
    {
        try { return driver.AddDisplay(); }
        catch (InvalidOperationException ex) when (driver.Faulted || !driver.IsOpen)
        {
            // IOCTL 已经尝试重开句柄。后续重启仍须经过同一个开关、身份检查和退避。
            var recovery = Recover(Request.FailedAdd);
            if (!recovery.Ok) throw new InvalidOperationException(recovery.Message, ex);
            return driver.AddDisplay();
        }
    }

    private void Reset()
    {
        _failure = null;
        _failures = 0;
        _retryAt = default;
    }

    private VddResult Block(string reason, int? exitCode = null)
    {
        var result = new VddResult(false, reason, exitCode);
        _failure = result;
        return result;
    }

    /// <param name="request">普通维护、添加虚拟屏失败后的恢复，或用户确认的重启。</param>
    private VddResult Recover(Request request)
    {
        lock (_gate)
        {
            var manual = request == Request.ManualRestart;
            if (request == Request.Automatic && Ready)
            {
                Reset();
                return new(true, "驱动正常");
            }
            if (driver.IsOpen && driver.Faulted) driver.Close();
            var now = clock.GetUtcNow();
            if (!manual && _failure is { } previous && now < _probeAt) return previous;

            // 只比较设备身份、稳定问题码和待重启标记。与设备无关的 PnP 状态位抖动不能解除 1167 / 3010 暂停。
            var state = driver.Query();
            if (manual || _device?.Health != state.Health || _device.Problem != state.Problem ||
                _device.NeedsReboot != state.NeedsReboot ||
                !string.Equals(_device.InstanceId, state.InstanceId, StringComparison.OrdinalIgnoreCase) ||
                _device.Verified != state.Verified) Reset();
            _device = state;
            _probeAt = now.AddSeconds(30);

            var install = state.Health == ParsecVdd.DeviceHealth.Missing && !manual;
            if (!install && !state.Verified) return Block("无法确认 Parsec 设备身份，未操作任何适配器");
            if (state.NeedsReboot)
                return Block(ParsecVdd.PendingRebootMessage, 3010);
            if (!manual && state.Health == ParsecVdd.DeviceHealth.Disabled)
                return Block("Parsec 设备已禁用，自动恢复已暂停，请在虚拟屏页手动启用");
            if (request == Request.Automatic && state.Health == ParsecVdd.DeviceHealth.Ok && driver.Open())
            {
                Reset();
                return new(true, "已打开 Parsec VDD");
            }
            if (!manual && _failure is { } failure)
            {
                if (failure.ExitCode is 1167 or 3010) return failure;
                if (now < _retryAt)
                {
                    if (_retryAt < _probeAt) _probeAt = _retryAt;
                    return failure;
                }
            }
            if (install && (!settings.AutoInstallDriver || !driver.CanInstall)) return Block("未安装 Parsec 驱动");
            if (!install && !manual && !settings.AutoRestartAdapter) return Block("Parsec 适配器自动重启已关闭");
            if (!manual && !driver.Elevated) return Block("恢复 Parsec 驱动需要管理员权限");

            if (driver.IsOpen) driver.Close();
            var result = install ? driver.Install() : driver.Restart(state, manual);
            if (result.Ok && driver.Open())
            {
                Reset();
                return result;
            }
            if (result.Ok) result = new(false, driver.LastError ?? "Parsec VDD 重新打开失败");
            _failure = result;
            // 安装保留 15 分钟间隔；临时故障从 20 秒开始退避，最多 10 分钟。
            var seconds = install ? 900 : Math.Min(600, 20 << Math.Min(_failures, 5));
            _failures++;
            now = clock.GetUtcNow();
            _retryAt = now.AddSeconds(seconds);
            _probeAt = now.AddSeconds(result.ExitCode is 1167 or 3010 ? 30 : Math.Min(30, seconds));
            return result;
        }
    }
}
