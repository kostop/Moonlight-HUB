using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MoonlightHub.Core;

/// <summary>原生 KVM 受控端输入注入抽象（同进程直注或 SYSTEM 安全桌面助手管道注入）。</summary>
internal interface IWindowsInputSink : IDisposable
{
    bool SupportsSecureDesktop { get; }
    void OnScreenEnter(int x, int y);
    void MoveMouseAbsolute(int x, int y);
    void SendMouseButton(KvmMouseButtonPacket packet);
    void MoveAndMouseButton(int x, int y, KvmMouseButtonPacket packet);
    void SendMouseWheel(short dx, short dy);
    void SendKey(KvmKeyPacket key);
    void ReleaseAll();
}

/// <summary>
/// SYSTEM 安全桌面输入注入桥接器（用于原生 KVM 受控端）：
/// - 主进程（提升权限的用户会话 Hub）创建仅允许 LocalSystem / Administrators 访问的命名管道，
///   并通过 <see cref="ProcessUtil.StartAsSessionSystemPid"/> 在同一会话中启动无窗口隐藏助手
///   `MoonlightHub.exe --kvm-injector <pipeName> <parentPid>`；
/// - 助手以 NT AUTHORITY\SYSTEM 身份运行在独立 MTA 线程，按需通过 OpenInputDesktop + SetThreadDesktop
///   自动切入 Winsta0\Winlogon（锁屏 / 密码界面 / UAC）或 Winsta0\Default，实现毫秒级零卡顿全桌面注入；
/// - 主进程退出或管道断开时助手自动释放所有按下的键并立即退出，绝不遗留孤儿进程。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSystemInputBridge : IWindowsInputSink
{
    internal const int CommandSize = 12;
    private const byte OpMoveAbsolute = 1;
    private const byte OpMouseButton = 2;
    private const byte OpMouseWheel = 3;
    private const byte OpKey = 4;
    private const byte OpReleaseAll = 5;
    private const byte OpShutdown = 6;
    private const byte OpMoveAndButton = 7;
    private const byte OpScreenEnter = 8;
    private const byte AckReady = 0xA5;

    private readonly NamedPipeServerStream _pipe;
    private readonly int _helperPid;
    private readonly WindowsInputInjector _fallback = new(switchInputDesktop: false);
    private readonly object _writeGate = new();
    private readonly byte[] _txBuf = new byte[CommandSize];
    private volatile bool _pipeBroken;
    private volatile bool _disposed;

    public int HelperPid => _helperPid;
    public bool SupportsSecureDesktop => !_pipeBroken && !_disposed;

    private WindowsSystemInputBridge(NamedPipeServerStream pipe, int helperPid)
    {
        _pipe = pipe;
        _helperPid = helperPid;
    }

    /// <summary>尝试启动 SYSTEM 安全桌面注入助手；失败或未提权时返回 null，调用方回退进程内注入。</summary>
    public static WindowsSystemInputBridge? TryStart()
    {
        if (!OperatingSystem.IsWindows() || !ProcessUtil.IsElevated()) return null;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return null;

        var pipeName = "MoonlightHubKvmInj_" + Guid.NewGuid().ToString("N");
        NamedPipeServerStream? server = null;
        var helperPid = 0;
        try
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            server = NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                1024,
                65536,
                security);

            var connectTask = server.WaitForConnectionAsync();
            var logDirArg = Paths.LogDir.Replace("\"", string.Empty);
            helperPid = ProcessUtil.StartAsSessionSystemPid(exe, $"--kvm-injector {pipeName} {Environment.ProcessId} \"{logDirArg}\"", hidden: true);
            if (helperPid <= 0)
            {
                server.Dispose();
                return null;
            }

            if (!connectTask.Wait(TimeSpan.FromSeconds(5)))
            {
                Log.Warn($"原生键鼠引擎: SYSTEM 注入助手 (pid {helperPid}) 5 秒内未连入管道，回退进程内注入");
                TryKillHelper(helperPid);
                server.Dispose();
                return null;
            }

            var ackBuf = new byte[1];
            var ackTask = server.ReadAsync(ackBuf, 0, 1);
            if (!ackTask.Wait(TimeSpan.FromSeconds(3)) || ackTask.Result != 1 || ackBuf[0] != AckReady)
            {
                Log.Warn($"原生键鼠引擎: SYSTEM 注入助手 (pid {helperPid}) 未返回就绪确认，回退进程内注入");
                TryKillHelper(helperPid);
                server.Dispose();
                return null;
            }

            var asSystem = ProcessUtil.RunsAsSystem(helperPid) == true;
            Log.Info($"原生键鼠引擎(客户端): 已启动 {(asSystem ? "SYSTEM " : string.Empty)}安全桌面注入助手 (pid {helperPid}，锁屏与密码界面可用)");
            return new WindowsSystemInputBridge(server, helperPid);
        }
        catch (Exception ex)
        {
            Log.Warn("原生键鼠引擎: 启动 SYSTEM 注入助手异常，回退进程内注入: " + ex.Message);
            TryKillHelper(helperPid);
            try { server?.Dispose(); } catch { }
            return null;
        }
    }

    public void OnScreenEnter(int x, int y)
    {
        if (!TrySendScreenEnter(x, y)) _fallback.OnScreenEnter(x, y);
    }

    public void MoveMouseAbsolute(int x, int y)
    {
        if (!TrySendMove(x, y)) _fallback.MoveMouseAbsolute(x, y);
    }

    public void SendMouseButton(KvmMouseButtonPacket packet)
    {
        if (!TrySendButton(packet)) _fallback.SendMouseButton(packet);
    }

    public void MoveAndMouseButton(int x, int y, KvmMouseButtonPacket packet)
    {
        if (!TrySendMoveAndButton(x, y, packet)) _fallback.MoveAndMouseButton(x, y, packet);
    }

    public void SendMouseWheel(short dx, short dy)
    {
        if (!TrySendWheel(dx, dy)) _fallback.SendMouseWheel(dx, dy);
    }

    public void SendKey(KvmKeyPacket key)
    {
        if (!TrySendKey(key)) _fallback.SendKey(key);
    }

    public void ReleaseAll()
    {
        if (!TrySendSimple(OpReleaseAll)) _fallback.ReleaseAll();
    }

    private bool TrySendScreenEnter(int x, int y)
    {
        if (_pipeBroken || _disposed) return false;
        lock (_writeGate)
        {
            if (_pipeBroken || _disposed) return false;
            EncodeScreenEnter(_txBuf, x, y);
            return WriteLocked();
        }
    }

    private bool TrySendMove(int x, int y)
    {
        if (_pipeBroken || _disposed) return false;
        lock (_writeGate)
        {
            if (_pipeBroken || _disposed) return false;
            EncodeMove(_txBuf, x, y);
            return WriteLocked();
        }
    }

    private bool TrySendButton(KvmMouseButtonPacket packet)
    {
        if (_pipeBroken || _disposed) return false;
        lock (_writeGate)
        {
            if (_pipeBroken || _disposed) return false;
            EncodeButton(_txBuf, packet);
            return WriteLocked();
        }
    }

    private bool TrySendMoveAndButton(int x, int y, KvmMouseButtonPacket packet)
    {
        if (_pipeBroken || _disposed) return false;
        lock (_writeGate)
        {
            if (_pipeBroken || _disposed) return false;
            EncodeMoveAndButton(_txBuf, x, y, packet);
            return WriteLocked();
        }
    }

    private bool TrySendWheel(short dx, short dy)
    {
        if (_pipeBroken || _disposed) return false;
        lock (_writeGate)
        {
            if (_pipeBroken || _disposed) return false;
            EncodeWheel(_txBuf, dx, dy);
            return WriteLocked();
        }
    }

    private bool TrySendKey(KvmKeyPacket key)
    {
        if (_pipeBroken || _disposed) return false;
        lock (_writeGate)
        {
            if (_pipeBroken || _disposed) return false;
            EncodeKey(_txBuf, key);
            return WriteLocked();
        }
    }

    private bool TrySendSimple(byte op)
    {
        if (_pipeBroken || _disposed) return false;
        lock (_writeGate)
        {
            if (_pipeBroken || _disposed) return false;
            _txBuf.AsSpan().Clear();
            _txBuf[0] = op;
            return WriteLocked();
        }
    }

    private bool WriteLocked()
    {
        try
        {
            _pipe.Write(_txBuf, 0, CommandSize);
            return true;
        }
        catch (Exception ex)
        {
            _pipeBroken = true;
            Log.Warn($"原生键鼠引擎: SYSTEM 注入助手管道断开 ({ex.Message})，自动回退进程内注入");
            return false;
        }
    }

    // ------------------------------------------------------------------ 12 字节定长编码/解码（供测试复用）

    internal static void EncodeScreenEnter(Span<byte> buf, int x, int y)
    {
        buf.Clear();
        buf[0] = OpScreenEnter;
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4), x);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(8, 4), y);
    }

    internal static void EncodeMove(Span<byte> buf, int x, int y)
    {
        buf.Clear();
        buf[0] = OpMoveAbsolute;
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4), x);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(8, 4), y);
    }

    internal static void EncodeButton(Span<byte> buf, KvmMouseButtonPacket packet)
    {
        buf.Clear();
        buf[0] = OpMouseButton;
        buf[1] = (byte)(((byte)packet.Button & 0x7F) | (packet.Down ? 0x80 : 0));
    }

    /// <summary>单条 12 字节原子定位+按键指令：[op=7][btn|down][0][0][x:int32 LE][y:int32 LE]。</summary>
    internal static void EncodeMoveAndButton(Span<byte> buf, int x, int y, KvmMouseButtonPacket packet)
    {
        buf.Clear();
        buf[0] = OpMoveAndButton;
        buf[1] = (byte)(((byte)packet.Button & 0x7F) | (packet.Down ? 0x80 : 0));
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4), x);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(8, 4), y);
    }

    internal static void EncodeWheel(Span<byte> buf, short dx, short dy)
    {
        buf.Clear();
        buf[0] = OpMouseWheel;
        BinaryPrimitives.WriteInt16LittleEndian(buf.Slice(2, 2), dx);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4), dy);
    }

    internal static void EncodeKey(Span<byte> buf, KvmKeyPacket key)
    {
        buf.Clear();
        buf[0] = OpKey;
        buf[1] = (byte)((key.Extended ? 1 : 0) | (key.Down ? 2 : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(2, 2), key.VirtualKey);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4), key.ScanCode);
    }

    internal static void DispatchDecoded(ReadOnlySpan<byte> buf, IWindowsInputSink sink, out bool shutdown)
    {
        shutdown = false;
        switch (buf[0])
        {
            case OpScreenEnter:
                sink.OnScreenEnter(
                    BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(4, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(8, 4)));
                break;
            case OpMoveAbsolute:
                sink.MoveMouseAbsolute(
                    BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(4, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(8, 4)));
                break;
            case OpMouseButton:
                sink.SendMouseButton(new KvmMouseButtonPacket((KvmMouseButtons)(buf[1] & 0x7F), (buf[1] & 0x80) != 0));
                break;
            case OpMoveAndButton:
                sink.MoveAndMouseButton(
                    BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(4, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(8, 4)),
                    new KvmMouseButtonPacket((KvmMouseButtons)(buf[1] & 0x7F), (buf[1] & 0x80) != 0));
                break;
            case OpMouseWheel:
                sink.SendMouseWheel(
                    BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(2, 2)),
                    (short)BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(4, 4)));
                break;
            case OpKey:
                sink.SendKey(new KvmKeyPacket(
                    BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(2, 2)),
                    (ushort)BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(4, 4)),
                    (buf[1] & 1) != 0,
                    (buf[1] & 2) != 0));
                break;
            case OpReleaseAll:
                sink.ReleaseAll();
                break;
            case OpShutdown:
                sink.ReleaseAll();
                shutdown = true;
                break;
        }
    }

    /// <summary>
    /// 批量分发管道中一次读出的多条 12 字节指令：连续的绝对鼠标移动合并为最新终点坐标再注入，
    /// 遇到按键/滚轮/键盘/释放前立即先冲刷最新坐标，严格保序且零积压滞后。
    /// </summary>
    internal static void DispatchBatch(ReadOnlySpan<byte> batch, IWindowsInputSink sink, out bool shutdown)
    {
        shutdown = false;
        var hasPendingMove = false;
        var pendingX = 0;
        var pendingY = 0;
        for (var offset = 0; offset + CommandSize <= batch.Length; offset += CommandSize)
        {
            var cmd = batch.Slice(offset, CommandSize);
            if (cmd[0] == OpMoveAbsolute)
            {
                pendingX = BinaryPrimitives.ReadInt32LittleEndian(cmd.Slice(4, 4));
                pendingY = BinaryPrimitives.ReadInt32LittleEndian(cmd.Slice(8, 4));
                hasPendingMove = true;
                continue;
            }
            // OpMoveAndButton / OpScreenEnter 自带权威终点坐标，直接覆盖之前合并的普通 Move，避免多注入一次多余移动
            if (cmd[0] is OpMoveAndButton or OpScreenEnter)
                hasPendingMove = false;
            if (hasPendingMove)
            {
                sink.MoveMouseAbsolute(pendingX, pendingY);
                hasPendingMove = false;
            }
            DispatchDecoded(cmd, sink, out shutdown);
            if (shutdown) return;
        }
        if (hasPendingMove)
            sink.MoveMouseAbsolute(pendingX, pendingY);
    }

    // ------------------------------------------------------------------ SYSTEM 助手进程入口

    /// <summary>无界面 SYSTEM 注入助手入口：`--kvm-injector <pipeName> <parentPid>`。</summary>
    public static int RunHelper(string[] args)
    {
        if (args.Length < 2) return 2;
        var pipeName = args[0];
        if (!int.TryParse(args[1], out var parentPid) || parentPid <= 0) return 2;
        var helperLogDir = args.Length >= 3 ? args[2] : null;

        try
        {
            using var cur = Process.GetCurrentProcess();
            if (cur.PriorityClass is ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Normal)
                cur.PriorityClass = ProcessPriorityClass.AboveNormal;
        }
        catch { }

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
        try
        {
            pipe.Connect(5000);
        }
        catch
        {
            return 1;
        }

        // 监护父进程退出：主进程一旦崩溃或被终止，立即关闭管道唤醒工作线程释放按键并退出
        using var stopCts = new CancellationTokenSource();
        var watchdog = new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit();
            }
            catch { }
            finally
            {
                stopCts.Cancel();
                try { pipe.Dispose(); } catch { }
            }
        }) { IsBackground = true, Name = "KvmInjectorParentWatch" };
        watchdog.Start();

        // 必须在纯净 MTA 线程（未创建任何窗口或钩子）上调用 SetThreadDesktop，确保总能切入 Winlogon 安全桌面
        var exitCode = 0;
        var worker = new Thread(() =>
        {
            using var injector = new WindowsInputInjector(switchInputDesktop: true);
            injector.SetHelperLogDir(helperLogDir);
            try
            {
                injector.EnsureActiveInputDesktop(force: true);
                pipe.WriteByte(AckReady);
                pipe.Flush();

                var readBuf = new byte[CommandSize * 340];
                var buffered = 0;
                var lastStatsLogTick = Environment.TickCount64;
                while (!stopCts.IsCancellationRequested && pipe.IsConnected)
                {
                    var n = pipe.Read(readBuf, buffered, readBuf.Length - buffered);
                    if (n <= 0) break;
                    buffered += n;
                    var completeBytes = (buffered / CommandSize) * CommandSize;
                    if (completeBytes == 0) continue;

                    DispatchBatch(readBuf.AsSpan(0, completeBytes), injector, out var shutdown);
                    if (shutdown) break;

                    var rem = buffered - completeBytes;
                    if (rem > 0) Buffer.BlockCopy(readBuf, completeBytes, readBuf, 0, rem);
                    buffered = rem;

                    var nowTick = Environment.TickCount64;
                    if (nowTick - lastStatsLogTick >= 30_000)
                    {
                        lastStatsLogTick = nowTick;
                        var ds = injector.ConsumeDesktopCheckStats();
                        if (ds.Count > 0)
                            injector.AppendHelperOrHubLog($"桌面检查30s统计: 调用={ds.Count}, 空闲恢复(>500ms)={ds.IdleCount}, 平均={ds.AvgMs:0.00}ms, 最大={ds.MaxMs:0.00}ms, >=1ms={ds.Over1Ms}");
                    }
                }
            }
            catch
            {
                exitCode = 1;
            }
            finally
            {
                try { injector.ReleaseAll(); } catch { }
            }
        }) { IsBackground = false, Name = "KvmSystemInjector", Priority = ThreadPriority.Highest };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        worker.Join();
        return exitCode;
    }


    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { TrySendSimple(OpShutdown); } catch { }
        try { _pipe.Dispose(); } catch { }
        try
        {
            using var proc = Process.GetProcessById(_helperPid);
            if (!proc.WaitForExit(500)) proc.Kill(entireProcessTree: true);
        }
        catch { }
        _fallback.Dispose();
    }

    private static void TryKillHelper(int pid)
    {
        if (pid <= 0) return;
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: true);
        }
        catch { }
    }
}
