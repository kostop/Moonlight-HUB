using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MoonlightHub.Core;

/// <summary>
/// 平板独立硬件光标零延迟直传引擎（把鼠标单独从 H.264 视频流里拿出来）：
/// - 在主控 PC 上通过 Raw Input (1000Hz) 实时读取指针坐标、真实显示器 DPI 与系统光标形态；
/// - 当指针位于串流给平板的虚拟副屏区域内（且当前未由 Deskflow 切到另一台电脑）时，
///   以 16 字节固定 UDP 包（含真实 DPI 缩放比、DSCP EF 0xB8）经 USB RNDIS (<1ms) 直发平板原生硬件光标层；
/// - 仅在收到平板端 "MHCA" 实时存活回执 (<1.8s) 且指针位于平板副屏内时，使用标准 SM_CXCURSOR×SM_CYCURSOR (32×32) 透明光标
///   隐去主机侧重叠光标，彻底消除双光标与拖尾，并实时重新记录系统光标句柄确保形态 100% 准确；
/// - 指针离开副屏、切到对端电脑、平板关闭 ("MHCD")、回执超时或进程退出时，毫秒级调用 SPI_SETCURSORS 还原系统真实光标。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TabletCursorStreamer : IDisposable
{
    public const int TabletCursorPort = 24995;
    public const int HostAckPort = 24996;
    public const int PacketSize = 16;
    public const uint MagicCursor = 0x4D484352u; // "MHCR"
    public const uint MagicAck = 0x4D484341u;    // "MHCA"
    public const uint MagicDetach = 0x4D484344u; // "MHCD"

    public const byte ShapeArrow = 0;
    public const byte ShapeIBeam = 1;
    public const byte ShapeHand = 2;
    public const byte ShapeCross = 3;
    public const byte ShapeWait = 4;
    public const byte ShapeSizeWE = 5;
    public const byte ShapeSizeNS = 6;
    public const byte ShapeSizeNWSE = 7;
    public const byte ShapeSizeNESW = 8;
    public const byte ShapeSizeAll = 9;

    private const string WindowClassName = "MoonlightHubTabletCursorRaw";
    private const uint WM_QUIT = 0x0012;
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_APP_WAKE = 0x8001;
    private const uint WM_APP_MOUSE_TICK = 0x8002;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint SPI_SETCURSORS = 0x0057;
    private const uint CURSOR_SHOWING = 0x00000001;
    private const int SM_CXCURSOR = 13;
    private const int SM_CYCURSOR = 14;

    private static readonly uint[] BlankableOcrIds =
    [
        32512, // OCR_NORMAL (Arrow)
        32513, // OCR_IBEAM
        32514, // OCR_WAIT
        32515, // OCR_CROSS
        32516, // OCR_UP
        32642, // OCR_SIZENWSE
        32643, // OCR_SIZENESW
        32644, // OCR_SIZEWE
        32645, // OCR_SIZENS
        32646, // OCR_SIZEALL
        32648, // OCR_NO
        32649, // OCR_HAND
        32650, // OCR_APPSTARTING
    ];

    private readonly HubSettings _settings;
    private readonly SunshineInstanceManager _instances;
    private readonly Func<bool> _isOnRemotePeer;
    private readonly Dictionary<IntPtr, byte> _cursorHandleToShape = new();
    private readonly byte[] _sendBuf = new byte[PacketSize];
    private readonly object _gate = new();

    private Socket? _udpSend;
    private Socket? _udpAck;
    private Thread? _rawThread;
    private Thread? _ackThread;
    private static int _classSeq;

    private uint _rawThreadId;
    private IntPtr _hwnd;
    private string? _windowClassName;
    private WndProc? _wndProc;
    private bool _rawRegistered;
    private int _externalTickQueued;
    private bool _timerBoosted;
    private volatile bool _disposed;

    // 热路径共享状态
    private volatile bool _hasTarget;
    private int _monLeft;
    private int _monTop;
    private int _monWidth;
    private int _monHeight;
    private byte _monDpiPercent = 125;
    private byte _preRotationFlag; // 0=无预旋转, 1=+90°顺时针(windows_client_pre_rotation=1), 2=-90°逆时针(-1)
    private volatile IPEndPoint? _tabletEndPoint;
    private long _lastAckTicks;
    private long _lastDiscoveryTicks;
    private long _lastSentTicks;
    private uint _seq;
    private static readonly long CursorShapeCacheTicks = System.Diagnostics.Stopwatch.Frequency * 16 / 1000;
    private bool _tabletCursorVisible;
    private bool _hostCursorHidden;
    private bool _wasInTablet;
    private long _lastShapeQueryTimestamp;
    private byte _cachedShape = ShapeArrow;
    private bool _cachedSysVisible = true;
    private int _lastX = int.MinValue;
    private int _lastY = int.MinValue;
    private byte _lastShape = 255;

    // Sunshine 视频流侧原生 GPU 光标隐藏状态（通过 /api/cursor 控制 display_cursor，零 SetSystemCursor 副作用与闪烁）
    private readonly object _sunshineCursorGate = new();
    private bool _sunshineDesiredHidden;
    private bool _sunshineAppliedHidden;
    private bool? _sunshineApiSupported;
    private int _sunshineTrackedPid;
    private bool _sunshineSyncRunning;
    private long _lastSunshineSyncFailTicks;

    public bool TabletOverlayConfirmed =>
        _lastAckTicks > 0 && (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastAckTicks)) < TimeSpan.FromMilliseconds(3500).Ticks;

    public string ActiveTabletIp => _tabletEndPoint?.Address.ToString() ?? string.Empty;

    /// <param name="settings">Hub 通用设置。</param>
    /// <param name="instances">Sunshine 实例管理器（用于识别当前串流虚拟副屏）。</param>
    /// <param name="isOnRemotePeer">当前键鼠是否已经切往另一台电脑（此时绝不拦截或隐藏主机光标）。</param>
    public TabletCursorStreamer(HubSettings settings, SunshineInstanceManager instances, Func<bool>? isOnRemotePeer = null)
    {
        _settings = settings;
        _instances = instances;
        _isOnRemotePeer = isOnRemotePeer ?? (() => false);
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _rawThread != null) return;
        EnsureAckFirewallRule();
        // 先确保系统光标处于干净初始状态再采样句柄
        SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
        CaptureSystemCursorHandles();

        _udpSend = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        KvmSecureChannel.TryApplyLowLatencySocketOptions(_udpSend, isTcp: false);

        _udpAck = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _udpAck.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udpAck.Bind(new IPEndPoint(IPAddress.Any, HostAckPort));

        AppDomain.CurrentDomain.ProcessExit += OnProcessExitSafety;
        WindowsInputHook.RawMouseLocalTick += OnExternalRawMouseTick;
        WindowsInputHook.RawInputOwnerChanged += OnRawInputOwnerChanged;

        _ackThread = new Thread(AckReceiveLoop) { IsBackground = true, Name = "TabletCursorAck" };
        _ackThread.Start();

        _rawThread = new Thread(RawInputLoop)
        {
            IsBackground = true,
            Name = "TabletCursorRaw",
            // 严格保持 Normal（低于 deskflow-core 的 AboveNormal），绝不抢占跨机键鼠钩子
            Priority = ThreadPriority.Normal
        };
        _rawThread.SetApartmentState(ApartmentState.STA);
        _rawThread.Start();
        Log.Info($"平板独立硬件光标通道已启动（发送 UDP {TabletCursorPort} / 回执 UDP {HostAckPort}）");
    }

    // ------------------------------------------------------------------ 纯内存编码辅助（供单元测试）

    /// <summary>把虚拟副屏内的物理像素坐标归一化到 0..65535。</summary>
    /// <param name="pos">当前全局物理像素坐标。</param>
    /// <param name="origin">虚拟副屏左上角坐标。</param>
    /// <param name="size">虚拟副屏像素宽或高。</param>
    public static ushort NormalizeCoordinate(int pos, int origin, int size)
    {
        if (size <= 1) return 0;
        var rel = Math.Clamp(pos - origin, 0, size - 1);
        return (ushort)Math.Clamp((int)Math.Round((double)rel * 65535.0 / (size - 1)), 0, 65535);
    }

    /// <summary>编码 16 字节固定长度硬件光标 UDP 报文（零堆分配，字节 14 携带虚拟屏真实 DPI 百分比）。</summary>
    /// <param name="dst">目标 16 字节缓冲区。</param>
    /// <param name="seq">单调递增序号。</param>
    /// <param name="normX">归一化 X（0..65535）。</param>
    /// <param name="normY">归一化 Y（0..65535）。</param>
    /// <param name="visible">光标是否可见。</param>
    /// <param name="shape">光标形态编号。</param>
    /// <param name="dpiPercent">虚拟屏 Windows 缩放百分比（例如 100 / 125 / 150 / 175）。</param>
    /// <param name="preRotationFlag">预旋转方向标记：0=不旋转，1=+90°顺时针，2=-90°逆时针。</param>
    public static void EncodePacket(Span<byte> dst, uint seq, ushort normX, ushort normY, bool visible, byte shape, byte dpiPercent = 125, byte preRotationFlag = 0)
    {
        BinaryPrimitives.WriteUInt32BigEndian(dst[..4], MagicCursor);
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(4, 4), seq);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(8, 2), normX);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(10, 2), normY);
        dst[12] = visible ? (byte)1 : (byte)0;
        dst[13] = shape;
        dst[14] = dpiPercent;
        dst[15] = preRotationFlag;
    }

    // ------------------------------------------------------------------ Raw Input 1000Hz 采集与发送

    private void RawInputLoop()
    {
        _rawThreadId = GetCurrentThreadId();
        if (TimeBeginPeriod(1) == 0) _timerBoosted = true;
        var module = GetModuleHandle(null);
        try
        {
            _wndProc = WindowProc;
            var className = $"{WindowClassName}_{Interlocked.Increment(ref _classSeq)}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = module,
                lpszClassName = className
            };
            if (RegisterClassEx(ref wc) != 0)
            {
                _windowClassName = className;
                _hwnd = CreateWindowEx(0, className, "Moonlight Hub TabletCursor", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, module, IntPtr.Zero);
            }
            if (_hwnd != IntPtr.Zero)
            {
                // 延迟到确实存在平板虚拟副屏串流目标时才挂接 Raw Input，无虚拟屏的机器（如仅主屏对端）零输入钩子开销
                SetTimer(_hwnd, new IntPtr(1), 50, IntPtr.Zero);
            }

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("平板独立硬件光标线程异常: " + ex.Message);
        }
        finally
        {
            RestoreHostCursorIfHidden();
            if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
            if (_windowClassName != null) { UnregisterClass(_windowClassName, module); _windowClassName = null; }
            GC.KeepAlive(_wndProc);
            if (_timerBoosted) { TimeEndPeriod(1); _timerBoosted = false; }
        }
    }

    /// <summary>显示器拓扑变化时立即允许刷新目标虚拟屏坐标并立刻唤醒发送线程。</summary>
    public void InvalidateTarget()
    {
        Interlocked.Exchange(ref _lastDiscoveryTicks, 0);
        WakeImmediate();
    }

    /// <summary>切屏返回或状态变化时立即唤醒硬件光标发送线程，无需等待 50ms 定时器。</summary>
    public void WakeImmediate()
    {
        var hwnd = _hwnd;
        if (!_disposed && hwnd != IntPtr.Zero)
            PostMessage(hwnd, WM_APP_WAKE, IntPtr.Zero, IntPtr.Zero);
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (!_disposed)
        {
            if (msg == WM_INPUT)
            {
                // 当键鼠停在对端电脑或尚未有平板串流目标时，纳秒级直通 DefWindowProc，零额外开销
                if (_settings.TabletHardwareCursor && _hasTarget && !_isOnRemotePeer())
                    SampleAndDispatch(forceHeartbeat: false);
                // Win32 规范要求处理 WM_INPUT 后必须交回 DefWindowProc 清理内核原始输入缓冲区
                return DefWindowProc(hwnd, msg, wParam, lParam);
            }
            if (msg == WM_APP_MOUSE_TICK)
            {
                Interlocked.Exchange(ref _externalTickQueued, 0);
                if (_settings.TabletHardwareCursor && _hasTarget && !_isOnRemotePeer())
                    SampleAndDispatch(forceHeartbeat: false);
                return IntPtr.Zero;
            }
            if (msg == WM_TIMER || msg == WM_APP_WAKE)
            {
                RefreshTargetIfDue();
                SampleAndDispatch(forceHeartbeat: true);
                return IntPtr.Zero;
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void SampleAndDispatch(bool forceHeartbeat)
    {
        var confirmed = _settings.TabletHardwareCursor && TabletOverlayConfirmed;
        SyncSunshineStreamCursor(hideInStream: confirmed);

        if (!_settings.TabletHardwareCursor || !_hasTarget || _tabletEndPoint is not { } ep)
        {
            _wasInTablet = false;
            _lastShapeQueryTimestamp = 0;
            if (_hostCursorHidden) RestoreHostCursorIfHidden();
            if (_tabletCursorVisible && _tabletEndPoint is { } prevEp)
            {
                for (var i = 0; i < 3; i++) SendRaw(prevEp, 0, 0, false, ShapeArrow);
                _tabletCursorVisible = false;
                _lastX = int.MinValue;
            }
            return;
        }

        // 键鼠切到对端电脑（如 qingxian）时立刻隐藏平板光标，但仍每 500ms 发送心跳保活，防止回来时重新握手闪烁
        if (_isOnRemotePeer())
        {
            _wasInTablet = false;
            _lastShapeQueryTimestamp = 0;
            if (_hostCursorHidden) RestoreHostCursorIfHidden();
            if (_tabletCursorVisible)
            {
                for (var i = 0; i < 3; i++) SendRaw(ep, 0, 0, false, ShapeArrow);
                _tabletCursorVisible = false;
                _lastX = int.MinValue;
            }
            else if (forceHeartbeat && (DateTime.UtcNow.Ticks - _lastSentTicks) > TimeSpan.FromMilliseconds(500).Ticks)
            {
                SendRaw(ep, 0, 0, false, ShapeArrow);
            }
            return;
        }

        if (!GetCursorPos(out var pt)) return;
        var inTablet = pt.X >= _monLeft && pt.X < _monLeft + _monWidth
                    && pt.Y >= _monTop && pt.Y < _monTop + _monHeight;

        if (!inTablet)
        {
            _wasInTablet = false;
            _lastShapeQueryTimestamp = 0;
            if (_hostCursorHidden) RestoreHostCursorIfHidden();
            if (_tabletCursorVisible)
            {
                for (var i = 0; i < 3; i++) SendRaw(ep, 0, 0, false, ShapeArrow);
                _tabletCursorVisible = false;
                _lastX = int.MinValue;
            }
            else if (forceHeartbeat && (DateTime.UtcNow.Ticks - _lastSentTicks) > TimeSpan.FromMilliseconds(500).Ticks)
            {
                SendRaw(ep, 0, 0, false, ShapeArrow);
            }
            return;
        }

        // 光标形态与系统可见性按 16ms 缓存，避免 1000Hz WM_INPUT 每次跨内核调用 GetCursorInfo；
        // 首次进入副屏或心跳触发时立即刷新，GetCursorPos 与 UDP 发送仍保持全速 1000Hz。
        var enteredTablet = !_wasInTablet;
        _wasInTablet = true;
        var nowSw = System.Diagnostics.Stopwatch.GetTimestamp();
        byte shape;
        if (forceHeartbeat || enteredTablet || _lastShapeQueryTimestamp == 0 || (nowSw - _lastShapeQueryTimestamp) >= CursorShapeCacheTicks)
        {
            // 注意：不再因 Windows 触屏抑制 (CURSOR_SUPPRESSED=0x2) 或打字隐藏指针 (MouseVanish) 而隐藏平板硬件光标，
            // 否则在 Sunshine 已关闭视频流光标的情况下，平板触控、打字或跨屏返回后会出现“鼠标彻底消失”。
            shape = DetectCurrentCursorShape(out var sysVisible);
            _cachedShape = shape;
            _cachedSysVisible = sysVisible;
            _lastShapeQueryTimestamp = nowSw;
        }
        else
        {
            shape = _cachedShape;
        }

        // 优先使用 Sunshine 原生 GPU 隐藏（零 SetSystemCursor 副作用，连 Chrome/VS Code 自定义光标也彻底隐藏）；
        // 仅在旧版 Sunshine 明确不支持 /api/cursor 时回退到 SetSystemCursor。
        if (confirmed && _sunshineApiSupported == false) HideHostCursorIfVisible();
        else if (_hostCursorHidden) RestoreHostCursorIfHidden();

        var nowTicks = DateTime.UtcNow.Ticks;
        var becameVisible = !_tabletCursorVisible;
        var changed = pt.X != _lastX || pt.Y != _lastY || shape != _lastShape || becameVisible;
        if (!changed && (!forceHeartbeat || nowTicks - _lastSentTicks < TimeSpan.FromMilliseconds(120).Ticks))
            return;
        _lastX = pt.X;
        _lastY = pt.Y;
        _lastShape = shape;
        _tabletCursorVisible = true;
        var u = NormalizeCoordinate(pt.X, _monLeft, _monWidth);
        var v = NormalizeCoordinate(pt.Y, _monTop, _monHeight);
        SendRaw(ep, u, v, true, shape);
        // 刚进入平板时连发一帧冗余包，避免局域网 Wi-Fi 单包丢包导致鼠标延迟出现
        if (becameVisible) SendRaw(ep, u, v, true, shape);
    }

    private void SendRaw(IPEndPoint ep, ushort u, ushort v, bool visible, byte shape)
    {
        var sock = _udpSend;
        if (sock == null || _disposed) return;
        var seq = unchecked(++_seq);
        if (seq == 0) seq = ++_seq;
        EncodePacket(_sendBuf, seq, u, v, visible, shape, _monDpiPercent, _preRotationFlag);
        _lastSentTicks = DateTime.UtcNow.Ticks;
        try { sock.SendTo(_sendBuf, 0, PacketSize, SocketFlags.None, ep); }
        catch { }
    }

    // ------------------------------------------------------------------ 目标自动探测与回执接收

    private void RefreshTargetIfDue()
    {
        var now = DateTime.UtcNow.Ticks;
        var interval = (TabletOverlayConfirmed && !_hasTarget)
            ? TimeSpan.FromMilliseconds(500).Ticks
            : TimeSpan.FromSeconds(10).Ticks;
        if (now - Interlocked.Read(ref _lastDiscoveryTicks) < interval) return;
        Interlocked.Exchange(ref _lastDiscoveryTicks, now);

        var confirmedNow = TabletOverlayConfirmed;
        if (!confirmedNow)
        {
            SyncSunshineStreamCursor(hideInStream: false);
            if (_hostCursorHidden) RestoreHostCursorIfHidden();
        }
        else
        {
            // 若 Sunshine 发生过重启，PID 变化后自动重新同步 display_cursor=false
            var activeRt = _instances.All.FirstOrDefault(rt => rt.State == InstanceState.Streaming)
                        ?? _instances.All.FirstOrDefault();
            if (activeRt != null && activeRt.Pid != 0 && activeRt.Pid != _sunshineTrackedPid)
            {
                lock (_sunshineCursorGate)
                {
                    _sunshineTrackedPid = activeRt.Pid;
                    _sunshineAppliedHidden = false;
                    _sunshineApiSupported = null;
                }
                SyncSunshineStreamCursor(hideInStream: true);
            }
        }
        // 键鼠正控制对端电脑且已经完成目标探测时不调用 QueryDisplayConfig，避免在 win32k 锁上干扰跨机键鼠；
        // 若平板刚连上握手且尚未探测到虚拟屏，则允许立即完成这一次探测。
        if (_isOnRemotePeer() && (_hasTarget || !confirmedNow)) return;
        // 若本机既无任何正在串流的实例也未收到平板回��，直接跳过枚举并撤销 Raw Input 监听（零内核开销）
        if (!TabletOverlayConfirmed && !_instances.All.Any(rt => rt.State == InstanceState.Streaming))
        {
            _hasTarget = false;
            SetRawInputRegistration(enable: false);
            return;
        }

        try
        {
            var displays = DisplayManager.Enumerate();
            var virt = displays.FirstOrDefault(d => d.IsVirtual && d.IsReady);
            if (virt == null)
            {
                _hasTarget = false;
                SetRawInputRegistration(enable: false);
                return;
            }

            var ip = DiscoverStreamingPeerIp();
            if (ip == null)
            {
                if (!TabletOverlayConfirmed)
                {
                    _hasTarget = false;
                    SetRawInputRegistration(enable: false);
                }
                return;
            }

            _monLeft = virt.PositionX;
            _monTop = virt.PositionY;
            _monWidth = virt.Width;
            _monHeight = virt.Height;
            var dpi = PointerSpeedManager.GetWindowsScalePercent(virt.GdiName);
            _monDpiPercent = (byte)Math.Clamp(dpi > 0 ? dpi : 125, 75, 250);
            _preRotationFlag = DetectPreRotationFlag();
            _tabletEndPoint = new IPEndPoint(ip, TabletCursorPort);
            _hasTarget = true;
            SetRawInputRegistration(enable: true);
        }
        catch { }
    }

    /// <summary>读取当前活动 Sunshine 实例的 windows_client_pre_rotation 配置（0/1/-1）。</summary>
    private byte DetectPreRotationFlag()
    {
        try
        {
            var streaming = _instances.All.FirstOrDefault(rt => rt.State == InstanceState.Streaming)
                         ?? _instances.All.FirstOrDefault();
            if (streaming == null) return 0;
            var cfg = _instances.ReadConfig(streaming.Spec);
            if (!cfg.TryGetValue("windows_client_pre_rotation", out var raw)) return 0;
            if (!int.TryParse(raw.Trim(), out var steps)) return 0;
            return steps > 0 ? (byte)1 : steps < 0 ? (byte)2 : (byte)0;
        }
        catch { return 0; }
    }

    private const uint RIDEV_REMOVE = 0x00000001;

    /// <summary>按需挂载/卸载全局鼠标 Raw Input 接收器，确保空闲或仅主屏设备完全零钩子开销。</summary>
    /// <param name="enable">true 启用 Raw Input 监听；false 卸载监听。</param>
    private void OnExternalRawMouseTick()
    {
        if (_disposed || !_settings.TabletHardwareCursor || !_hasTarget || _isOnRemotePeer()) return;
        var hwnd = _hwnd;
        if (hwnd == IntPtr.Zero) return;
        if (Interlocked.Exchange(ref _externalTickQueued, 1) == 0)
            PostMessage(hwnd, WM_APP_MOUSE_TICK, IntPtr.Zero, IntPtr.Zero);
    }

    private void OnRawInputOwnerChanged(bool nativeOwnsRawInput)
    {
        if (nativeOwnsRawInput)
        {
            _rawRegistered = false;
        }
        else if (!_disposed && _hwnd != IntPtr.Zero)
        {
            InvalidateTarget();
            PostMessage(_hwnd, WM_APP_WAKE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void SetRawInputRegistration(bool enable)
    {
        // 原生 KVM 已持有本进程唯一的鼠标 Raw Input 注册，严禁覆写或卸载（改由 RawMouseLocalTick 零冲突转发）
        if (WindowsInputHook.IsRawInputOwner)
        {
            _rawRegistered = false;
            return;
        }
        if (_hwnd == IntPtr.Zero || enable == _rawRegistered) return;
        var rid = new RAWINPUTDEVICE
        {
            usUsagePage = 0x01,
            usUsage = 0x02,
            dwFlags = enable ? RIDEV_INPUTSINK : RIDEV_REMOVE,
            hwndTarget = enable ? _hwnd : IntPtr.Zero
        };
        if (RegisterRawInputDevices([rid], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
            _rawRegistered = enable;
    }

    private IPAddress? DiscoverStreamingPeerIp()
    {
        if (TabletOverlayConfirmed && _tabletEndPoint is { } ackEp)
            return ackEp.Address;

        try
        {
            var sunshinePorts = new HashSet<int>();
            foreach (var rt in _instances.All)
            {
                sunshinePorts.Add(rt.Spec.Port);
                sunshinePorts.Add(rt.Spec.Port - 5);
                sunshinePorts.Add(rt.Spec.Port + 21);
            }
            var conns = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections();
            foreach (var c in conns)
            {
                if (c.State is not (TcpState.Established or TcpState.TimeWait or TcpState.CloseWait)) continue;
                if (!sunshinePorts.Contains(c.LocalEndPoint.Port)) continue;
                var addr = c.RemoteEndPoint.Address;
                if (addr.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr))
                    return addr;
            }
        }
        catch { }

        return _tabletEndPoint?.Address;
    }

    private void AckReceiveLoop()
    {
        var buf = new byte[32];
        while (!_disposed && _udpAck is { } sock)
        {
            try
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                var n = sock.ReceiveFrom(buf, ref from);
                if (n < 4) continue;
                var magic = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(0, 4));
                var ip = ((IPEndPoint)from).Address;
                if (magic == MagicAck)
                {
                    var wasConfirmed = TabletOverlayConfirmed;
                    Volatile.Write(ref _lastAckTicks, DateTime.UtcNow.Ticks);
                    if (_tabletEndPoint == null || !_tabletEndPoint.Address.Equals(ip))
                        _tabletEndPoint = new IPEndPoint(ip, TabletCursorPort);
                    if (!wasConfirmed || !_hasTarget)
                    {
                        InvalidateTarget();
                        SyncSunshineStreamCursor(hideInStream: true);
                        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_APP_WAKE, IntPtr.Zero, IntPtr.Zero);
                        if (!wasConfirmed)
                            Log.Info($"平板独立硬件光标已握手激活: {ip}:{TabletCursorPort}（DPI={_monDpiPercent}%，已通知 Sunshine 关闭视频流光标叠加）");
                    }
                }
                else if (magic == MagicDetach)
                {
                    Volatile.Write(ref _lastAckTicks, 0);
                    SyncSunshineStreamCursor(hideInStream: false);
                    RestoreHostCursorIfHidden();
                    Log.Info($"平板独立硬件光标已断开 ({ip})，已立即恢复 Sunshine 视频流光标");
                }
            }
            catch
            {
                if (_disposed) break;
            }
        }
    }

    // ------------------------------------------------------------------ 主机光标形态识别与标准 32x32 透明隐显

    private void CaptureSystemCursorHandles()
    {
        lock (_gate)
        {
            _cursorHandleToShape.Clear();
            RegisterCursor(32512, ShapeArrow);     // IDC_ARROW
            RegisterCursor(32513, ShapeIBeam);     // IDC_IBEAM
            RegisterCursor(32649, ShapeHand);      // IDC_HAND
            RegisterCursor(32515, ShapeCross);     // IDC_CROSS
            RegisterCursor(32514, ShapeWait);      // IDC_WAIT
            RegisterCursor(32650, ShapeWait);      // IDC_APPSTARTING
            RegisterCursor(32644, ShapeSizeWE);    // IDC_SIZEWE
            RegisterCursor(32645, ShapeSizeNS);    // IDC_SIZENS
            RegisterCursor(32642, ShapeSizeNWSE);  // IDC_SIZENWSE
            RegisterCursor(32643, ShapeSizeNESW);  // IDC_SIZENESW
            RegisterCursor(32646, ShapeSizeAll);   // IDC_SIZEALL
        }
    }

    private void RegisterCursor(int idc, byte shape)
    {
        var h = LoadCursor(IntPtr.Zero, new IntPtr(idc));
        if (h != IntPtr.Zero) _cursorHandleToShape[h] = shape;
    }

    private byte DetectCurrentCursorShape(out bool visible)
    {
        var ci = new CURSORINFO { cbSize = (uint)Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci)) { visible = true; return ShapeArrow; }
        visible = (ci.flags & CURSOR_SHOWING) != 0;
        lock (_gate)
            return _cursorHandleToShape.TryGetValue(ci.hCursor, out var shape) ? shape : ShapeArrow;
    }

    private void HideHostCursorIfVisible()
    {
        lock (_gate)
        {
            if (_hostCursorHidden) return;
            var cw = Math.Max(32, GetSystemMetrics(SM_CXCURSOR));
            var ch = Math.Max(32, GetSystemMetrics(SM_CYCURSOR));
            var planeBytes = ((cw + 7) / 8) * ch;
            var andMask = new byte[planeBytes];
            Array.Fill(andMask, (byte)0xFF);
            var xorMask = new byte[planeBytes]; // 全 0 + AND 全 1 = 100% 透明标准光标

            var applied = 0;
            foreach (var ocr in BlankableOcrIds)
            {
                var blank = CreateCursor(IntPtr.Zero, 0, 0, cw, ch, andMask, xorMask);
                if (blank == IntPtr.Zero) continue;
                if (SetSystemCursor(blank, ocr)) applied++;
                else DestroyCursor(blank);
            }
            if (applied > 0)
            {
                _hostCursorHidden = true;
                CaptureSystemCursorHandles();
            }
        }
    }

    private void RestoreHostCursorIfHidden()
    {
        lock (_gate)
        {
            if (!_hostCursorHidden) return;
            SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
            _hostCursorHidden = false;
            CaptureSystemCursorHandles();
        }
    }

    private void SyncSunshineStreamCursor(bool hideInStream)
    {
        bool shouldLaunch;
        lock (_sunshineCursorGate)
        {
            _sunshineDesiredHidden = hideInStream;
            if (_sunshineApiSupported == false) return;
            if (_sunshineAppliedHidden == hideInStream && _sunshineApiSupported == true) return;
            if (_sunshineSyncRunning) return;
            if (_lastSunshineSyncFailTicks > 0 && DateTime.UtcNow.Ticks - _lastSunshineSyncFailTicks < TimeSpan.FromSeconds(1).Ticks) return;
            _sunshineSyncRunning = true;
            shouldLaunch = true;
        }
        if (!shouldLaunch) return;

        _ = Task.Run(async () =>
        {
            while (true)
            {
                bool targetHidden;
                lock (_sunshineCursorGate)
                {
                    targetHidden = _sunshineDesiredHidden;
                }

                var rt = _instances.All.FirstOrDefault(r => r.State == InstanceState.Streaming)
                      ?? _instances.All.FirstOrDefault(r => r.Pid > 0)
                      ?? _instances.All.FirstOrDefault();
                if (rt == null)
                {
                    lock (_sunshineCursorGate) { _sunshineSyncRunning = false; }
                    return;
                }

                var api = new SunshineApi(rt.Spec.Port, _settings.GetUser(rt.Spec.Id), _settings.GetPassword(rt.Spec.Id));
                var (ok, supported, msg) = await api.SetStreamCursorVisibleAsync(!targetHidden).ConfigureAwait(false);

                lock (_sunshineCursorGate)
                {
                    _sunshineTrackedPid = rt.Pid;
                    if (!supported)
                    {
                        _sunshineApiSupported = false;
                        _sunshineSyncRunning = false;
                        Log.Warn($"Sunshine 实例 {rt.Spec.Id} 不支持 /api/cursor，回退到系统光标隐藏");
                        return;
                    }
                    if (ok)
                    {
                        _sunshineApiSupported = true;
                        _sunshineAppliedHidden = targetHidden;
                        if (targetHidden && _hostCursorHidden) RestoreHostCursorIfHidden();
                    }
                    if (_sunshineDesiredHidden == _sunshineAppliedHidden && ok)
                    {
                        _sunshineSyncRunning = false;
                        return;
                    }
                    if (!ok)
                    {
                        _lastSunshineSyncFailTicks = DateTime.UtcNow.Ticks;
                        _sunshineSyncRunning = false;
                        return;
                    }
                    _lastSunshineSyncFailTicks = 0;
                }
            }
        });
    }

    private void OnProcessExitSafety(object? sender, EventArgs e) => RestoreHostCursorIfHidden();

    private static void EnsureAckFirewallRule()
    {
        const string name = "Moonlight Hub 平板独立鼠标回执";
        var (code, _) = ProcessUtil.Run("netsh.exe", $"advfirewall firewall show rule name=\"{name}\"", 10000);
        if (code == 0) return;
        ProcessUtil.Run("netsh.exe", $"advfirewall firewall add rule name=\"{name}\" dir=in action=allow protocol=UDP localport={HostAckPort} profile=any", 10000);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExitSafety;
        WindowsInputHook.RawMouseLocalTick -= OnExternalRawMouseTick;
        WindowsInputHook.RawInputOwnerChanged -= OnRawInputOwnerChanged;
        try
        {
            var rt = _instances.All.FirstOrDefault(r => r.State == InstanceState.Streaming)
                  ?? _instances.All.FirstOrDefault(r => r.Pid > 0);
            if (rt != null && _sunshineAppliedHidden)
            {
                var api = new SunshineApi(rt.Spec.Port, _settings.GetUser(rt.Spec.Id), _settings.GetPassword(rt.Spec.Id));
                api.SetStreamCursorVisibleAsync(true).Wait(800);
            }
        }
        catch { }
        RestoreHostCursorIfHidden();
        if (_tabletEndPoint is { } ep && _udpSend != null)
        {
            for (var i = 0; i < 3; i++) SendRaw(ep, 0, 0, false, ShapeArrow);
        }
        if (_rawThreadId != 0) PostThreadMessage(_rawThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try { _udpAck?.Close(); _udpAck?.Dispose(); } catch { }
        try { _udpSend?.Close(); _udpSend?.Dispose(); } catch { }
        try { _rawThread?.Join(1000); } catch { }
        try { _ackThread?.Join(500); } catch { }
    }

    // ------------------------------------------------------------------ Win32 interop

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra; public int cbWndExtra;
        public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor; public IntPtr hbrBackground;
        public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort usUsagePage; public ushort usUsage; public uint dwFlags; public IntPtr hwndTarget; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public uint cbSize; public uint flags; public IntPtr hCursor; public POINT ptScreenPos; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool UnregisterClass(string className, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreateCursor(IntPtr hInst, int xHotSpot, int yHotSpot, int nWidth, int nHeight, byte[] pvANDPlane, byte[] pvXORPlane);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyCursor(IntPtr hCursor);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetSystemCursor(IntPtr hcur, uint id);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint uPeriod);
}
