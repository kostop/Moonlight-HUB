namespace MoonlightHub.Core;

/// <summary>
/// 统一键鼠与剪贴板协调中心：
/// 面向界面、联动接口与 CLI 暴露一致的角色切换、状态查询与引擎选择（内置原生加密引擎 / 兼容 Deskflow 核心），
/// 保证同一时间只运行一个输入共享引擎，且严格遵守核心防误关保护规则。
/// </summary>
public sealed class InputHub : IDisposable
{
    private readonly HubSettings _settings;
    private readonly DeskflowManager _legacy;
    private readonly NativeKvmEngine _native;

    public event Action? Changed;

    /// <param name="settings">Hub 通用设置。</param>
    /// <param name="trust">统一信任与密钥库。</param>
    /// <param name="legacy">兼容 Deskflow 管理器。</param>
    public InputHub(HubSettings settings, HubTrustStore trust, DeskflowManager legacy)
    {
        _settings = settings;
        _legacy = legacy;
        _native = new NativeKvmEngine(trust, () => _settings, () => _legacy.Settings, () => _legacy.SharedDisplays ?? SharedDisplayLayout.CurrentCached());
        _native.Changed += () => Changed?.Invoke();
        SharedDisplayLayout.Updated += _ => _native.RefreshTopology();
        _legacy.Changed += () =>
        {
            // 硬互斥保护：只要检测到兼容 deskflow-core 正在运行，立即停止原生引擎，杜绝双键鼠钩子打架
            if (_legacy.Status.MainCores > 0 && _native.Status.RunningRole != DeskflowRole.Off)
            {
                Log.Warn("键鼠引擎: 检测到 deskflow-core 正在运行，已自动停止内置原生引擎以避免双引擎冲突");
                _native.Stop();
            }
            _native.RefreshTopology();
            Changed?.Invoke();
        };
    }

    public InputEngineMode EngineMode => _settings.InputEngine;
    /// <summary>实际正在运行中的引擎模式：升级过渡期若旧 deskflow-core 仍在运行或仍由 Hub 托管且原生引擎未启动，如实反映为兼容模式，避免双引擎并发。</summary>
    public InputEngineMode ActiveEngineMode =>
        _settings.InputEngine == InputEngineMode.Native
        && _native.Status.RunningRole == DeskflowRole.Off
        && (_legacy.Status.MainCores > 0 || _legacy.Settings.Managed)
            ? InputEngineMode.LegacyDeskflow
            : _settings.InputEngine;

    public NativeKvmEngine Native => _native;
    public DeskflowManager Legacy => _legacy;

    public DeskflowRole EffectiveRole => _legacy.Settings.Role;

    public DeskflowRole EffectiveRunningRole =>
        ActiveEngineMode == InputEngineMode.Native ? _native.Status.RunningRole : _legacy.Status.RunningRole;

    public List<string> EffectivePeers =>
        ActiveEngineMode == InputEngineMode.Native
            ? (_native.Status.Connected ? [_native.Status.PeerName] : [])
            : _legacy.Status.Peers;

    public string Summary
    {
        get
        {
            if (ActiveEngineMode == InputEngineMode.LegacyDeskflow)
                return "兼容核心 · " + _legacy.Status.Summary;
            var st = _native.Status;
            if (st.RunningRole == DeskflowRole.Off) return "原生引擎 · 已暂停";
            var role = st.RunningRole == DeskflowRole.Server ? "主控端" : "受控端";
            return st.Connected
                ? $"原生引擎 · {role} · 已加密连接 {st.PeerName} ({st.LatencyMs:0.0}ms)"
                : $"原生引擎 · {role} · 等待对端连接";
        }
    }

    /// <summary>按当前所选引擎启动输入共享（先同步探测旧核心，确保不会与已运行的 deskflow-core 双重抢占键鼠）。</summary>
    public void Start()
    {
        // PeerLink 联动服务始终启动，保证牵手与跨机控制随时可用
        _legacy.Start();
        var legacyStatus = _legacy.Refresh();
        if (EngineMode == InputEngineMode.Native
            && !_legacy.Settings.Managed
            && legacyStatus.MainCores == 0
            && _legacy.Settings.Role != DeskflowRole.Off)
        {
            _ = _native.SetRoleAsync(_legacy.Settings.Role, _legacy.Settings.RemoteHost);
        }
        else if (legacyStatus.MainCores > 0)
        {
            Log.Info($"键鼠引擎: 检测到已有 {legacyStatus.MainCores} 个 deskflow-core 在运行，保持兼容模式不启动原生钩子");
        }
    }

    /// <summary>切换引擎模式（原生内置 / 兼容 Deskflow），并保证两套引擎互斥不打架。</summary>
    /// <param name="mode">目标引擎模式。</param>
    public async Task<(bool Ok, string Message)> SetEngineModeAsync(InputEngineMode mode)
    {
        if (mode == ActiveEngineMode) return (true, "当前已处于该引擎模式");
        var currentRole = _legacy.Settings.Role;
        var remote = _legacy.Settings.RemoteHost;

        if (mode == InputEngineMode.Native)
        {
            // 仅在界面手动切换时停止旧核心，并持久化为原生模式
            if (_legacy.Status.MainCores > 0)
                await _legacy.SetRoleAsync(DeskflowRole.Off, cascade: false).ConfigureAwait(false);
            _settings.InputEngine = InputEngineMode.Native;
            _settings.Save();
            _legacy.UpdateSettings(s => { s.Managed = false; s.Role = currentRole; });
            var res = await _native.SetRoleAsync(currentRole, remote).ConfigureAwait(false);
            Changed?.Invoke();
            return res;
        }
        else
        {
            _native.Stop();
            _settings.InputEngine = InputEngineMode.LegacyDeskflow;
            _settings.Save();
            _legacy.UpdateSettings(s => s.Managed = true);
            var res = await _legacy.SetRoleAsync(currentRole, remote, cascade: false).ConfigureAwait(false);
            Changed?.Invoke();
            return res;
        }
    }

    /// <summary>统一角色切换入口（支持联动对端 Hub 一键互换主控/受控角色）。</summary>
    /// <param name="role">目标角色。</param>
    /// <param name="remoteHost">客户端模式的目标服务端 IP。</param>
    /// <param name="cascade">是否联动切换对端电脑。</param>
    public async Task<(bool Ok, string Message)> SetRoleAsync(DeskflowRole role, string? remoteHost = null, bool cascade = true)
    {
        if (ActiveEngineMode == InputEngineMode.LegacyDeskflow)
            return await _legacy.SetRoleAsync(role, remoteHost, cascade).ConfigureAwait(false);

        var targetHost = string.IsNullOrWhiteSpace(remoteHost) ? _legacy.Settings.RemoteHost : remoteHost.Trim();
        _legacy.UpdateSettings(s =>
        {
            s.Role = role;
            if (!string.IsNullOrWhiteSpace(targetHost)) s.RemoteHost = targetHost;
        });

        var notes = new List<string>();
        var linked = cascade && _legacy.Settings.LinkPeer && DeskflowPeer.IsValidHost(targetHost) && role != DeskflowRole.Off;
        if (linked && role == DeskflowRole.Client)
        {
            var (ok, msg) = await PeerLink.RequestRoleAsync(targetHost, DeskflowRole.Server).ConfigureAwait(false);
            notes.Add(ok ? "对端已切换为主控端" : $"对端联动失败（{msg}）");
        }

        var (localOk, text) = await _native.SetRoleAsync(role, targetHost).ConfigureAwait(false);

        if (linked && role == DeskflowRole.Server && localOk)
        {
            var (ok, msg) = await PeerLink.RequestRoleAsync(targetHost, DeskflowRole.Client).ConfigureAwait(false);
            notes.Add(ok ? "对端已切换为受控端" : $"对端联动失败（{msg}）");
        }

        Changed?.Invoke();
        return (localOk, text + (notes.Count > 0 ? "；" + string.Join("；", notes) : string.Empty));
    }

    public void Dispose() => _native.Dispose();
}
