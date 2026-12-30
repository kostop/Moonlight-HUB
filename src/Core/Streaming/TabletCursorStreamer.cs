using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MoonlightHub.Core;

/// <summary>
/// 平板独立硬件光标零延迟直传引擎（把鼠标单独从 H.264 视频流里拿出来）：
/// - 在主控 PC 上通过 Raw Input (1000Hz) 实时读取指针坐标、真实显示器 DPI 与系统光标形态；
/// - Raw Input 回调内直接非阻塞发送 20 字节固定 UDP 包（含微秒时间戳、真实 DPI 缩放比、DSCP EF 0xB8），零 PostMessage 队列跳数；
/// - 光标在平板副屏内移动后的 50ms 窗口内，由 Highest + MMCSS Games 线程配合高精度可等待定时器维持最低 250Hz（4ms）稳态重发，随后回退原有心跳；
/// - 仅在收到平板端 "MHCA" 实时存活回执 (<3.5s) 且指针位于平板副屏内时隐藏主机侧重叠光标；
/// - 指针离开副屏、切到对端电脑、平板关闭 ("MHCD")、回执超时或进程退出时，毫秒级还原系统真实光标。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TabletCursorStreamer : IDisposable
{
    public const int TabletCursorPort = 24995;
    public const int HostAckPort = 24996;
    public const int PacketSize = 20;
    public const uint MagicCursor = 0x4D484352u; // "MHCR"
    public const uint MagicAck = 0x4D484341u;    // "MHCA"
    public const uint MagicDetach = 0x4D484344u; // "MHCD"

    public const int ActiveResendIntervalMs = 4;  // 250Hz 稳态最低发送率
    public const int ActiveResendWindowMs = 50;   // 最后一次移动后维持 250Hz 重发的窗口时长
    public const int InsideHeartbeatMs = 120;     // 静止在平板副屏内时的心跳间隔
    public const int OutsideHeartbeatMs = 500;    // 在主屏或对端电脑时的心跳间隔
    private const int IdlePollMs = 50;
    private const long MinWaitUs = 500;           // 定时器最小等待 0.5ms，避免空转烧 CPU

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
    private const uint WM_APP_WAKE = 0x8001;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint SPI_SETCURSORS = 0x0057;
    private const uint CURSOR_SHOWING = 0x00000001;
    private const int SM_CXCURSOR = 13;
    private const int SM_CYCURSOR = 14;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const uint WAIT_FAILED = 0xFFFFFFFF;
    private const uint QS_ALLINPUT = 0x04FF;
    private const uint PM_REMOVE = 0x0001;
    private const uint INFINITE = 0xFFFFFFFF;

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

    private sealed record TargetInfo(
        int Left,
        int Top,
        int Width,
        int Height,
        byte DpiPercent,
        byte PreRotationFlag,
        IPEndPoint EndPoint);

    /// <summary>定时重发调度决策（纯值类型，供单元测试验证 250Hz 重发与心跳回退逻辑）。</summary>
    /// <param name="ShouldSend">本次唤醒是否应立即发送一帧最新坐标包。</param>
    /// <param name="InBurstWindow">是否仍处于移动后的 50ms 稳态 250Hz 重发窗口内。</param>
    /// <param name="NextWaitUs">下次唤醒前的建议等待微秒数。</param>
    public readonly record struct SendScheduleDecision(bool ShouldSend, bool InBurstWindow, int NextWaitUs);

    /// <summary>直接坐标快速发送路径的纯内存决策结果（供单元测试验证）。</summary>
    /// <param name="ShouldSend">是否需要立即发送数据包。</param>
    /// <param name="Visible">目标光标是否可见（false 表示刚离开副屏需连发隐藏包）。</param>
    /// <param name="IsTransitionBurst">是否为进入/离开副屏的边界过渡（需冗余发包并唤醒后台线程）。</param>
    /// <param name="NormX">归一化 X（0..65535）。</param>
    /// <param name="NormY">归一化 Y（0..65535）。</param>
    public readonly record struct LocalPositionDecision(bool ShouldSend, bool Visible, bool IsTransitionBurst, ushort NormX, ushort NormY);

    private readonly HubSettings _settings;
    private readonly SunshineInstanceManager _instances;
    private readonly Func<bool> _isOnRemotePeer;
    private readonly Dictionary<IntPtr, byte> _cursorHandleToShape = new();
    private readonly object _gate = new();
    private readonly object _sendGate = new();
    private readonly AutoResetEvent _wakeEvent = new(false);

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
    private bool _timerBoosted;
    private volatile bool _disposed;

    // 热路径共享状态（_target 整体原子替换，避免多字段撕裂读）
    private volatile TargetInfo? _target;
    private volatile IPAddress? _lastAckIp;
    private long _lastAckTicks;
    private long _lastDiscoveryTicks;
    private long _lastHousekeepingSw;
    private long _lastSentSw;
    private long _lastMoveSw;
    private long _lastLocalHookSw;
    private uint _seq;
    private int _timerInBurstMode;

    private static readonly long CursorShapeCacheTicks = Stopwatch.Frequency * 8 / 1000;
    private static readonly long LocalHookFreshTicks = Stopwatch.Frequency * 20 / 1000;
    private static readonly long HousekeepingIntervalTicks = Stopwatch.Frequency * IdlePollMs / 1000;
    private static readonly long OutsideHeartbeatTicks = Stopwatch.Frequency * OutsideHeartbeatMs / 1000;

    private volatile bool _tabletCursorVisible;
    private bool _hostCursorHidden;
    private volatile bool _wasInTablet;
    private long _lastShapeQueryTimestamp;
    private int _cachedShape = ShapeArrow;
    private bool _cachedSysVisible = true;
    private int _lastX = int.MinValue;
    private int _lastY = int.MinValue;
    private ushort _lastU;
    private ushort _lastV;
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

    public string ActiveTabletIp => _target?.EndPoint.Address.ToString() ?? string.Empty;

    /// <summary>最近一次收到平板 "MHCA" 存活回执的 IP 地址（用于判断当前光标通道是否已切至 USB 网段）。</summary>
    public IPAddress? LastAckIp => _lastAckIp;

    /// <summary>收到平板首次/重连握手回执（MHCA）时触发（此前确认态为 false）。</summary>
    public event Action<IPAddress>? TabletConnected;

    /// <summary>收到平板断开通知（MHCD）时触发；第二个参数为 true 表示平板息屏（reason=1），false 表示退出串流或旧版 4B 包。</summary>
    public event Action<IPAddress, bool>? TabletDetached;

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

        var sendSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        KvmSecureChannel.TryApplyLowLatencySocketOptions(sendSock, isTcp: false);
        try { sendSock.Blocking = false; } catch { }
        _udpSend = sendSock;

        _udpAck = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _udpAck.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udpAck.Bind(new IPEndPoint(IPAddress.Any, HostAckPort));

        AppDomain.CurrentDomain.ProcessExit += OnProcessExitSafety;
        WindowsInputHook.RawMouseLocalTick += OnExternalRawMouseTick;
        WindowsInputHook.RawInputOwnerChanged += OnRawInputOwnerChanged;
        WindowsInputHook.LocalMouseMoved += TryFastSendOnLocalPosition;

        _ackThread = new Thread(AckReceiveLoop) { IsBackground = true, Name = "TabletCursorAck" };
        _ackThread.Start();

        _rawThread = new Thread(RawInputLoop)
        {
            IsBackground = true,
            Name = "TabletCursorRaw",
            Priority = ThreadPriority.Highest
        };
        _rawThread.SetApartmentState(ApartmentState.STA);
        _rawThread.Start();
        Log.Info($"平板独立硬件光标通道已启动（发送 UDP {TabletCursorPort} / 回执 UDP {HostAckPort} / {PacketSize}B / 250Hz 稳态重发）");
    }

    // ------------------------------------------------------------------ 纯内存编码与调度辅助（供单元测试）

    /// <summary>解析平板回传的 4/5 字节控制包（纯内存，供单元测试）：可选第 5 字节为 1 表示平板息屏断开。</summary>
    /// <param name="data">收到的 UDP 载荷。</param>
    /// <param name="magic">大端 4 字节魔数。</param>
    /// <param name="screenOff">仅当魔数为 MHCD 且第 5 字节等于 1 时为 true。</param>
    internal static bool TryParseControlPacket(ReadOnlySpan<byte> data, out uint magic, out bool screenOff)
    {
        if (data.Length < 4)
        {
            magic = 0;
            screenOff = false;
            return false;
        }
        magic = BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
        screenOff = magic == MagicDetach && data.Length >= 5 && data[4] == 1;
        return true;
    }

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

    /// <summary>判定物理屏幕坐标是否落在目标矩形 [left, left+width) × [top, top+height) 内。</summary>
    public static bool IsPointInRect(int x, int y, int left, int top, int width, int height)
        => x >= left && x < left + width && y >= top && y < top + height;

    /// <summary>判定 WH_MOUSE_LL 最近提供的已提交坐标是否仍新鲜（新鲜期间禁用 GetCursorPos 回退，防止前后乒乓回跳）。</summary>
    public static bool IsLocalHookPositionFresh(long nowSw, long lastLocalHookSw, long freshWindowTicks)
        => lastLocalHookSw > 0 && nowSw >= lastLocalHookSw && (nowSw - lastLocalHookSw) < freshWindowTicks;

    /// <summary>解析硬件光标 UDP 目标 IP（纯函数，供单元测试验证：回执确认后即使 _target 与 TCP 均为空也必须保留 lastAckIp）。</summary>
    public static IPAddress? ResolvePeerIp(IPAddress? lastAckIp, bool ackConfirmed, IPAddress? currentTargetIp, IPAddress? tcpDiscoveredIp)
    {
        if (ackConfirmed && lastAckIp != null) return lastAckIp;
        return tcpDiscoveredIp ?? currentTargetIp ?? lastAckIp;
    }

    /// <summary>根据 WH_MOUSE_LL 提供的已提交物理坐标直接计算发送决策（零系统调用、供单元测试验证）。</summary>
    public static LocalPositionDecision EvaluateLocalPosition(
        int x, int y, int left, int top, int width, int height,
        bool wasVisible, int lastX, int lastY, byte cachedShape, byte lastShape)
    {
        if (!IsPointInRect(x, y, left, top, width, height))
            return wasVisible
                ? new LocalPositionDecision(ShouldSend: true, Visible: false, IsTransitionBurst: true, NormX: 0, NormY: 0)
                : default;

        var becameVisible = !wasVisible;
        var changed = x != lastX || y != lastY || cachedShape != lastShape || becameVisible;
        if (!changed) return default;

        return new LocalPositionDecision(
            ShouldSend: true,
            Visible: true,
            IsTransitionBurst: becameVisible,
            NormX: NormalizeCoordinate(x, left, width),
            NormY: NormalizeCoordinate(y, top, height));
    }

    /// <summary>把 Stopwatch 计数安全转换为回绕的 uint32 微秒时间戳（避免长运行时长乘法溢出）。</summary>
    /// <param name="ticks">Stopwatch 原始计数。</param>
    /// <param name="frequency">Stopwatch.Frequency（每秒计数）。</param>
    public static uint StopwatchTicksToMicros(long ticks, long frequency)
    {
        if (frequency <= 0) return 0;
        var whole = Math.DivRem(ticks, frequency, out var rem);
        if (rem < 0) { whole--; rem += frequency; }
        var us = unchecked((ulong)whole * 1_000_000UL + (ulong)rem * 1_000_000UL / (ulong)frequency);
        return (uint)us;
    }

    /// <summary>获取当前主机微秒时间戳（基于 Stopwatch，回绕 uint32）。</summary>
    public static uint GetHostTimestampMicros() => StopwatchTicksToMicros(Stopwatch.GetTimestamp(), Stopwatch.Frequency);

    /// <summary>将 Stopwatch 计数差值安全转换为非负微秒数。</summary>
    /// <param name="deltaTicks">两次 Stopwatch.GetTimestamp() 的差值。</param>
    /// <param name="frequency">Stopwatch.Frequency（每秒计数）。</param>
    public static long DeltaTicksToMicros(long deltaTicks, long frequency)
    {
        if (frequency <= 0 || deltaTicks <= 0) return 0;
        var whole = Math.DivRem(deltaTicks, frequency, out var rem);
        return whole * 1_000_000L + (long)((ulong)rem * 1_000_000UL / (ulong)frequency);
    }

    /// <summary>编码 20 字节固定长度硬件光标 UDP 报文（前 16 字节与旧协议完全一致，字节 16..19 为主机微秒时间戳 BE）。</summary>
    /// <param name="dst">目标 20 字节缓冲区。</param>
    /// <param name="seq">单调递增序号。</param>
    /// <param name="normX">归一化 X（0..65535）。</param>
    /// <param name="normY">归一化 Y（0..65535）。</param>
    /// <param name="visible">光标是否可见。</param>
    /// <param name="shape">光标形态编号。</param>
    /// <param name="dpiPercent">虚拟屏 Windows 缩放百分比（例如 100 / 125 / 150 / 175）。</param>
    /// <param name="preRotationFlag">预旋转方向标记：0=不旋转，1=+90°顺时针，2=-90°逆时针。</param>
    /// <param name="timestampUs">主机 Stopwatch 微秒时间戳（uint32 大端，自动回绕）。</param>
    public static void EncodePacket(
        Span<byte> dst,
        uint seq,
        ushort normX,
        ushort normY,
        bool visible,
        byte shape,
        byte dpiPercent = 125,
        byte preRotationFlag = 0,
        uint timestampUs = 0)
    {
        BinaryPrimitives.WriteUInt32BigEndian(dst[..4], MagicCursor);
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(4, 4), seq);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(8, 2), normX);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(10, 2), normY);
        dst[12] = visible ? (byte)1 : (byte)0;
        dst[13] = shape;
        dst[14] = dpiPercent;
        dst[15] = preRotationFlag;
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(16, 4), timestampUs);
    }

    /// <summary>计算下一次定时重发决策（纯函数，无系统调用）：移动后 50ms 内维持 250Hz(4ms) 稳态重发，之后回退原有心跳。</summary>
    /// <param name="inTabletVisible">当前光标是否位于平板副屏内且处于可见状态。</param>
    /// <param name="hasLastMove">是否记录过至少一次真实移动。</param>
    /// <param name="sinceMoveUs">距上次真实移动的微秒数。</param>
    /// <param name="sinceSentUs">距上次发包的微秒数。</param>
    /// <param name="idlePollUs">空闲轮询间隔（微秒，默认 50ms）。</param>
    public static SendScheduleDecision EvaluateSendSchedule(
        bool inTabletVisible,
        bool hasLastMove,
        long sinceMoveUs,
        long sinceSentUs,
        int idlePollUs = IdlePollMs * 1000)
    {
        const long resendIntervalUs = ActiveResendIntervalMs * 1000L;
        const long activeWindowUs = ActiveResendWindowMs * 1000L;
        const long insideHeartbeatUs = InsideHeartbeatMs * 1000L;
        const long outsideHeartbeatUs = OutsideHeartbeatMs * 1000L;

        if (inTabletVisible)
        {
            if (hasLastMove && sinceMoveUs >= 0 && sinceMoveUs < activeWindowUs)
            {
                if (sinceSentUs >= resendIntervalUs)
                    return new SendScheduleDecision(ShouldSend: true, InBurstWindow: true, NextWaitUs: ActiveResendIntervalMs * 1000);
                var remainUs = Math.Clamp(resendIntervalUs - Math.Max(0, sinceSentUs), MinWaitUs, resendIntervalUs);
                return new SendScheduleDecision(ShouldSend: false, InBurstWindow: true, NextWaitUs: (int)remainUs);
            }

            if (sinceSentUs >= insideHeartbeatUs)
                return new SendScheduleDecision(ShouldSend: true, InBurstWindow: false, NextWaitUs: idlePollUs);

            var hbRemain = Math.Clamp(insideHeartbeatUs - Math.Max(0, sinceSentUs), MinWaitUs, idlePollUs);
            return new SendScheduleDecision(ShouldSend: false, InBurstWindow: false, NextWaitUs: (int)hbRemain);
        }

        return new SendScheduleDecision(ShouldSend: sinceSentUs >= outsideHeartbeatUs, InBurstWindow: false, NextWaitUs: idlePollUs);
    }

    // ------------------------------------------------------------------ 高优先级发送线程与高精度定时器

    private void RawInputLoop()
    {
        _rawThreadId = GetCurrentThreadId();
        if (TimeBeginPeriod(1) == 0) _timerBoosted = true;

        var mmcssHandle = IntPtr.Zero;
        try
        {
            uint taskIndex = 0;
            mmcssHandle = AvSetMmThreadCharacteristicsW("Games", out taskIndex);
            if (mmcssHandle != IntPtr.Zero)
                Log.Info($"平板独立硬件光标线程已注册 MMCSS Games (task={taskIndex})");
        }
        catch { }

        var waitableTimer = IntPtr.Zero;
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

            waitableTimer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (waitableTimer == IntPtr.Zero)
                waitableTimer = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);

            var wakeHandle = _wakeEvent.SafeWaitHandle.DangerousGetHandle();
            var handles = waitableTimer != IntPtr.Zero ? new[] { wakeHandle, waitableTimer } : new[] { wakeHandle };

            var nextWaitUs = IdlePollMs * 1000;
            while (!_disposed)
            {
                uint fallbackTimeoutMs;
                if (waitableTimer != IntPtr.Zero)
                {
                    var due100ns = -Math.Max(MinWaitUs, nextWaitUs) * 10L;
                    SetWaitableTimer(waitableTimer, ref due100ns, 0, IntPtr.Zero, IntPtr.Zero, false);
                    fallbackTimeoutMs = INFINITE;
                }
                else
                {
                    fallbackTimeoutMs = (uint)Math.Max(1, (nextWaitUs + 999) / 1000);
                }

                var res = MsgWaitForMultipleObjects((uint)handles.Length, handles, false, fallbackTimeoutMs, QS_ALLINPUT);
                if (_disposed) break;

                if (res == WAIT_FAILED)
                {
                    Thread.Sleep(1);
                    nextWaitUs = IdlePollMs * 1000;
                    continue;
                }

                if (res == WAIT_OBJECT_0)
                {
                    nextWaitUs = RunPacerTick(wokenByEvent: true);
                }
                else if (res == WAIT_OBJECT_0 + (uint)handles.Length)
                {
                    var quit = false;
                    while (!_disposed && PeekMessage(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                    {
                        if (msg.message == WM_QUIT) { quit = true; break; }
                        TranslateMessage(ref msg);
                        DispatchMessage(ref msg);
                    }
                    if (quit) break;
                    nextWaitUs = RunPacerTick(wokenByEvent: false);
                }
                else
                {
                    // 高精度定时器到期（或无 timer 时的超时到期）
                    nextWaitUs = RunPacerTick(wokenByEvent: false);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("平板独立硬件光标线程异常: " + ex.Message);
        }
        finally
        {
            RestoreHostCursorIfHidden();
            if (waitableTimer != IntPtr.Zero) { CloseHandle(waitableTimer); waitableTimer = IntPtr.Zero; }
            if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
            if (_windowClassName != null) { UnregisterClass(_windowClassName, module); _windowClassName = null; }
            GC.KeepAlive(_wndProc);
            if (mmcssHandle != IntPtr.Zero)
            {
                try { AvRevertMmThreadCharacteristics(mmcssHandle); } catch { }
            }
            if (_timerBoosted) { TimeEndPeriod(1); _timerBoosted = false; }
        }
    }

    /// <summary>显示器拓扑变化时立即允许刷新目标虚拟屏坐标并立刻唤醒发送线程。</summary>
    public void InvalidateTarget()
    {
        Interlocked.Exchange(ref _lastDiscoveryTicks, 0);
        WakeImmediate();
    }

    /// <summary>切屏返回或状态变化时立即唤醒硬件光标发送线程，无需等待 50ms 轮询。</summary>
    public void WakeImmediate()
    {
        if (!_disposed)
        {
            try { _wakeEvent.Set(); } catch { }
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (!_disposed)
        {
            if (msg == WM_INPUT)
            {
                TryFastSendOnRawTick();
                // Win32 规范要求处理 WM_INPUT 后必须交回 DefWindowProc 清理内核原始输入缓冲区
                return DefWindowProc(hwnd, msg, wParam, lParam);
            }
            if (msg == WM_APP_WAKE)
            {
                WakeImmediate();
                return IntPtr.Zero;
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>
    /// WH_MOUSE_LL 本地移动热路径（直接复用 win32k 已提交的 info.pt，消除 GetCursorPos 54% 陈旧一拍问题）：
    /// 零 GetCursorPos、零 GetCursorInfo、零阻塞锁（Monitor.TryEnter），确保低级钩子回调在微秒级返回。
    /// </summary>
    private void TryFastSendOnLocalPosition(int x, int y)
    {
        if (_disposed || !_settings.TabletHardwareCursor || _isOnRemotePeer()) return;
        var target = _target;
        if (target == null) return;

        // 只要 WH_MOUSE_LL 有本地移动（含屏外及锁竞争），立即刷新新鲜标记，防止 RawTick/Pacer 用滞后 GetCursorPos 倒推坐标
        var nowSw = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastLocalHookSw, nowSw);

        var inTablet = IsPointInRect(x, y, target.Left, target.Top, target.Width, target.Height);
        if (!inTablet && !_tabletCursorVisible) return;

        if (!Monitor.TryEnter(_sendGate)) return;
        var wake = false;
        var hid = false;
        try
        {
            var shape = (byte)Volatile.Read(ref _cachedShape);
            var decision = EvaluateLocalPosition(
                x, y, target.Left, target.Top, target.Width, target.Height,
                _tabletCursorVisible, _lastX, _lastY, shape, _lastShape);
            if (!decision.ShouldSend) return;

            if (!decision.Visible)
            {
                for (var i = 0; i < 3; i++) SendRawLocked(target, 0, 0, false, ShapeArrow, nowSw);
                _tabletCursorVisible = false;
                _lastX = int.MinValue;
                _lastY = int.MinValue;
                _lastShape = 255;
                Volatile.Write(ref _lastMoveSw, 0);
                hid = true;
                wake = true;
            }
            else
            {
                _lastX = x;
                _lastY = y;
                _lastShape = shape;
                _lastU = decision.NormX;
                _lastV = decision.NormY;
                _tabletCursorVisible = true;
                Volatile.Write(ref _lastMoveSw, nowSw);
                SendRawLocked(target, decision.NormX, decision.NormY, true, shape, nowSw);
                if (decision.IsTransitionBurst)
                {
                    SendRawLocked(target, decision.NormX, decision.NormY, true, shape, nowSw);
                    wake = true;
                }
            }
        }
        finally
        {
            Monitor.Exit(_sendGate);
        }

        if (hid)
        {
            _wasInTablet = false;
            Interlocked.Exchange(ref _lastShapeQueryTimestamp, 0);
        }
        else if (Interlocked.CompareExchange(ref _timerInBurstMode, 1, 0) == 0)
        {
            wake = true;
        }
        if (wake) WakeImmediate();
    }

    /// <summary>
    /// Raw Input 回调热路径（零 PostMessage 跳数、零堆分配、非阻塞 UDP 发送）：
    /// 仅在位置/形态变化或进出平板边界时立即发包；Sunshine API 与系统光标隐显留给后台线程处理。
    /// </summary>
    private void TryFastSendOnRawTick()
    {
        if (_disposed || !_settings.TabletHardwareCursor || _isOnRemotePeer()) return;
        var target = _target;
        if (target == null) return;

        var nowSw = Stopwatch.GetTimestamp();
        // WH_MOUSE_LL 坐标新鲜（<20ms）时绝不调用 GetCursorPos（避免读到 0.3–1.7ms 陈旧位置导致光标倒退乒乓）；
        // 仅按 8ms 缓存刷新光标形态，形态变更时复用最新 (_lastU, _lastV) 重发。
        if (IsLocalHookPositionFresh(nowSw, Volatile.Read(ref _lastLocalHookSw), LocalHookFreshTicks))
        {
            if (!_tabletCursorVisible) return;
            var refreshedShape = GetCachedOrDetectShape(nowSw, forceRefresh: false, tryLockOnly: true, out _);
            lock (_sendGate)
            {
                if (!_tabletCursorVisible || refreshedShape == _lastShape) return;
                _lastShape = refreshedShape;
                SendRawLocked(target, _lastU, _lastV, true, refreshedShape, nowSw);
            }
            return;
        }

        if (!GetCursorPos(out var pt)) return;

        var inTablet = IsPointInRect(pt.X, pt.Y, target.Left, target.Top, target.Width, target.Height);

        if (!inTablet)
        {
            if (!_tabletCursorVisible) return;
            var hid = false;
            lock (_sendGate)
            {
                if (_tabletCursorVisible)
                {
                    for (var i = 0; i < 3; i++) SendRawLocked(target, 0, 0, false, ShapeArrow, nowSw);
                    _tabletCursorVisible = false;
                    _lastX = int.MinValue;
                    _lastY = int.MinValue;
                    _lastShape = 255;
                    Volatile.Write(ref _lastMoveSw, 0);
                    hid = true;
                }
            }
            if (hid)
            {
                _wasInTablet = false;
                Interlocked.Exchange(ref _lastShapeQueryTimestamp, 0);
                WakeImmediate();
            }
            return;
        }

        var enteredTablet = !_wasInTablet;
        if (enteredTablet) _wasInTablet = true;
        var shape = GetCachedOrDetectShape(nowSw, forceRefresh: enteredTablet, tryLockOnly: true, out _);

        var becameVisible = false;
        var sent = false;
        lock (_sendGate)
        {
            becameVisible = !_tabletCursorVisible;
            var changed = pt.X != _lastX || pt.Y != _lastY || shape != _lastShape || becameVisible;
            if (!changed) return;

            var u = NormalizeCoordinate(pt.X, target.Left, target.Width);
            var v = NormalizeCoordinate(pt.Y, target.Top, target.Height);
            _lastX = pt.X;
            _lastY = pt.Y;
            _lastShape = shape;
            _lastU = u;
            _lastV = v;
            _tabletCursorVisible = true;
            Volatile.Write(ref _lastMoveSw, nowSw);

            SendRawLocked(target, u, v, true, shape, nowSw);
            // 刚进入平板时连发一帧冗余包，避免局域网 Wi-Fi 单包丢包导致鼠标延迟出现
            if (becameVisible) SendRawLocked(target, u, v, true, shape, nowSw);
            sent = true;
        }

        if (!sent) return;
        // 首次进入平板需唤醒后台线程同步 Sunshine 光标隐显；连续移动仅在退出突发态时唤醒一次
        if (becameVisible || Interlocked.CompareExchange(ref _timerInBurstMode, 1, 0) == 0)
            WakeImmediate();
    }

    private int RunPacerTick(bool wokenByEvent)
    {
        var nowSw = Stopwatch.GetTimestamp();
        var prevHousekeeping = _lastHousekeepingSw;
        var doHousekeeping = wokenByEvent || prevHousekeeping == 0 || (nowSw - prevHousekeeping) >= HousekeepingIntervalTicks;
        if (doHousekeeping)
        {
            _lastHousekeepingSw = nowSw;
            RefreshTargetIfDue();
        }

        var target = _target;
        var confirmed = _settings.TabletHardwareCursor && TabletOverlayConfirmed;
        // 绝不在 _target == null（硬件光标尚未就绪）时隐藏 Sunshine 视频流光标
        if (doHousekeeping) SyncSunshineStreamCursor(hideInStream: confirmed && target != null);
        if (!_settings.TabletHardwareCursor || target == null)
        {
            ResetTabletStateAndHide(target, nowSw);
            Volatile.Write(ref _timerInBurstMode, 0);
            return IdlePollMs * 1000;
        }

        // 键鼠切到对端电脑时立刻隐藏平板光标，但仍每 500ms 发送心跳保活，防止回来时重新握手闪烁
        if (_isOnRemotePeer())
        {
            HideOrHeartbeatOutside(target, nowSw);
            Volatile.Write(ref _timerInBurstMode, 0);
            return IdlePollMs * 1000;
        }

        // WH_MOUSE_LL 坐标新鲜（<20ms）时直接复用其已写入的 _tabletCursorVisible / _lastX / _lastY / _lastU / _lastV，
        // 绝不调用 GetCursorPos 覆写造成前后乒乓回跳；静默 >=20ms 后才回退 GetCursorPos。
        var hookFresh = IsLocalHookPositionFresh(nowSw, Volatile.Read(ref _lastLocalHookSw), LocalHookFreshTicks);
        int curX = 0;
        int curY = 0;
        bool inTablet;
        if (hookFresh)
        {
            inTablet = _tabletCursorVisible;
            if (!inTablet)
            {
                _wasInTablet = false;
                Interlocked.Exchange(ref _lastShapeQueryTimestamp, 0);
                if (_hostCursorHidden) RestoreHostCursorIfHidden();
                lock (_sendGate)
                {
                    var lastSent = Volatile.Read(ref _lastSentSw);
                    if (lastSent == 0 || (nowSw - lastSent) >= OutsideHeartbeatTicks)
                        SendRawLocked(target, 0, 0, false, ShapeArrow, nowSw);
                }
                Volatile.Write(ref _timerInBurstMode, 0);
                return IdlePollMs * 1000;
            }
        }
        else
        {
            if (!GetCursorPos(out var pt))
            {
                Volatile.Write(ref _timerInBurstMode, 0);
                return IdlePollMs * 1000;
            }
            curX = pt.X;
            curY = pt.Y;
            inTablet = IsPointInRect(curX, curY, target.Left, target.Top, target.Width, target.Height);
            if (!inTablet)
            {
                HideOrHeartbeatOutside(target, nowSw);
                Volatile.Write(ref _timerInBurstMode, 0);
                return IdlePollMs * 1000;
            }
        }

        var enteredTablet = !_wasInTablet;
        if (enteredTablet) _wasInTablet = true;
        var shape = GetCachedOrDetectShape(nowSw, forceRefresh: doHousekeeping || enteredTablet, tryLockOnly: false, out _);

        // 优先使用 Sunshine 原生 GPU 隐藏（零 SetSystemCursor 副作用）；仅旧版 Sunshine 明确不支持 /api/cursor 时回退 SetSystemCursor。
        if (confirmed && _sunshineApiSupported == false) HideHostCursorIfVisible();
        else if (_hostCursorHidden) RestoreHostCursorIfHidden();

        SendScheduleDecision decision;
        lock (_sendGate)
        {
            if (hookFresh)
            {
                if (_tabletCursorVisible && shape != _lastShape)
                {
                    _lastShape = shape;
                    SendRawLocked(target, _lastU, _lastV, true, shape, nowSw);
                    Volatile.Write(ref _timerInBurstMode, 1);
                    return ActiveResendIntervalMs * 1000;
                }
            }
            else
            {
                var becameVisible = !_tabletCursorVisible;
                var changed = curX != _lastX || curY != _lastY || shape != _lastShape || becameVisible;
                if (changed)
                {
                    var u = NormalizeCoordinate(curX, target.Left, target.Width);
                    var v = NormalizeCoordinate(curY, target.Top, target.Height);
                    _lastX = curX;
                    _lastY = curY;
                    _lastShape = shape;
                    _lastU = u;
                    _lastV = v;
                    _tabletCursorVisible = true;
                    Volatile.Write(ref _lastMoveSw, nowSw);
                    SendRawLocked(target, u, v, true, shape, nowSw);
                    if (becameVisible) SendRawLocked(target, u, v, true, shape, nowSw);
                    Volatile.Write(ref _timerInBurstMode, 1);
                    return ActiveResendIntervalMs * 1000;
                }
            }

            var lastMoveSw = Volatile.Read(ref _lastMoveSw);
            var lastSentSw = Volatile.Read(ref _lastSentSw);
            var sinceMoveUs = lastMoveSw > 0 ? DeltaTicksToMicros(nowSw - lastMoveSw, Stopwatch.Frequency) : long.MaxValue;
            var sinceSentUs = lastSentSw > 0 ? DeltaTicksToMicros(nowSw - lastSentSw, Stopwatch.Frequency) : long.MaxValue;
            decision = EvaluateSendSchedule(
                inTabletVisible: _tabletCursorVisible,
                hasLastMove: lastMoveSw > 0,
                sinceMoveUs: sinceMoveUs,
                sinceSentUs: sinceSentUs);

            if (decision.ShouldSend && _tabletCursorVisible)
            {
                // 稳态重发/心跳只刷新序号与微秒时间戳，不刷新 _lastMoveSw，确保 50ms 窗口到期后自动回退心跳
                SendRawLocked(target, _lastU, _lastV, true, _lastShape, nowSw);
            }
        }

        if (decision.InBurstWindow)
        {
            Volatile.Write(ref _timerInBurstMode, 1);
            return decision.NextWaitUs;
        }

        // 先清标记再通过全内存屏障复核 _lastMoveSw，杜绝与 Raw Input 线程之间的唤醒丢失竞态
        Volatile.Write(ref _timerInBurstMode, 0);
        Thread.MemoryBarrier();
        var recheckMoveSw = Volatile.Read(ref _lastMoveSw);
        if (recheckMoveSw > 0 && DeltaTicksToMicros(Stopwatch.GetTimestamp() - recheckMoveSw, Stopwatch.Frequency) < ActiveResendWindowMs * 1000L)
        {
            Volatile.Write(ref _timerInBurstMode, 1);
            return ActiveResendIntervalMs * 1000;
        }
        return decision.NextWaitUs;
    }

    private void ResetTabletStateAndHide(TargetInfo? target, long nowSw)
    {
        _wasInTablet = false;
        Interlocked.Exchange(ref _lastShapeQueryTimestamp, 0);
        if (_hostCursorHidden) RestoreHostCursorIfHidden();
        if (!_tabletCursorVisible) return;
        lock (_sendGate)
        {
            if (!_tabletCursorVisible) return;
            if (target != null)
            {
                for (var i = 0; i < 3; i++) SendRawLocked(target, 0, 0, false, ShapeArrow, nowSw);
            }
            _tabletCursorVisible = false;
            _lastX = int.MinValue;
            _lastY = int.MinValue;
            _lastShape = 255;
            Volatile.Write(ref _lastMoveSw, 0);
        }
    }

    private void HideOrHeartbeatOutside(TargetInfo target, long nowSw)
    {
        _wasInTablet = false;
        Interlocked.Exchange(ref _lastShapeQueryTimestamp, 0);
        if (_hostCursorHidden) RestoreHostCursorIfHidden();
        lock (_sendGate)
        {
            if (_tabletCursorVisible)
            {
                for (var i = 0; i < 3; i++) SendRawLocked(target, 0, 0, false, ShapeArrow, nowSw);
                _tabletCursorVisible = false;
                _lastX = int.MinValue;
                _lastY = int.MinValue;
                _lastShape = 255;
                Volatile.Write(ref _lastMoveSw, 0);
                return;
            }

            var lastSent = Volatile.Read(ref _lastSentSw);
            if (lastSent == 0 || (nowSw - lastSent) >= OutsideHeartbeatTicks)
                SendRawLocked(target, 0, 0, false, ShapeArrow, nowSw);
        }
    }

    private byte GetCachedOrDetectShape(long nowSw, bool forceRefresh, bool tryLockOnly, out bool sysVisible)
    {
        var lastTs = Interlocked.Read(ref _lastShapeQueryTimestamp);
        if (!forceRefresh && lastTs != 0 && (nowSw - lastTs) < CursorShapeCacheTicks)
        {
            sysVisible = _cachedSysVisible;
            return (byte)Volatile.Read(ref _cachedShape);
        }

        // 光标形态按 8ms 缓存，避免 1000Hz Raw Input 每次跨内核调用 GetCursorInfo
        var shape = DetectCurrentCursorShape(tryLockOnly, out sysVisible);
        Volatile.Write(ref _cachedShape, shape);
        _cachedSysVisible = sysVisible;
        Interlocked.Exchange(ref _lastShapeQueryTimestamp, nowSw);
        return shape;
    }

    private void SendRawLocked(TargetInfo target, ushort u, ushort v, bool visible, byte shape, long nowSw)
    {
        var sock = _udpSend;
        if (sock == null || _disposed) return;
        var seq = unchecked(++_seq);
        if (seq == 0) seq = ++_seq;
        Span<byte> buf = stackalloc byte[PacketSize];
        var timestampUs = StopwatchTicksToMicros(nowSw, Stopwatch.Frequency);
        EncodePacket(buf, seq, u, v, visible, shape, target.DpiPercent, target.PreRotationFlag, timestampUs);
        Volatile.Write(ref _lastSentSw, nowSw);
        try { sock.SendTo(buf, SocketFlags.None, target.EndPoint); }
        catch { }
    }

    // ------------------------------------------------------------------ 目标自动探测与回执接收

    private void RefreshTargetIfDue()
    {
        var now = DateTime.UtcNow.Ticks;
        var interval = (TabletOverlayConfirmed && _target == null)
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
        if (_isOnRemotePeer() && (_target != null || !confirmedNow)) return;
        // 若本机既无任何正在串流的实例也未收到平板回执，直接跳过枚举并撤销 Raw Input 监听（零内核开销）
        if (!TabletOverlayConfirmed && !_instances.All.Any(rt => rt.State == InstanceState.Streaming))
        {
            _target = null;
            SetRawInputRegistration(enable: false);
            return;
        }

        try
        {
            var displays = DisplayManager.Enumerate();
            var virt = displays.FirstOrDefault(d => d.IsVirtual && d.IsReady);
            if (virt == null)
            {
                _target = null;
                SetRawInputRegistration(enable: false);
                return;
            }

            var ip = DiscoverStreamingPeerIp();
            if (ip == null)
            {
                if (!TabletOverlayConfirmed)
                {
                    _target = null;
                    SetRawInputRegistration(enable: false);
                }
                return;
            }

            var dpi = PointerSpeedManager.GetWindowsScalePercent(virt.GdiName);
            var dpiPercent = (byte)Math.Clamp(dpi > 0 ? dpi : 125, 75, 250);
            var preRotationFlag = DetectPreRotationFlag();
            var prev = _target;
            var next = new TargetInfo(
                virt.PositionX,
                virt.PositionY,
                virt.Width,
                virt.Height,
                dpiPercent,
                preRotationFlag,
                new IPEndPoint(ip, TabletCursorPort));
            _target = next;
            if (prev == null || !prev.EndPoint.Address.Equals(ip) || prev.DpiPercent != dpiPercent || prev.PreRotationFlag != preRotationFlag)
                Log.Info($"平板独立硬件光标目标已锁定: {ip}:{TabletCursorPort}（DPI={dpiPercent}%，预旋转={preRotationFlag}，{virt.Width}×{virt.Height}@{virt.PositionX},{virt.PositionY}）");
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

    private void OnExternalRawMouseTick() => TryFastSendOnRawTick();

    private void OnRawInputOwnerChanged(bool nativeOwnsRawInput)
    {
        if (nativeOwnsRawInput)
        {
            _rawRegistered = false;
        }
        else if (!_disposed)
        {
            InvalidateTarget();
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
        var confirmed = TabletOverlayConfirmed;
        var ackIp = _lastAckIp;
        var currentTargetIp = _target?.EndPoint.Address;
        if (confirmed && ackIp != null)
            return ResolvePeerIp(ackIp, ackConfirmed: true, currentTargetIp, tcpDiscoveredIp: null);

        IPAddress? tcpIp = null;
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
                {
                    tcpIp = addr;
                    break;
                }
            }
        }
        catch { }

        return ResolvePeerIp(ackIp, confirmed, currentTargetIp, tcpIp);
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
                if (!TryParseControlPacket(buf.AsSpan(0, n), out var magic, out var screenOff)) continue;
                var ip = ((IPEndPoint)from).Address;
                if (magic == MagicAck)
                {
                    var wasConfirmed = TabletOverlayConfirmed;
                    var prevAckIp = _lastAckIp;
                    _lastAckIp = ip;
                    Volatile.Write(ref _lastAckTicks, DateTime.UtcNow.Ticks);
                    var cur = _target;
                    if (cur != null && !cur.EndPoint.Address.Equals(ip))
                    {
                        cur = cur with { EndPoint = new IPEndPoint(ip, TabletCursorPort) };
                        _target = cur;
                    }
                    if (prevAckIp != null && !prevAckIp.Equals(ip))
                        Log.Info($"平板独立硬件光标通道无感切换对端 IP: {prevAckIp} → {ip}:{TabletCursorPort}");
                    if (!wasConfirmed || cur == null)
                    {
                        InvalidateTarget();
                        if (cur != null)
                        {
                            SyncSunshineStreamCursor(hideInStream: true);
                            if (!wasConfirmed)
                                Log.Info($"平板独立硬件光标已握手激活: {ip}:{TabletCursorPort}（DPI={cur.DpiPercent}%，已通知 Sunshine 关闭视频流光标叠加）");
                        }
                        else if (!wasConfirmed)
                        {
                            Log.Info($"平板独立硬件光标已收到握手回执: {ip}:{TabletCursorPort}（目标待锁定，锁定后再隐藏视频流光标）");
                        }
                    }
                    if (!wasConfirmed)
                    {
                        try { TabletConnected?.Invoke(ip); }
                        catch (Exception ex) { Log.Warn("处理平板光标连接回调失败: " + ex.Message); }
                    }
                }
                else if (magic == MagicDetach)
                {
                    _lastAckIp = null;
                    Volatile.Write(ref _lastAckTicks, 0);
                    SyncSunshineStreamCursor(hideInStream: false);
                    RestoreHostCursorIfHidden();
                    Log.Info($"平板独立硬件光标已断开 ({ip}，{(screenOff ? "平板息屏" : "退出串流")})，已立即恢复 Sunshine 视频流光标");
                    try { TabletDetached?.Invoke(ip, screenOff); }
                    catch (Exception ex) { Log.Warn("处理平板光标断开回调失败: " + ex.Message); }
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

    private byte DetectCurrentCursorShape(bool tryLockOnly, out bool visible)
    {
        var ci = new CURSORINFO { cbSize = (uint)Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci)) { visible = true; return (byte)Volatile.Read(ref _cachedShape); }
        visible = (ci.flags & CURSOR_SHOWING) != 0;
        if (tryLockOnly)
        {
            if (!Monitor.TryEnter(_gate)) return (byte)Volatile.Read(ref _cachedShape);
            try { return _cursorHandleToShape.TryGetValue(ci.hCursor, out var shape) ? shape : ShapeArrow; }
            finally { Monitor.Exit(_gate); }
        }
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
                var (ok, supported, _) = await api.SetStreamCursorVisibleAsync(!targetHidden).ConfigureAwait(false);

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
        WindowsInputHook.LocalMouseMoved -= TryFastSendOnLocalPosition;
        try
        {
            var rt = _instances.All.FirstOrDefault(r => r.State == InstanceState.Streaming)
                  ?? _instances.All.FirstOrDefault(r => r.Pid > 0)
                  ?? _instances.All.FirstOrDefault();
            if (rt != null)
            {
                var api = new SunshineApi(rt.Spec.Port, _settings.GetUser(rt.Spec.Id), _settings.GetPassword(rt.Spec.Id));
                api.SetStreamCursorVisibleAsync(true).Wait(800);
            }
        }
        catch { }
        RestoreHostCursorIfHidden();
        if (_target is { } target && _udpSend != null)
        {
            var nowSw = Stopwatch.GetTimestamp();
            lock (_sendGate)
            {
                for (var i = 0; i < 3; i++) SendRawLocked(target, 0, 0, false, ShapeArrow, nowSw);
            }
        }
        try { _wakeEvent.Set(); } catch { }
        if (_rawThreadId != 0) PostThreadMessage(_rawThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try { _udpAck?.Close(); _udpAck?.Dispose(); } catch { }
        try { _udpSend?.Close(); _udpSend?.Dispose(); } catch { }
        try { _rawThread?.Join(1000); } catch { }
        try { _ackThread?.Join(500); } catch { }
        if (_rawThread?.IsAlive != true)
        {
            try { _wakeEvent.Dispose(); } catch { }
        }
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
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjects(uint nCount, IntPtr[] pHandles, bool fWaitAll, uint dwMilliseconds, uint dwWakeMask);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);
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
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetWaitableTimer(IntPtr hTimer, ref long pDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr hObject);
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint uPeriod);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, out uint taskIndex);
    [DllImport("avrt.dll", SetLastError = true)] private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);
}
