using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MoonlightHub.Core;

/// <summary>
/// Per-screen mouse speed (Windows). Windows has one pointer speed, but the screens the cursor visits differ a lot in
/// pixel density: the tablet's 10" 2000x1200 virtual display (175 %), the laptop panel, the Dell, and the other
/// computer's 27" monitor reached through Deskflow — which moves that cursor by this computer's pixel deltas, so the
/// speed set here is the speed over there too. The hub switches the pointer speed whenever the cursor enters another
/// screen: automatically from the screen's display scale relative to the primary physical display (a 175 % screen gets
/// 1.75x the movement of a 100 % one), or the speed the user picked for that screen. The user's own setting
/// (Control Panel\Mouse\MouseSensitivity) is the baseline; changes are never written to disk, so a hub that stops leaves
/// the next logon untouched.
/// </summary>
public sealed class PointerSpeedManager : IDisposable
{
    /// <summary>Windows pointer speed 1..20 → movement multiplier (index = speed).</summary>
    private static readonly double[] Multipliers =
        { 0, 1 / 32.0, 1 / 16.0, 1 / 8.0, 1 / 4.0, 3 / 8.0, 1 / 2.0, 5 / 8.0, 3 / 4.0, 7 / 8.0, 1.0, 1.25, 1.5, 1.75, 2.0, 2.25, 2.5, 2.75, 3.0, 3.25, 3.5 };

    public sealed record ScreenSpeed(string Key, string Label, double Scale, int AutoSpeed, int? ManualSpeed, bool IsPeer)
    {
        public int Speed => ManualSpeed ?? AutoSpeed;
    }

    /// <summary>当前光标所在显示器的缓存矩形（不可变引用，供 WH_MOUSE_LL 无锁读）。</summary>
    private sealed record CachedMonitorRect(int Left, int Top, int Right, int Bottom);

    private readonly HubSettings _settings;
    private readonly DeskflowManager _deskflow;
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private volatile bool _stop;
    private List<(IntPtr Monitor, ScreenSpeed Screen, CachedMonitorRect Rect)> _monitors = new();
    private List<ScreenSpeed> _peers = new();
    private DateTime _lastRebuildUtc = DateTime.MinValue;
    private List<DisplayInfo> _displays = new();
    private DateTime _lastEnumerateUtc = DateTime.MinValue;
    private long _logPos = -1;
    private string _logPath = string.Empty;
    private FileStream? _logStream;
    private string? _remoteScreen;
    private string? _nativeRemoteScreen;
    private volatile bool _onRemotePeer;
    private volatile CachedMonitorRect? _activeRect;
    private long _crossHintPacked;
    private int _hasCrossHint;
    private int _crossingWakePending;
    private int? _corePid;

    /// <summary>将二维物理坐标（支持负坐标副屏）无损打包为单个 64 位整数。</summary>
    internal static long PackPoint(int x, int y) => ((long)x << 32) | (uint)y;

    /// <summary>解包 <see cref="PackPoint"/> 生成的 64 位坐标。</summary>
    internal static (int X, int Y) UnpackPoint(long packed) => ((int)(packed >> 32), unchecked((int)packed));

    /// <summary>判定物理屏幕坐标是否仍在半开显示器矩形 [left, right) × [top, bottom) 内。</summary>
    internal static bool IsPointInsideRect(int x, int y, int left, int top, int right, int bottom)
        => x >= left && x < right && y >= top && y < bottom;

    /// <summary>判定本次坐标变化是否跨出当前缓存显示器矩形，需要立即唤醒切速线程。</summary>
    internal static bool ShouldWakeForMonitorCrossing(
        bool enabled, bool onRemotePeer, bool hasActiveRect,
        int x, int y, int left, int top, int right, int bottom)
        => enabled && !onRemotePeer && hasActiveRect && !IsPointInsideRect(x, y, left, top, right, bottom);

    /// <summary>
    /// 由 WH_MOUSE_LL 本地移动回调调用（零锁、零系统调用）：仅在光标跨出当前缓存显示器矩形时
    /// 写入已提交坐标提示（规避 win32k 尚未提交 GetCursorPos 的 0.3–1.7ms 竞态）并立刻唤醒切速线程。
    /// </summary>
    public void NotifyLocalCursorPosition(int x, int y)
    {
        if (_stop) return;
        var rect = _activeRect;
        if (rect == null) return;
        if (!ShouldWakeForMonitorCrossing(
                _settings.PointerSpeedEnabled, _onRemotePeer, hasActiveRect: true,
                x, y, rect.Left, rect.Top, rect.Right, rect.Bottom))
            return;
        Volatile.Write(ref _crossHintPacked, PackPoint(x, y));
        Volatile.Write(ref _hasCrossHint, 1);
        if (Interlocked.CompareExchange(ref _crossingWakePending, 1, 0) == 0)
        {
            try { _wake.Set(); } catch { }
        }
    }

    /// <summary>由内置原生 KVM 引擎直接同步当前跨屏目标（不依赖 deskflow-core.log）。</summary>
    /// <param name="screen">进入的对端屏幕名；返回本机或断开传 null。</param>
    public void SetNativeRemoteScreen(string? screen)
    {
        var trimmed = string.IsNullOrWhiteSpace(screen) ? null : screen.Trim();
        lock (_gate)
        {
            _nativeRemoteScreen = trimmed;
            _onRemotePeer = _nativeRemoteScreen != null || _remoteScreen != null;
            if (_onRemotePeer) _activeRect = null;
        }
        try { _wake.Set(); } catch { }
    }

    private volatile string? _cachedPeerName;
    private double _cachedPeerMultiplier;
    private volatile bool _peerMultiplierCacheValid;

    /// <summary>返回原生 KVM 控制指定对端电脑时的鼠标速度倍率（与 Windows SPI_SETMOUSESPEED 1..20 曲线完全一致）。</summary>
    /// <param name="peerName">对端屏幕名（例如 qingxian）。</param>
    public double GetPeerMultiplier(string? peerName)
    {
        if (!_settings.PointerSpeedEnabled)
            return Multipliers[Math.Clamp(Baseline, 1, 20)];
        var trimmed = string.IsNullOrWhiteSpace(peerName) ? string.Empty : peerName.Trim();
        if (_peerMultiplierCacheValid && string.Equals(_cachedPeerName, trimmed, StringComparison.OrdinalIgnoreCase))
            return Volatile.Read(ref _cachedPeerMultiplier);

        double resolved;
        if (trimmed.Length > 0)
        {
            var key = "peer:" + trimmed;
            lock (_gate)
            {
                if (TryGetManualSpeedLocked(key, out var manual))
                    resolved = Multipliers[Math.Clamp(manual, 1, 20)];
                else if (_peers.FirstOrDefault(p => p.Label.Equals(trimmed, StringComparison.OrdinalIgnoreCase)) is { } match)
                    resolved = Multipliers[Math.Clamp(match.Speed, 1, 20)];
                else if (_peers.Count == 1)
                    resolved = Multipliers[Math.Clamp(_peers[0].Speed, 1, 20)];
                else
                    resolved = Multipliers[Math.Clamp(Baseline, 1, 20)];
            }
        }
        else
        {
            resolved = Multipliers[Math.Clamp(Baseline, 1, 20)];
        }
        Volatile.Write(ref _cachedPeerMultiplier, resolved);
        _cachedPeerName = trimmed;
        _peerMultiplierCacheValid = true;
        return resolved;
    }

    private bool TryGetManualSpeedLocked(string key, out int speed)
    {
        if (_settings.PointerSpeeds.TryGetValue(key, out speed)) return true;
        foreach (var kv in _settings.PointerSpeeds)
        {
            if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                speed = kv.Value;
                return true;
            }
        }
        speed = 0;
        return false;
    }
    private int _applied;
    private double _referenceScale = 1.0;

    public PointerSpeedManager(HubSettings settings, DeskflowManager deskflow)
    {
        _settings = settings;
        _deskflow = deskflow;
    }

    /// <summary>The user's own pointer speed (1..20) from the registry.</summary>
    public int Baseline { get; private set; } = 10;
    /// <summary>Key of the screen the cursor is on (a local monitor or a Deskflow peer).</summary>
    public string CurrentKey { get; private set; } = string.Empty;
    public int CurrentSpeed { get; private set; }

    /// <summary>All screens with their automatic and chosen speed (for the UI).</summary>
    public IReadOnlyList<ScreenSpeed> Screens
    {
        get
        {
            lock (_gate) return _monitors.Select(m => m.Screen).Concat(_peers).ToList();
        }
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _thread != null) return;
        WindowsInputHook.LocalMouseMoved += NotifyLocalCursorPosition;
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "PointerSpeed",
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
    }

    /// <summary>Stores a speed for one screen (null = automatic) and applies it right away when the cursor is there.</summary>
    public void SetManual(string key, int? speed)
    {
        lock (_gate)
        {
            if (speed is { } s) _settings.PointerSpeeds[key] = Math.Clamp(s, 1, 20);
            else _settings.PointerSpeeds.Remove(key);
        }
        _settings.Save();
        _peerMultiplierCacheValid = false;
        _lastRebuildUtc = DateTime.MinValue;
        try { _wake.Set(); } catch { }
    }

    public void Invalidate()
    {
        _peerMultiplierCacheValid = false;
        _lastRebuildUtc = DateTime.MinValue;
        try { _wake.Set(); } catch { }
    }

    private void Loop()
    {
        while (!_stop)
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                Log.Debug("鼠标速度: " + ex.Message);
                Thread.Sleep(1000);
            }
            // 若 Tick 期间又收到一次快速跨屏提示，立即复跑下一轮，不等待 20ms
            if (Volatile.Read(ref _hasCrossHint) == 0)
                _wake.WaitOne(20);
        }
    }

    private void Tick()
    {
        if (!_settings.PointerSpeedEnabled)
        {
            _activeRect = null;
            Volatile.Write(ref _hasCrossHint, 0);
            Volatile.Write(ref _crossingWakePending, 0);
            RestoreBaseline();
            CurrentKey = string.Empty;
            Thread.Sleep(450);
            return;
        }
        if ((DateTime.UtcNow - _lastRebuildUtc) > TimeSpan.FromSeconds(15)) Rebuild();
        FollowDeskflow();

        string key;
        ScreenSpeed? screen;
        lock (_gate)
        {
            var activeRemote = _nativeRemoteScreen ?? _remoteScreen;
            _onRemotePeer = activeRemote != null;
            if (activeRemote != null)
            {
                _activeRect = null;
                Volatile.Write(ref _hasCrossHint, 0);
                Volatile.Write(ref _crossingWakePending, 0);
                var index = _peers.FindIndex(p => p.Label.Equals(activeRemote, StringComparison.OrdinalIgnoreCase));
                screen = index >= 0 ? _peers[index] : null;
                var peer = _deskflow.PeerHub;
                if (screen != null && peer != null && peer.Screen.Equals(activeRemote, StringComparison.OrdinalIgnoreCase)
                    && peer.DpiScale > 0 && Math.Abs(screen.Scale - peer.DpiScale) > 0.001)
                {
                    // 对端光标换屏后立即跟随真实 DPI；保留用户已经选择的手动速度。
                    screen = screen with { Scale = peer.DpiScale,
                        AutoSpeed = Closest(Multipliers[Math.Clamp(Baseline, 1, 20)] * peer.DpiScale / _referenceScale) };
                    _peers[index] = screen;
                }
                key = screen?.Key ?? "peer:" + activeRemote;
            }
            else
            {
                // 优先消费 WH_MOUSE_LL 传入的已提交坐标提示（规避刚唤醒时 GetCursorPos 仍滞后的竞态）；
                // 先读完提示再清 _crossingWakePending，防止并发二次跨屏丢失唤醒。
                POINT pt;
                if (Interlocked.Exchange(ref _hasCrossHint, 0) != 0)
                {
                    var (hx, hy) = UnpackPoint(Volatile.Read(ref _crossHintPacked));
                    Volatile.Write(ref _crossingWakePending, 0);
                    pt = new POINT { X = hx, Y = hy };
                }
                else
                {
                    Volatile.Write(ref _crossingWakePending, 0);
                    if (!GetCursorPos(out pt)) return;
                }
                var monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
                var found = _monitors.FirstOrDefault(m => m.Monitor == monitor);
                if (found.Screen == null)
                {
                    _activeRect = null;
                    _lastRebuildUtc = DateTime.MinValue; // a monitor we have not seen: topology changed
                    return;
                }
                _activeRect = found.Rect;
                screen = found.Screen;
                key = screen.Key;
            }
        }
        int speed;
        if (screen != null) speed = screen.Speed;
        else if (key.StartsWith("peer:", StringComparison.OrdinalIgnoreCase)
            && _settings.PointerSpeeds.TryGetValue(key, out var manualPeer))
            speed = Math.Clamp(manualPeer, 1, 20);
        else speed = Baseline;
        CurrentKey = key;
        CurrentSpeed = speed;
        if (GetSpeed() != speed && SetSpeed(speed)) _applied = speed;
    }

    /// <summary>Re-reads the baseline, the monitors with their scale and the Deskflow peers.</summary>
    private void Rebuild()
    {
        _lastRebuildUtc = DateTime.UtcNow;
        Baseline = ReadBaseline();
        if ((DateTime.UtcNow - _lastEnumerateUtc) > TimeSpan.FromSeconds(10) || _displays.Count == 0)
        {
            _lastEnumerateUtc = DateTime.UtcNow;
            try { _displays = DisplayManager.Enumerate(); } catch { }
        }

        var monitors = new List<(IntPtr Handle, string Device, bool Primary, double Scale, CachedMonitorRect Rect)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref info))
            {
                var scale = GetDpiForMonitor(h, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;
                var rect = new CachedMonitorRect(info.rcLeft, info.rcTop, info.rcRight, info.rcBottom);
                monitors.Add((h, info.szDevice, (info.dwFlags & 1) != 0, scale, rect));
            }
            return true;
        }, IntPtr.Zero);

        // reference: the primary physical display (the user tuned the baseline there); a 100 % screen when only virtual
        // displays are on
        var reference = 1.0;
        var physicalPrimary = monitors.FirstOrDefault(m => m.Primary && !IsParsec(m.Device));
        if (physicalPrimary.Device != null) reference = physicalPrimary.Scale;
        else if (monitors.Where(m => !IsParsec(m.Device)).Select(m => m.Scale).DefaultIfEmpty(0).Min() is var min && min > 0) reference = min;

        var list = new List<(IntPtr, ScreenSpeed, CachedMonitorRect)>();
        foreach (var m in monitors)
        {
            var d = _displays.FirstOrDefault(x => x.GdiName.Equals(m.Device, StringComparison.OrdinalIgnoreCase));
            var key = "monitor:" + (string.IsNullOrEmpty(d?.SunshineDeviceId) ? m.Device : d!.SunshineDeviceId);
            var label = d != null ? $"{d.Label} ({m.Device.Replace(@"\\.\", string.Empty)})" : m.Device;
            list.Add((m.Handle, Make(key, label, m.Scale / reference, m.Scale, false), m.Rect));
        }

        var peers = new List<ScreenSpeed>();
        var peerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_deskflow.Status.RunningRole == DeskflowRole.Server && _deskflow.Layout?.Layout["screens"] is System.Text.Json.Nodes.JsonObject screens)
        {
            foreach (var kv in screens)
                if (!kv.Key.Equals(_deskflow.LocalScreenName, StringComparison.OrdinalIgnoreCase)) peerNames.Add(kv.Key);
        }
        if (Hub.Current?.Input.Native.Status is { Connected: true } nativeSt && !string.IsNullOrWhiteSpace(nativeSt.PeerName))
            peerNames.Add(nativeSt.PeerName);
        if (_deskflow.PeerHub is { } ph && !string.IsNullOrWhiteSpace(ph.Screen))
            peerNames.Add(ph.Screen);
        foreach (var savedKey in _settings.PointerSpeeds.Keys)
            if (savedKey.StartsWith("peer:", StringComparison.OrdinalIgnoreCase) && savedKey.Length > 5)
                peerNames.Add(savedKey[5..]);
        if (!string.IsNullOrWhiteSpace(_remoteScreen)) peerNames.Add(_remoteScreen);
        if (!string.IsNullOrWhiteSpace(_nativeRemoteScreen)) peerNames.Add(_nativeRemoteScreen);
        foreach (var name in peerNames)
        {
            var hub = _deskflow.PeerHub;
            var scale = hub != null && hub.Screen.Equals(name, StringComparison.OrdinalIgnoreCase) && hub.DpiScale > 0 ? hub.DpiScale : 1.0;
            peers.Add(Make("peer:" + name, name, scale / reference, scale, true));
        }

        lock (_gate)
        {
            _referenceScale = reference;
            _monitors = list;
            _peers = peers;
            _peerMultiplierCacheValid = false;
        }
    }

    private ScreenSpeed Make(string key, string label, double factor, double scale, bool peer)
    {
        int? manual = _settings.PointerSpeeds.TryGetValue(key, out var s) ? Math.Clamp(s, 1, 20) : null;
        return new ScreenSpeed(key, label, scale, Closest(Multipliers[Math.Clamp(Baseline, 1, 20)] * factor), manual, peer);
    }

    private static int Closest(double multiplier)
    {
        var best = 10;
        var bestDistance = double.MaxValue;
        for (var s = 1; s <= 20; s++)
        {
            var distance = Math.Abs(Math.Log(Multipliers[s] / multiplier));
            if (distance < bestDistance) { bestDistance = distance; best = s; }
        }
        return best;
    }

    private bool IsParsec(string device) =>
        _displays.Any(d => d.IsVirtual && d.GdiName.Equals(device, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Tracks normal switches and the forced jump home when a Deskflow client disconnects.
    /// A disconnected peer must never keep overriding the local monitor's pointer speed.
    /// </summary>
    private void FollowDeskflow()
    {
        if (_deskflow.Status.RunningRole != DeskflowRole.Server)
        {
            CloseLogStream();
            _remoteScreen = null;
            _corePid = null;
            _logPos = -1;
            return;
        }
        if (_corePid != _deskflow.Status.CorePid)
        {
            CloseLogStream();
            _corePid = _deskflow.Status.CorePid;
            _remoteScreen = null;
            _logPos = -1;
        }
        var path = _deskflow.Host.CoreLogPath;
        if (path != _logPath) { CloseLogStream(); _logPath = path; _logPos = -1; _remoteScreen = null; }
        if (_logStream == null)
        {
            if (!File.Exists(path)) { _remoteScreen = null; _logPos = -1; return; }
            _logStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        var length = _logStream.Length;
        if (_logPos < 0 || length < _logPos)
        {
            // 启动或热更新时从日志末尾最多 512KB 恢复当前所在屏幕，避免修饰键日志冲掉切换记录或速度跳回本机
            var tailStart = Math.Max(0L, length - 524288L);
            _logStream.Seek(tailStart, SeekOrigin.Begin);
            var seedBuf = new byte[(int)(length - tailStart)];
            var seedRead = _logStream.Read(seedBuf, 0, seedBuf.Length);
            var seedText = Encoding.UTF8.GetString(seedBuf, 0, seedRead);
            if (tailStart > 0)
            {
                var firstNl = seedText.IndexOf('\n');
                if (firstNl >= 0) seedText = seedText[(firstNl + 1)..];
            }
            _remoteScreen = FollowDeskflowLog(null, _deskflow.LocalScreenName, seedText);
            _logPos = length;
            return;
        }
        if (length == _logPos) return;
        _logStream.Seek(_logPos, SeekOrigin.Begin);
        var buffer = new byte[Math.Min(65536, length - _logPos)];
        var read = _logStream.Read(buffer, 0, buffer.Length);
        var text = Encoding.UTF8.GetString(buffer, 0, read);
        var lastNewline = text.LastIndexOf('\n');
        if (lastNewline < 0) return; // wait for the whole line
        _logPos += Encoding.UTF8.GetByteCount(text[..(lastNewline + 1)]);
        _remoteScreen = FollowDeskflowLog(_remoteScreen, _deskflow.LocalScreenName, text[..(lastNewline + 1)]);
    }

    private void CloseLogStream()
    {
        try { _logStream?.Dispose(); } catch { }
        _logStream = null;
    }

    /// <param name="remoteScreen">当前远端屏幕；null 表示鼠标在本机。</param>
    /// <param name="localScreen">本机的 Deskflow 屏幕名称。</param>
    /// <param name="text">已经完整读取的日志行，按事件发生顺序处理。</param>
    private static string? FollowDeskflowLog(string? remoteScreen, string localScreen, string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var move = SwitchPattern.Match(line);
            if (move.Success)
            {
                var to = move.Groups[1].Value;
                remoteScreen = to.Equals(localScreen, StringComparison.OrdinalIgnoreCase) ? null : to;
                continue;
            }
            var route = ModifierRoutePattern.Match(line);
            if (route.Success)
            {
                var target = route.Groups[1].Value;
                remoteScreen = target.Equals(localScreen, StringComparison.OrdinalIgnoreCase) ? null : target;
                continue;
            }
            if (line.Contains("started server", StringComparison.OrdinalIgnoreCase)
                || line.Contains("stopped server", StringComparison.OrdinalIgnoreCase))
            {
                remoteScreen = null;
                continue;
            }
            var disconnected = DisconnectPattern.Match(line);
            if (disconnected.Success && disconnected.Groups["screen"].Value.Equals(remoteScreen, StringComparison.OrdinalIgnoreCase))
                remoteScreen = null;
        }
        return remoteScreen;
    }

    private static readonly Regex SwitchPattern = new(@"(?:switch|jump) from ""[^""]*"" to ""([^""]+)""", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ModifierRoutePattern = new(@"modifier route target=""([^""]+)""", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DisconnectPattern = new(@"(?:client ""(?<screen>[^""]+)"" (?:has disconnected|is dead)|(?:disconnecting client|forced disconnection of client) ""(?<screen>[^""]+)"")", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static int ReadBaseline()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
            return int.TryParse(key?.GetValue("MouseSensitivity") as string, out var v) && v is >= 1 and <= 20 ? v : 10;
        }
        catch
        {
            return 10;
        }
    }

    private void RestoreBaseline()
    {
        if (_applied == 0) return;
        var baseline = ReadBaseline();
        if (GetSpeed() != baseline) SetSpeed(baseline);
        _applied = 0;
        CurrentSpeed = baseline;
    }

    private static int GetSpeed()
    {
        var speed = 0;
        return SystemParametersInfo(SPI_GETMOUSESPEED, 0, ref speed, 0) ? speed : 0;
    }

    /// <summary>Sets the pointer speed for this session only (no SPIF_UPDATEINIFILE: the user's saved setting stays).</summary>
    private static bool SetSpeed(int speed) => SystemParametersInfo(SPI_SETMOUSESPEED, 0, new IntPtr(Math.Clamp(speed, 1, 20)), 0);

    /// <summary>直接读取当前激活显示器的 Windows 缩放，不使用鼠标速度缓存。</summary>
    /// <param name="gdiName">目标显示器的 GDI 名称，例如 \\.\DISPLAY1。</param>
    /// <returns>Windows 缩放百分比；显示器未激活、未找到或读取失败时返回 0。</returns>
    public static int GetWindowsScalePercent(string gdiName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(gdiName)) return 0;
        var percent = 0;
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (!GetMonitorInfo(monitor, ref info) || !info.szDevice.Equals(gdiName, StringComparison.OrdinalIgnoreCase)) return true;
                if (GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0)
                    percent = (int)Math.Round(dpi * 100.0 / 96);
                return false;
            }, IntPtr.Zero);
        }
        catch { return 0; }
        return percent;
    }

    /// <summary>读取光标所在活动显示器的真实 DPI；不依赖自动鼠标速度是否启用。</summary>
    /// <returns>DPI 相对于 96 的倍率；非 Windows、光标不可读取或没有活动显示器时返回 0。</returns>
    public static double CurrentCursorScale()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        try
        {
            if (!GetCursorPos(out var point)) return 0;
            var monitor = MonitorFromPoint(point, 0 /* MONITOR_DEFAULTTONULL */);
            return monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 0;
        }
        catch { return 0; }
    }

    /// <summary>主显示器的 DPI 倍率，光标所在显示器无法读取时可作为回退。</summary>
    public static double PrimaryScale()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        try
        {
            var monitor = MonitorFromPoint(new POINT(), MONITOR_DEFAULTTOPRIMARY);
            return GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Size of the whole desktop (all active monitors) in physical pixels — what Deskflow uses as this screen.</summary>
    public static (int Width, int Height) DesktopSize()
    {
        if (!OperatingSystem.IsWindows()) return (0, 0);
        try { return (GetSystemMetrics(78 /* SM_CXVIRTUALSCREEN */), GetSystemMetrics(79 /* SM_CYVIRTUALSCREEN */)); }
        catch { return (0, 0); }
    }

    public void Dispose()
    {
        _stop = true;
        _activeRect = null;
        if (OperatingSystem.IsWindows())
            WindowsInputHook.LocalMouseMoved -= NotifyLocalCursorPosition;
        try { _wake.Set(); } catch { }
        _thread?.Join(1000);
        try { _wake.Dispose(); } catch { }
        CloseLogStream();
        RestoreBaseline();
    }

    // ------------------------------------------------------------------ Win32
    private const uint SPI_GETMOUSESPEED = 0x0070;
    private const uint SPI_SETMOUSESPEED = 0x0071;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public int rcLeft, rcTop, rcRight, rcBottom;
        public int wkLeft, wkTop, wkRight, wkBottom;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] private static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] private static extern bool SystemParametersInfo(uint action, uint param, IntPtr value, uint winIni);
}
