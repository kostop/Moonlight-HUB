using System.Diagnostics;
using System.Net;

namespace MoonlightHub.Core;

/// <summary>A tablet dropped its stream while its virtual display (and the windows on it) are still there.</summary>
public sealed record StandbyPrompt(int InstanceId, int Slot, string InstanceName, DateTime DisconnectedUtc);

/// <summary>
/// Asks before a virtual display is switched off after its Moonlight client disconnected (Extend profiles with stand-by).
/// Sunshine keeps the session and the display when a connection drops (dd_config_revert_on_disconnect is off for these
/// profiles); a few seconds after a disconnect this raises <see cref="Requested"/> if the session is still open (a proper
/// "quit" in Moonlight ends the session and Sunshine switches the display off by itself). The question is withdrawn
/// (<see cref="Resolved"/>) when the tablet reconnects, the session ends or the display goes away.
/// </summary>
public sealed class StandbyPrompter : IDisposable
{
    private readonly HubSettings _settings;
    private readonly SunshineInstanceManager _instances;
    private readonly ProfileEngine _engine;
    private readonly Func<Profile?> _profile;
    private readonly Func<int, bool> _isTransportAlive;
    private readonly Dictionary<int, StandbyPrompt> _pending = new();
    private readonly Dictionary<int, int> _connGen = new();
    private readonly Dictionary<int, bool> _lastConnected = new();
    internal static readonly TimeSpan FastScreenOffSuppressDuration = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan FastScreenOffDedupWindow = TimeSpan.FromSeconds(2);
    private const int FastScreenOffAntiBounceMs = 250;
    private const int FastScreenOffRevertPollMs = 150;
    private const int FastScreenOffRevertMaxWaitMs = 700;

    private readonly Dictionary<int, DateTime> _suppressedUntilUtc = new();
    private readonly HashSet<int> _fastStandbyInFlight = new();
    private readonly Dictionary<int, DateTime> _fastStandbyLastTriggerUtc = new();
    private DateTime _allSuppressedUntilUtc = DateTime.MinValue;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();

    /// <summary>A prompt should be shown for this instance.</summary>
    public event Action<StandbyPrompt>? Requested;
    /// <summary>The prompt for this instance is no longer needed (reason for the log / UI).</summary>
    public event Action<int, string>? Resolved;

    /// <param name="settings">Hub 通用设置。</param>
    /// <param name="instances">Sunshine 实例管理器。</param>
    /// <param name="engine">方案引擎。</param>
    /// <param name="pairing">配对与连接状态监听器。</param>
    /// <param name="profile">返回当前活动方案。</param>
    /// <param name="isTransportAlive">可选：判定该实例的带外传输（如平板硬件光标 MHCA 回执）是否仍存活。</param>
    public StandbyPrompter(
        HubSettings settings,
        SunshineInstanceManager instances,
        ProfileEngine engine,
        PairingMonitor pairing,
        Func<Profile?> profile,
        Func<int, bool>? isTransportAlive = null)
    {
        _settings = settings;
        _instances = instances;
        _engine = engine;
        _profile = profile;
        _isTransportAlive = isTransportAlive ?? (_ => false);
        _timer = new System.Threading.Timer(_ => Poll(), null, Timeout.Infinite, Timeout.Infinite);
        pairing.ClientConnectionChanged += OnConnectionChanged;
    }

    /// <summary>Sessions whose display is kept although their client is gone (shown in the tray to switch them off later).</summary>
    public List<StandbyPrompt> Pending
    {
        get { lock (_gate) return _pending.Values.ToList(); }
    }

    /// <summary>临时抑制全部实例的「保留副屏」弹窗（例如 USB↔Wi-Fi 无感热切换期间）。</summary>
    public void SuppressAll(TimeSpan duration)
    {
        var until = DateTime.UtcNow + (duration > TimeSpan.Zero ? duration : TimeSpan.Zero);
        lock (_gate)
        {
            if (until > _allSuppressedUntilUtc) _allSuppressedUntilUtc = until;
        }
    }

    /// <summary>临时抑制指定实例的「保留副屏」弹窗。</summary>
    public void SuppressForInstance(int instanceId, TimeSpan duration)
    {
        var until = DateTime.UtcNow + (duration > TimeSpan.Zero ? duration : TimeSpan.Zero);
        lock (_gate)
        {
            if (!_suppressedUntilUtc.TryGetValue(instanceId, out var cur) || until > cur)
                _suppressedUntilUtc[instanceId] = until;
        }
    }

    /// <summary>检查指定实例当前是否处于待机弹窗或快关副屏的抑制窗口内（如 USB↔Wi-Fi 热切换期间）。</summary>
    public bool IsSuppressed(int instanceId)
    {
        lock (_gate) return IsSuppressedLocked(instanceId, DateTime.UtcNow);
    }

    /// <summary>纯内存判定：本次延迟检查是否仍应弹出「保留副屏」询问窗（供单元测试验证）。</summary>
    internal static bool ShouldPromptForDisconnect(
        int scheduledGen,
        int currentGen,
        bool isCurrentlyConnected,
        bool isSuppressed,
        bool isTransportAlive)
        => scheduledGen == currentGen && !isCurrentlyConnected && !isSuppressed && !isTransportAlive;

    /// <summary>纯内存判定：收到平板断开包时是否应触发快速息屏自动关副屏流程（供单元测试验证）。</summary>
    internal static bool ShouldTriggerFastScreenOffStandby(
        bool screenOff,
        bool idleOff,
        ProfileMode mode,
        bool isTransportAlive,
        bool isDuplicateOrInFlight)
        => screenOff
            && idleOff
            && mode is ProfileMode.Extend or ProfileMode.VirtualOnly
            && !isTransportAlive
            && !isDuplicateOrInFlight;

    /// <summary>尝试为指定实例申请快速息屏待机执行权；在途或去重窗口内返回 false。</summary>
    internal bool TryBeginFastScreenOff(int instanceId, DateTime nowUtc)
    {
        lock (_gate)
        {
            if (_fastStandbyInFlight.Contains(instanceId)) return false;
            if (_fastStandbyLastTriggerUtc.TryGetValue(instanceId, out var last)
                && (nowUtc - last) < FastScreenOffDedupWindow)
                return false;
            _fastStandbyInFlight.Add(instanceId);
            _fastStandbyLastTriggerUtc[instanceId] = nowUtc;
            return true;
        }
    }

    internal void EndFastScreenOff(int instanceId, bool resetDedup = false)
    {
        lock (_gate)
        {
            _fastStandbyInFlight.Remove(instanceId);
            if (resetDedup) _fastStandbyLastTriggerUtc.Remove(instanceId);
        }
    }

    private bool SafeIsTransportAlive(int instanceId)
    {
        try { return _isTransportAlive(instanceId); }
        catch { return false; }
    }

    /// <summary>
    /// 收到平板息屏通知（MHCD + reason=1）时触发快速待机关闭副屏：
    /// 抑制 15s 弹窗 → 250ms 防抖（若 MHCA 重连则中止）→ 关闭 Sunshine 会话 → 最多等待 ~700ms，仍激活则兜底待机。
    /// </summary>
    /// <param name="ip">发送 MHCD 的平板 IP 地址。</param>
    public void HandleTabletScreenOff(IPAddress ip)
    {
        var receivedUtc = DateTime.UtcNow;
        var profile = _profile();
        if (profile == null) return;
        if (!ShouldTriggerFastScreenOffStandby(
                screenOff: true,
                idleOff: profile.IdleOff,
                mode: profile.Mode,
                isTransportAlive: false,
                isDuplicateOrInFlight: false))
            return;

        var candidates = profile.VirtualDisplays
            .Take(profile.VirtualCount)
            .Where(v => v.InstanceId > 0)
            .Select(v => (Vd: v, Spec: _settings.Instance(v.InstanceId)))
            .Where(x => x.Spec != null)
            .Select(x => (x.Vd, Spec: x.Spec!))
            .ToList();
        if (candidates.Count == 0) return;

        var ipStr = ip.ToString();
        var matching = new List<(VirtualDisplaySpec Vd, InstanceSpec Spec)>();
        var idle = new List<(VirtualDisplaySpec Vd, InstanceSpec Spec)>();
        foreach (var c in candidates)
        {
            var addrs = _instances.StreamingClientAddresses(c.Spec);
            if (addrs.Any(a => string.Equals(a, ipStr, StringComparison.OrdinalIgnoreCase)))
                matching.Add(c);
            else if (addrs.Count == 0)
                idle.Add(c);
        }
        var targets = matching.Count > 0 ? matching
            : idle.Count > 0 ? idle
            : candidates.Count == 1 ? candidates
            : new List<(VirtualDisplaySpec Vd, InstanceSpec Spec)>();
        if (targets.Count == 0) return;

        foreach (var (vd, spec) in targets)
        {
            var instanceId = spec.Id;
            if (SafeIsTransportAlive(instanceId))
            {
                Log.Info($"收到平板息屏通知 ({ip})，但实例 {instanceId} 的光标回执仍存活，忽略");
                continue;
            }
            var acquired = TryBeginFastScreenOff(instanceId, receivedUtc);
            if (!ShouldTriggerFastScreenOffStandby(
                    screenOff: true,
                    idleOff: profile.IdleOff,
                    mode: profile.Mode,
                    isTransportAlive: false,
                    isDuplicateOrInFlight: !acquired))
                continue;

            SuppressForInstance(instanceId, FastScreenOffSuppressDuration);
            Resolve(instanceId, "平板息屏自动关闭副屏");
            var sw = Stopwatch.StartNew();
            Log.Info($"收到平板息屏通知 ({ip})，启动实例 {instanceId}（虚拟屏 #{vd.Slot + 1}）快速待机流程");
            _ = Task.Run(() => RunFastScreenOffStandbyAsync(instanceId, vd.Slot, spec, sw));
        }
    }

    private async Task RunFastScreenOffStandbyAsync(int instanceId, int slot, InstanceSpec spec, Stopwatch sw)
    {
        var abortedByReconnect = false;
        try
        {
            // Step 1: 250ms 防抖，若平板瞬间重连/发送 MHCA 则立即中止
            await Task.Delay(FastScreenOffAntiBounceMs).ConfigureAwait(false);
            if (SafeIsTransportAlive(instanceId))
            {
                abortedByReconnect = true;
                Log.Info($"实例 {instanceId} 收到息屏通知后 {sw.ElapsedMilliseconds}ms 内已重连，中止快关副屏");
                return;
            }

            // Step 2: 干净结束 Sunshine 会话，确保下次重连可经 ensure_active 正常唤醒 MTT1337
            var (ok, msg) = await _instances.Api(spec).CloseAppAsync().ConfigureAwait(false);
            Log.Info($"平板息屏快关: 结束实例 {instanceId} 串流会话 {(ok ? "成功" : "未成功")}（{msg}，耗时 {sw.ElapsedMilliseconds}ms）");

            // Step 3: 给 Sunshine dd_config_revert_delay (500ms) 还原留时间，最多轮询 ~700ms；超时仍激活则兜底待机
            var pollSw = Stopwatch.StartNew();
            while (true)
            {
                if (SafeIsTransportAlive(instanceId))
                {
                    abortedByReconnect = true;
                    Log.Info($"实例 {instanceId} 在等待 Sunshine 还原期间已重连（耗时 {sw.ElapsedMilliseconds}ms），中止快关副屏");
                    return;
                }
                if (ActiveVirtualDisplay(slot) == null)
                {
                    Log.Info($"平板息屏快关副屏完成（由 Sunshine 还原，耗时 {sw.ElapsedMilliseconds}ms）");
                    return;
                }
                if (pollSw.ElapsedMilliseconds >= FastScreenOffRevertMaxWaitMs) break;
                await Task.Delay(FastScreenOffRevertPollMs).ConfigureAwait(false);
            }

            if (SafeIsTransportAlive(instanceId))
            {
                abortedByReconnect = true;
                Log.Info($"实例 {instanceId} 在兜底待机前已重连（耗时 {sw.ElapsedMilliseconds}ms），中止快关副屏");
                return;
            }
            if (_instances.StreamingClientAddresses(spec).Count > 0)
            {
                abortedByReconnect = true;
                Log.Info($"实例 {instanceId} 仍有活跃 RTSP 客户端（耗时 {sw.ElapsedMilliseconds}ms），中止兜底待机");
                return;
            }
            var display = ActiveVirtualDisplay(slot);
            if (display == null)
            {
                Log.Info($"平板息屏快关副屏完成（由 Sunshine 还原，耗时 {sw.ElapsedMilliseconds}ms）");
                return;
            }
            var detached = _engine.DetachIdleVirtualDisplay(display, "平板息屏待机");
            Log.Info($"平板息屏快关副屏{(detached ? "完成" : "失败")}（兜底待机，耗时 {sw.ElapsedMilliseconds}ms）");
        }
        catch (Exception ex)
        {
            Log.Warn($"实例 {instanceId} 平板息屏快关副屏异常: {ex.Message}");
        }
        finally
        {
            EndFastScreenOff(instanceId, resetDedup: abortedByReconnect);
        }
    }

    /// <summary>
    /// 供 Watchdog 在平板常规断开满 1 分钟后调用：
    /// 去重 → 以 3s 超时干净结束 Sunshine 挂起会话 → 轮询最多 ~700ms 等待还原（重连立即中止）→ 超时兜底待机。
    /// </summary>
    /// <param name="instanceId">Sunshine 实例编号。</param>
    /// <param name="slot">虚拟副屏槽位。</param>
    /// <param name="reason">触发原因说明。</param>
    public bool TriggerIdleAutoStandby(int instanceId, int slot, string reason)
    {
        var spec = _settings.Instance(instanceId);
        if (spec == null) return false;
        if (SafeIsTransportAlive(instanceId) || IsSuppressed(instanceId)) return false;

        lock (_gate)
        {
            if (!_fastStandbyInFlight.Add(instanceId)) return false;
        }

        var sw = Stopwatch.StartNew();
        Log.Info($"平板断开已满 1 分钟，开始关闭实例 {instanceId} 会话并停用虚拟屏 #{slot + 1}（{reason}）");
        _ = Task.Run(() => RunIdleAutoStandbyAsync(instanceId, slot, spec, reason, sw));
        return true;
    }

    private async Task RunIdleAutoStandbyAsync(int instanceId, int slot, InstanceSpec spec, string reason, Stopwatch sw)
    {
        try
        {
            if (SafeIsTransportAlive(instanceId) || _instances.StreamingClientAddresses(spec).Count > 0 || IsSuppressed(instanceId))
            {
                Log.Info($"实例 {instanceId} 已重连或处于抑制窗口，取消 1 分钟自动待机");
                return;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var (ok, msg) = await _instances.Api(spec).CloseAppAsync(cts.Token).ConfigureAwait(false);
            Log.Info($"1 分钟自动待机: 结束实例 {instanceId} 串流会话 {(ok ? "成功" : "未成功")}（{msg}，耗时 {sw.ElapsedMilliseconds}ms）");

            var pollSw = Stopwatch.StartNew();
            while (true)
            {
                if (SafeIsTransportAlive(instanceId) || _instances.StreamingClientAddresses(spec).Count > 0 || IsSuppressed(instanceId))
                {
                    Log.Info($"实例 {instanceId} 在等待 Sunshine 还原期间已重连或进入抑制窗口，中止自动待机");
                    return;
                }
                if (ActiveVirtualDisplay(slot) == null)
                {
                    Log.Info($"平板断开已满 1 分钟，已关闭实例 {instanceId} 会话并停用虚拟屏 #{slot + 1}（由 Sunshine 还原，耗时 {sw.ElapsedMilliseconds}ms）");
                    return;
                }
                if (pollSw.ElapsedMilliseconds >= FastScreenOffRevertMaxWaitMs) break;
                await Task.Delay(FastScreenOffRevertPollMs).ConfigureAwait(false);
            }

            if (SafeIsTransportAlive(instanceId) || _instances.StreamingClientAddresses(spec).Count > 0 || IsSuppressed(instanceId))
            {
                Log.Info($"实例 {instanceId} 在兜底待机前已重连或进入抑制窗口，中止自动待机");
                return;
            }
            var display = ActiveVirtualDisplay(slot);
            if (display == null)
            {
                Log.Info($"平板断开已满 1 分钟，已关闭实例 {instanceId} 会话并停用虚拟屏 #{slot + 1}（由 Sunshine 还原，耗时 {sw.ElapsedMilliseconds}ms）");
                return;
            }
            var detached = _engine.DetachIdleVirtualDisplay(display, reason);
            Log.Info($"平板断开已满 1 分钟，关闭实例 {instanceId} 会话并停用虚拟屏 #{slot + 1}（{(detached ? "兜底待机成功" : "兜底待机失败")}，耗时 {sw.ElapsedMilliseconds}ms）");
        }
        catch (Exception ex)
        {
            Log.Warn($"实例 {instanceId} 1 分钟自动待机异常: {ex.Message}");
        }
        finally
        {
            lock (_gate) _fastStandbyInFlight.Remove(instanceId);
        }
    }

    private bool IsSuppressedLocked(int instanceId, DateTime nowUtc)
    {
        if (nowUtc < _allSuppressedUntilUtc) return true;
        return _suppressedUntilUtc.TryGetValue(instanceId, out var until) && nowUtc < until;
    }

    private void OnConnectionChanged(int instanceId, bool connected)
    {
        int gen;
        lock (_gate)
        {
            _connGen.TryGetValue(instanceId, out var prev);
            gen = prev + 1;
            _connGen[instanceId] = gen;
            _lastConnected[instanceId] = connected;
        }
        if (connected)
        {
            Resolve(instanceId, "平板已重新连接");
            return;
        }
        _ = Task.Run(async () =>
        {
            // a proper "quit" in Moonlight ends the session right after the disconnect: give it a moment
            await Task.Delay(3500).ConfigureAwait(false);
            try { await CheckAsync(instanceId, gen).ConfigureAwait(false); }
            catch (Exception ex) { Log.Warn("检查断开的串流会话失败: " + ex.Message); }
        });
    }

    private (InstanceSpec Spec, VirtualDisplaySpec Vd)? Target(int instanceId)
    {
        var profile = _profile();
        if (!_settings.ConfirmStandbyOnDisconnect || profile is not { IdleOff: true, Mode: ProfileMode.Extend }) return null;
        var vd = profile.VirtualDisplays.Take(profile.VirtualCount).FirstOrDefault(v => v.InstanceId == instanceId);
        var spec = _settings.Instance(instanceId);
        return vd != null && spec != null ? (spec, vd) : null;
    }

    private static DisplayInfo? ActiveVirtualDisplay(int slot) =>
        DisplayManager.Enumerate().FirstOrDefault(d => d.IsVirtual && d.ParsecSlot == slot && d.Active);

    private bool CanPromptNow(int instanceId, int scheduledGen)
    {
        int curGen;
        bool curConnected;
        bool suppressed;
        lock (_gate)
        {
            _connGen.TryGetValue(instanceId, out curGen);
            _lastConnected.TryGetValue(instanceId, out curConnected);
            suppressed = IsSuppressedLocked(instanceId, DateTime.UtcNow);
        }
        var alive = false;
        try { alive = _isTransportAlive(instanceId); } catch { }
        return ShouldPromptForDisconnect(scheduledGen, curGen, curConnected, suppressed, alive);
    }

    private async Task CheckAsync(int instanceId, int scheduledGen)
    {
        if (!CanPromptNow(instanceId, scheduledGen)) return;
        if (Target(instanceId) is not { } target) return;
        if (_instances.StreamingClientAddresses(target.Spec).Count > 0) return; // already back
        var info = await SunshineApi.GetServerInfoAsync(target.Spec.Port).ConfigureAwait(false);
        if (!info.Reachable || !info.Busy) return; // the session was ended on purpose; Sunshine reverts the display itself
        if (!CanPromptNow(instanceId, scheduledGen)) return;
        if (ActiveVirtualDisplay(target.Vd.Slot) == null) return;
        var prompt = new StandbyPrompt(instanceId, target.Vd.Slot, target.Spec.Name, DateTime.UtcNow);
        lock (_gate)
        {
            if (_connGen.TryGetValue(instanceId, out var curGen) && curGen != scheduledGen) return;
            if (_lastConnected.TryGetValue(instanceId, out var curConn) && curConn) return;
            if (IsSuppressedLocked(instanceId, DateTime.UtcNow)) return;
            if (_pending.ContainsKey(instanceId)) return;
            _pending[instanceId] = prompt;
        }
        Log.Info($"实例 {instanceId} 的客户端已断开，但串流会话仍在：保留虚拟屏 #{target.Vd.Slot + 1}，询问是否关闭");
        _timer.Change(2000, 2000);
        try { Requested?.Invoke(prompt); } catch { }
    }

    private void Poll()
    {
        foreach (var prompt in Pending)
        {
            try
            {
                var spec = _settings.Instance(prompt.InstanceId);
                if (spec == null) { Resolve(prompt.InstanceId, "实例已删除"); continue; }
                bool alive = false;
                try { alive = _isTransportAlive(prompt.InstanceId); } catch { }
                if (alive || _instances.StreamingClientAddresses(spec).Count > 0) { Resolve(prompt.InstanceId, "平板已重新连接"); continue; }
                var info = SunshineApi.GetServerInfoAsync(spec.Port).GetAwaiter().GetResult();
                if (info.Reachable && !info.Busy) { Resolve(prompt.InstanceId, "串流会话已结束"); continue; }
                if (ActiveVirtualDisplay(prompt.Slot) == null) Resolve(prompt.InstanceId, "虚拟屏已关闭");
            }
            catch (Exception ex)
            {
                Log.Warn("检查待确认的虚拟屏失败: " + ex.Message);
            }
        }
    }

    private void Resolve(int instanceId, string reason)
    {
        bool removed;
        lock (_gate)
        {
            removed = _pending.Remove(instanceId);
            if (_pending.Count == 0) _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        if (!removed) return;
        Log.Info($"实例 {instanceId} 的副屏确认已撤回: {reason}");
        try { Resolved?.Invoke(instanceId, reason); } catch { }
    }

    /// <summary>The user chose to switch the display off: end the session (Sunshine reverts), or detach it directly as a fallback.</summary>
    public async Task<(bool Ok, string Message)> CloseAsync(int instanceId)
    {
        StandbyPrompt? prompt;
        lock (_gate) _pending.TryGetValue(instanceId, out prompt);
        var spec = _settings.Instance(instanceId);
        if (spec == null) return (false, "实例不存在");
        var (ok, msg) = await _instances.Api(spec).CloseAppAsync().ConfigureAwait(false);
        if (ok)
        {
            Log.Info($"用户确认关闭实例 {instanceId} 的副屏：已结束串流会话，由 Sunshine 还原显示配置");
            Resolve(instanceId, "用户确认关闭");
            return (true, "已关闭副屏");
        }
        Log.Warn($"结束实例 {instanceId} 的串流会话失败（{msg}），直接让虚拟屏待机");
        var slot = prompt?.Slot ?? Target(instanceId)?.Vd.Slot;
        var display = slot is { } s ? ActiveVirtualDisplay(s) : null;
        var detached = display != null && _engine.DetachIdleVirtualDisplay(display, "用户确认关闭");
        Resolve(instanceId, "用户确认关闭");
        return detached ? (true, "已关闭副屏（Sunshine 会话未能结束：" + msg + "）") : (false, "关闭副屏失败: " + msg);
    }

    /// <summary>The user keeps the display: stop asking for this disconnect (it stays listed until it resolves).</summary>
    public void Keep(int instanceId) => Log.Info($"用户选择保留实例 {instanceId} 的副屏");

    public void Dispose() => _timer.Dispose();
}
