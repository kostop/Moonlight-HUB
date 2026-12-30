namespace MoonlightHub.Core;

/// <summary>单次跨屏路由计算结果。</summary>
public enum KvmRouteActionKind
{
    StayLocal,
    EnterPeer,
    MovePeer,
    ReturnLocal
}

public readonly record struct KvmRouteDecision(
    KvmRouteActionKind Kind,
    string TargetOwner,
    int TargetX,
    int TargetY,
    int ParkLocalX,
    int ParkLocalY);

/// <summary>
/// 原生 KVM 屏幕路由与按键交接状态机（纯内存无 P/Invoke，直接消费 <see cref="SharedDisplayDocument"/>）：
/// 1. 按住任意鼠标按键时锁定当前电脑，松开后须产生新移动才允许穿屏；
/// 2. 第一级完整对齐原 Deskflow MonitorTopologyRouter：按真实移动射线求最先越过边与过边交点，
///    支持直向跨越任意逻辑间隙并保留混合 DPI 比例映射与快速划边过冲；
/// 3. 第二级按单屏主分离方向跨间隙桥接（对齐 Deskflow SideOf 语义）：无论其它屏是否在线，
///    只要当前屏出边方向没有同机屏挡路且该方向是对端屏的主分离方向（例如平板在左下、对端在右上时的向右跨间隙），
///    即可直接跨越空隙进入对端，同时绝不在任务栏/顶栏等非主分离边误触发；
/// 4. 断连或返回时归位到安全有效显示器坐标；
/// 5. 离屏释放修饰键前自动插入 0xE8 菜单掩码，防止 Alt/Win 误触发窗口菜单或卡键。
/// </summary>
public sealed class KvmRouter
{
    public const ushort MenuMaskVirtualKey = 0xE8;
    private const double SeamTolerance = 1.5;
    private const int SinglePointEdgeEpsilon = 2;
    private const int EntryInset = 4;

    private enum CrossEdge { Left, Right, Top, Bottom }

    private readonly object _gate = new();
    private string _localOwner;
    private List<SharedMonitor> _localMonitors = [];
    private List<SharedMonitor> _peerMonitors = [];
    private bool _onRemote;
    private string _activePeerOwner = string.Empty;
    private int _remoteX;
    private int _remoteY;
    private int _leaveLocalX;
    private int _leaveLocalY;
    private bool _hasLeavePoint;
    private KvmMouseButtons _heldButtons;
    private bool _blockedCrossingWhileDragging;
    private readonly HashSet<(ushort Vk, ushort Scan, bool Extended)> _remotePressedKeys = [];

    /// <param name="localOwner">本机屏幕所属电脑名。</param>
    public KvmRouter(string localOwner) => _localOwner = localOwner;

    public bool IsControllingRemote { get { lock (_gate) return _onRemote; } }
    public string ActivePeerOwner { get { lock (_gate) return _activePeerOwner; } }
    public (int X, int Y) RemoteCursor { get { lock (_gate) return (_remoteX, _remoteY); } }

    /// <summary>应用最新共享桌面拓扑（画布拖拽或插拔显示器后立即生效，无需重启）。</summary>
    /// <param name="localOwner">本机电脑名。</param>
    /// <param name="document">共享多屏布局文档。</param>
    public void UpdateTopology(string localOwner, SharedDisplayDocument? document)
    {
        lock (_gate)
        {
            _localOwner = localOwner;
            if (document == null)
            {
                _localMonitors = [];
                _peerMonitors = [];
                return;
            }
            _localMonitors = document.Monitors
                .Where(m => m.Active && string.Equals(m.Owner, localOwner, StringComparison.OrdinalIgnoreCase))
                .ToList();
            _peerMonitors = document.Monitors
                .Where(m => m.Active && !string.Equals(m.Owner, localOwner, StringComparison.OrdinalIgnoreCase))
                .ToList();
            // 对端处于锁屏/息屏状态时可能上报 0 块活跃屏：回退使用 RememberedMonitors 中的物理主屏记忆，
            // 确保鼠标依然能跨过去唤醒并解锁对端电脑，不会撞在本机边缘过不去。
            if (_peerMonitors.Count == 0 && document.RememberedMonitors is { Count: > 0 })
            {
                var rememberedPeers = document.RememberedMonitors
                    .Where(m => !string.Equals(m.Owner, localOwner, StringComparison.OrdinalIgnoreCase) && m.Width > 0 && m.Height > 0)
                    .ToList();
                var preferred = rememberedPeers.Where(m => !m.Virtual && m.Active).ToList();
                if (preferred.Count == 0) preferred = rememberedPeers.Where(m => !m.Virtual).ToList();
                if (preferred.Count == 0) preferred = rememberedPeers.Where(m => m.Active).ToList();
                _peerMonitors = preferred;
            }
        }
    }

    /// <summary>同步当前鼠标按键状态（拖动锁守卫）。</summary>
    /// <param name="button">发生变化的按键。</param>
    /// <param name="down">按下为 true，松开为 false。</param>
    public void UpdateButton(KvmMouseButtons button, bool down)
    {
        lock (_gate)
        {
            if (down) _heldButtons |= button;
            else _heldButtons &= ~button;
            if (_heldButtons == KvmMouseButtons.None) _blockedCrossingWhileDragging = false;
        }
    }

    /// <summary>评估本机鼠标单点位置（兼容旧调用与单元测试）：决定留在本地或穿越到对端屏幕。</summary>
    /// <param name="physX">本机物理光标 X（可为 WH_MOUSE_LL 未裁剪过冲坐标）。</param>
    /// <param name="physY">本机物理光标 Y（可为 WH_MOUSE_LL 未裁剪过冲坐标）。</param>
    public KvmRouteDecision EvaluateLocalMotion(int physX, int physY) =>
        EvaluateLocalMotionInternal(physX, physY, physX, physY, hasPriorPoint: false);

    /// <summary>评估本机鼠标从 (oldX, oldY) 到 (nextX, nextY) 的移动：完整执行射线过边、直向跨间隙与主方向跨间隙路由。</summary>
    /// <param name="oldX">移动前的本机光标 X。</param>
    /// <param name="oldY">移动前的本机光标 Y。</param>
    /// <param name="nextX">WH_MOUSE_LL 捕获的新光标 X（快速划边时可能越过显示器边界）。</param>
    /// <param name="nextY">WH_MOUSE_LL 捕获的新光标 Y（快速划边时可能越过显示器边界）。</param>
    public KvmRouteDecision EvaluateLocalMotion(int oldX, int oldY, int nextX, int nextY) =>
        EvaluateLocalMotionInternal(oldX, oldY, nextX, nextY, hasPriorPoint: true);

    private KvmRouteDecision EvaluateLocalMotionInternal(int oldX, int oldY, int nextX, int nextY, bool hasPriorPoint)
    {
        lock (_gate)
        {
            if (_onRemote || _localMonitors.Count == 0 || _peerMonitors.Count == 0)
                return new(KvmRouteActionKind.StayLocal, _localOwner, nextX, nextY, nextX, nextY);

            // 优先按起点（含 1.5px 边界容差）定位当前屏，避免快速划边送出未裁剪越界坐标时找不到屏而卡边
            var current = (hasPriorPoint ? FindCurrent(_localMonitors, oldX, oldY) : null)
                          ?? FindCurrent(_localMonitors, nextX, nextY)
                          ?? NearestMonitor(_localMonitors, hasPriorPoint ? oldX : nextX, hasPriorPoint ? oldY : nextY);
            if (current == null)
                return new(KvmRouteActionKind.StayLocal, _localOwner, nextX, nextY, nextX, nextY);

            // 若目标点已自然落入另一块本机屏幕内，交给 Windows 原生多屏处理
            if (FindMonitorAt(_localMonitors, nextX, nextY) is { } nextLocal && !ReferenceEquals(nextLocal, current))
                return new(KvmRouteActionKind.StayLocal, _localOwner, nextX, nextY, nextX, nextY);

            // 按住任意鼠标键时禁止跨电脑切换（同机多屏拖动不受影响）
            if (_heldButtons != KvmMouseButtons.None)
            {
                _blockedCrossingWhileDragging = true;
                return new(KvmRouteActionKind.StayLocal, _localOwner, nextX, nextY, nextX, nextY);
            }
            if (_blockedCrossingWhileDragging)
                return new(KvmRouteActionKind.StayLocal, _localOwner, nextX, nextY, nextX, nextY);

            var maxX = current.NativeX + current.Width - 1;
            var maxY = current.NativeY + current.Height - 1;
            var clampedX = Clamp(nextX, current.NativeX, maxX);
            var clampedY = Clamp(nextY, current.NativeY, maxY);

            var effNextX = nextX;
            var effNextY = nextY;
            if (hasPriorPoint)
            {
                // 对齐 Deskflow MonitorTopologyRouter：Windows 会把到达边界的移动裁到最后一个像素，继续向外时按越界处理
                if (effNextX == current.NativeX && effNextX < oldX) effNextX--;
                else if (effNextX == maxX && effNextX > oldX) effNextX++;
                if (effNextY == current.NativeY && effNextY < oldY) effNextY--;
                else if (effNextY == maxY && effNextY > oldY) effNextY++;
            }
            else
            {
                // 单点模式兼容原有单元测试：允许 2px 边界触发
                if (effNextX <= current.NativeX + SinglePointEdgeEpsilon) effNextX = current.NativeX - 1;
                else if (effNextX >= maxX - SinglePointEdgeEpsilon) effNextX = maxX + 1;
                if (effNextY <= current.NativeY + SinglePointEdgeEpsilon) effNextY = current.NativeY - 1;
                else if (effNextY >= maxY - SinglePointEdgeEpsilon) effNextY = maxY + 1;
            }

            var routed = TryRouteAcrossEdge(current, hasPriorPoint ? oldX : clampedX, hasPriorPoint ? oldY : clampedY, effNextX, effNextY, _localMonitors, _peerMonitors);
            if (routed is { IsTarget: true } hit)
                return EnterPeerLocked(hit.Monitor, hit.TargetX, hit.TargetY, clampedX, clampedY);

            return new(KvmRouteActionKind.StayLocal, _localOwner, nextX, nextY, nextX, nextY);
        }
    }

    /// <summary>在控制对端时累计相对位移，决定继续在对端移动、跨对端屏隙或穿回本机屏幕。</summary>
    /// <param name="dx">水平相对位移（像素）。</param>
    /// <param name="dy">垂直相对位移（像素）。</param>
    public KvmRouteDecision EvaluateRemoteDelta(int dx, int dy)
    {
        lock (_gate)
        {
            if (!_onRemote) return new(KvmRouteActionKind.StayLocal, _localOwner, _leaveLocalX, _leaveLocalY, _leaveLocalX, _leaveLocalY);
            var peers = _peerMonitors.Where(m => string.Equals(m.Owner, _activePeerOwner, StringComparison.OrdinalIgnoreCase)).ToList();
            if (peers.Count == 0) return ForceReturnLocalLocked();

            var oldX = _remoteX;
            var oldY = _remoteY;
            var nextX = oldX + dx;
            var nextY = oldY + dy;

            // 拖动中不允许离开当前对端桌面
            if (_heldButtons == KvmMouseButtons.None)
            {
                var currentPeer = FindCurrent(peers, oldX, oldY) ?? peers[0];
                if (!ContainsAny(peers, nextX, nextY))
                {
                    var routed = TryRouteAcrossEdge(currentPeer, oldX, oldY, nextX, nextY, peers, _localMonitors);
                    if (routed is { } hit)
                    {
                        if (hit.IsTarget)
                            return ReturnLocalLocked(hit.TargetX, hit.TargetY);

                        // 跨对端自身多屏间隙
                        _remoteX = hit.TargetX;
                        _remoteY = hit.TargetY;
                        return new(KvmRouteActionKind.MovePeer, _activePeerOwner, _remoteX, _remoteY, _leaveLocalX, _leaveLocalY);
                    }
                }
            }

            // 仍留在对端桌面：按最近对端显示器裁剪，避免落入空洞
            var target = FindMonitorAt(peers, nextX, nextY) ?? NearestMonitor(peers, nextX, nextY);
            _remoteX = Clamp(nextX, target.NativeX, target.NativeX + target.Width - 1);
            _remoteY = Clamp(nextY, target.NativeY, target.NativeY + target.Height - 1);
            return new(KvmRouteActionKind.MovePeer, _activePeerOwner, _remoteX, _remoteY, _leaveLocalX, _leaveLocalY);
        }
    }

    /// <summary>断连、F24 强制拉回或引擎停止时安全归位到本机有效显示器。</summary>
    public KvmRouteDecision ForceReturnLocal()
    {
        lock (_gate) return ForceReturnLocalLocked();
    }

    /// <summary>记录发送到对端的按键状态，离屏时用于精确释放所有未松开按键。</summary>
    /// <param name="key">按键事件。</param>
    public void TrackRemoteKey(KvmKeyPacket key)
    {
        lock (_gate)
        {
            var entry = (key.VirtualKey, key.ScanCode, key.Extended);
            if (key.Down) _remotePressedKeys.Add(entry);
            else _remotePressedKeys.Remove(entry);
        }
    }

    /// <summary>
    /// 取出所有尚未松开的远端按键并生成安全松开序列：若包含 Alt / Win 修饰键，
    /// 先插入无害的 0xE8 菜单掩码，防止系统把离屏松开误判为 Alt/Win 单击弹出菜单。
    /// </summary>
    public List<KvmKeyPacket> DrainRemoteKeyReleases()
    {
        lock (_gate)
        {
            if (_remotePressedKeys.Count == 0) return [];
            var result = new List<KvmKeyPacket>();
            var hasMenuModifier = _remotePressedKeys.Any(k => IsMenuTriggerModifier(k.Vk));
            if (hasMenuModifier)
            {
                result.Add(new(MenuMaskVirtualKey, 0, false, true));
                result.Add(new(MenuMaskVirtualKey, 0, false, false));
            }
            // 普通键先松开，修饰键最后松开
            foreach (var k in _remotePressedKeys.OrderBy(k => IsModifier(k.Vk) ? 1 : 0))
                result.Add(new(k.Vk, k.Scan, k.Extended, false));
            _remotePressedKeys.Clear();
            return result;
        }
    }

    // ------------------------------------------------------------------ 射线过边与跨间隙路由核心

    private readonly record struct RouteHit(SharedMonitor Monitor, bool IsTarget, int TargetX, int TargetY);

    private static RouteHit? TryRouteAcrossEdge(
        SharedMonitor from,
        int oldX,
        int oldY,
        int nextX,
        int nextY,
        List<SharedMonitor> sameOwnerPool,
        List<SharedMonitor> targetPool)
    {
        if (Contains(from, nextX, nextY)) return null;

        var scaleX = (double)from.CanvasWidth / Math.Max(1, from.Width);
        var scaleY = (double)from.CanvasHeight / Math.Max(1, from.Height);
        var gx = from.X + (oldX - from.NativeX) * scaleX;
        var gy = from.Y + (oldY - from.NativeY) * scaleY;
        var dx = (nextX - oldX) * scaleX;
        var dy = (nextY - oldY) * scaleY;

        var exitsX = (dx < 0 && nextX < from.NativeX) || (dx > 0 && nextX >= from.NativeX + from.Width);
        var exitsY = (dy < 0 && nextY < from.NativeY) || (dy > 0 && nextY >= from.NativeY + from.Height);
        if (!exitsX && !exitsY) return null;

        // 对齐 MonitorTopologyRouter.h：同时越出两条边时按最先经过的边切屏，不能固定优先左右边
        var timeX = exitsX ? ((dx > 0 ? from.X + from.CanvasWidth : from.X) - gx) / dx : double.MaxValue;
        var timeY = exitsY ? ((dy > 0 ? from.Y + from.CanvasHeight : from.Y) - gy) / dy : double.MaxValue;
        var horizontal = exitsX && (!exitsY || timeX <= timeY);
        var exitTime = Math.Clamp(horizontal ? timeX : timeY, 0.0, 1.0);

        RouteHit? ResolveForAxis(bool isHorizontal)
        {
            var positive = isHorizontal ? dx > 0 : dy > 0;
            var edge = isHorizontal
                ? (positive ? CrossEdge.Right : CrossEdge.Left)
                : (positive ? CrossEdge.Bottom : CrossEdge.Top);
            var crossing = isHorizontal ? gy + dy * exitTime : gx + dx * exitTime;

            // 第一级：MonitorTopologyRouter 精确射线过边交点（支持任意正间隙，且不跳过同方向更近的同机屏）
            var direct = FindDirectNearest(from, edge, crossing, sameOwnerPool, targetPool);
            if (direct is { } d)
            {
                var overshoot = ComputeLogicalOvershoot(from, edge, gx + dx, gy + dy);
                var (tx, ty) = MapDirectEntry(d.Monitor, edge, gx + dx, gy + dy, crossing, overshoot);
                return new RouteHit(d.Monitor, d.IsTarget, tx, ty);
            }

            // 第二级：单屏主分离方向跨间隙桥接（无同机屏挡路，且当前出边是当前屏到对端屏的主分离方向）
            var bridge = FindPrimaryAxisGapTarget(from, edge, crossing, sameOwnerPool, targetPool);
            if (bridge != null)
            {
                var overshoot = ComputeLogicalOvershoot(from, edge, gx + dx, gy + dy);
                var (tx, ty) = MapGapBridgeEntry(from, bridge, edge, crossing, overshoot);
                return new RouteHit(bridge, IsTarget: true, tx, ty);
            }

            return null;
        }

        var result = ResolveForAxis(horizontal);
        // 正好穿过角点（两条边同样早）且第一条边未命中时，检查另一条边
        if (result == null && exitsX && exitsY && Math.Abs(timeX - timeY) <= 1e-9)
            result = ResolveForAxis(!horizontal);

        return result;
    }

    /// <summary>第一级：沿真实过边交点寻找最近屏幕（半开区间与 Deskflow MonitorTopologyRouter 一致，避免接缝点重复命中）。</summary>
    private static (SharedMonitor Monitor, bool IsTarget)? FindDirectNearest(
        SharedMonitor from,
        CrossEdge edge,
        double crossing,
        List<SharedMonitor> sameOwnerPool,
        List<SharedMonitor> targetPool)
    {
        var fr = RectOf(from);
        SharedMonitor? bestMonitor = null;
        var bestIsTarget = false;
        var bestGap = double.MaxValue;

        void Consider(List<SharedMonitor> pool, bool isTarget)
        {
            foreach (var cand in pool)
            {
                if (ReferenceEquals(cand, from)) continue;
                var cr = RectOf(cand);
                var along = AlongGap(fr, cr, edge);
                if (along < -SeamTolerance) continue;

                var acrossStart = edge is CrossEdge.Left or CrossEdge.Right ? (double)cr.Y : cr.X;
                var acrossEnd = acrossStart + (edge is CrossEdge.Left or CrossEdge.Right ? cr.Height : cr.Width);
                if (crossing < acrossStart || crossing >= acrossEnd) continue;

                var gap = Math.Max(0.0, along);
                if (gap < bestGap || (Math.Abs(gap - bestGap) <= 1e-6 && !isTarget && bestIsTarget))
                {
                    bestGap = gap;
                    bestMonitor = cand;
                    bestIsTarget = isTarget;
                }
            }
        }

        Consider(sameOwnerPool, isTarget: false);
        Consider(targetPool, isTarget: true);
        return bestMonitor == null ? null : (bestMonitor, bestIsTarget);
    }

    /// <summary>
    /// 第二级：按单屏主分离方向跨间隙桥接（对齐 Deskflow SideOf）：
    /// 仅当该出边方向没有同机屏挡路，且该方向是当前屏到候选对端屏的主分离方向（along 为四个方向中最大正间隙）时命中；
    /// 既允许打开主屏后从平板右侧直接跨过空隙到对端，又确保在 V2719 底部任务栏或平板顶栏绝不误穿。
    /// </summary>
    private static SharedMonitor? FindPrimaryAxisGapTarget(
        SharedMonitor from,
        CrossEdge edge,
        double crossing,
        List<SharedMonitor> sameOwnerPool,
        List<SharedMonitor> targetPool)
    {
        var fr = RectOf(from);

        // 若该出边方向上有同机另一块屏处于主分离方向或存在垂直投影重叠，不越过同机屏
        foreach (var same in sameOwnerPool)
        {
            if (ReferenceEquals(same, from)) continue;
            var sr = RectOf(same);
            var sameAlong = AlongGap(fr, sr, edge);
            if (sameAlong < -SeamTolerance) continue;
            var sameOverlapsAcross = edge is CrossEdge.Left or CrossEdge.Right
                ? Math.Min(fr.Bottom, sr.Bottom) > Math.Max(fr.Y, sr.Y)
                : Math.Min(fr.Right, sr.Right) > Math.Max(fr.X, sr.X);
            if (sameOverlapsAcross || IsPrimarySeparationEdge(fr, sr, edge))
                return null;
        }

        SharedMonitor? best = null;
        var bestScore = double.MaxValue;
        foreach (var cand in targetPool)
        {
            var cr = RectOf(cand);
            var along = AlongGap(fr, cr, edge);
            if (along < -SeamTolerance) continue;
            if (!IsPrimarySeparationEdge(fr, cr, edge)) continue;

            var acrossStart = edge is CrossEdge.Left or CrossEdge.Right ? (double)cr.Y : cr.X;
            var acrossEnd = acrossStart + (edge is CrossEdge.Left or CrossEdge.Right ? cr.Height : cr.Width);
            var perpDist = crossing < acrossStart ? acrossStart - crossing : (crossing > acrossEnd ? crossing - acrossEnd : 0.0);
            var score = Math.Max(0.0, along) + perpDist;
            if (score < bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }
        return best;
    }

    private static bool IsPrimarySeparationEdge(SharedLayoutRect from, SharedLayoutRect to, CrossEdge edge)
    {
        var r = to.X - from.Right;
        var l = from.X - to.Right;
        var b = to.Y - from.Bottom;
        var t = from.Y - to.Bottom;
        var maxGap = Math.Max(Math.Max(r, l), Math.Max(b, t));
        var along = AlongGap(from, to, edge);
        return maxGap >= -SeamTolerance && along >= maxGap - SeamTolerance;
    }

    private static double AlongGap(SharedLayoutRect from, SharedLayoutRect to, CrossEdge edge) => edge switch
    {
        CrossEdge.Right => to.X - from.Right,
        CrossEdge.Left => from.X - to.Right,
        CrossEdge.Bottom => to.Y - from.Bottom,
        CrossEdge.Top => from.Y - to.Bottom,
        _ => double.NegativeInfinity
    };

    private static double ComputeLogicalOvershoot(SharedMonitor from, CrossEdge edge, double endGx, double endGy) => edge switch
    {
        CrossEdge.Right => Math.Max(0.0, endGx - (from.X + from.CanvasWidth)),
        CrossEdge.Left => Math.Max(0.0, from.X - endGx),
        CrossEdge.Bottom => Math.Max(0.0, endGy - (from.Y + from.CanvasHeight)),
        CrossEdge.Top => Math.Max(0.0, from.Y - endGy),
        _ => 0.0
    };

    private static int ScaleOvershootToPixels(SharedMonitor target, bool horizontal, double overshootLogical)
    {
        if (overshootLogical <= 0) return 0;
        var dstSpan = horizontal ? Math.Max(1, target.Width) : Math.Max(1, target.Height);
        var canvasSpan = horizontal ? Math.Max(1, target.CanvasWidth) : Math.Max(1, target.CanvasHeight);
        var px = (int)Math.Round(overshootLogical * dstSpan / canvasSpan);
        return Math.Clamp(px, 0, Math.Max(0, dstSpan / 3));
    }

    private static (int X, int Y) MapDirectEntry(
        SharedMonitor target, CrossEdge edge, double endGx, double endGy, double crossing, double overshootLogical)
    {
        var horizontal = edge is CrossEdge.Left or CrossEdge.Right;
        var extra = Math.Max(EntryInset, ScaleOvershootToPixels(target, horizontal, overshootLogical));
        if (horizontal)
        {
            var tyLogical = Math.Clamp(endGy, target.Y, target.Y + target.CanvasHeight - 1);
            var ty = target.NativeY + (int)Math.Clamp(Math.Round((tyLogical - target.Y) * target.Height / Math.Max(1, target.CanvasHeight)), 0, target.Height - 1);
            var tx = edge == CrossEdge.Right
                ? Clamp(target.NativeX + extra, target.NativeX + EntryInset, target.NativeX + target.Width - 1 - EntryInset)
                : Clamp(target.NativeX + target.Width - 1 - extra, target.NativeX + EntryInset, target.NativeX + target.Width - 1 - EntryInset);
            return (tx, ty);
        }
        else
        {
            var txLogical = Math.Clamp(endGx, target.X, target.X + target.CanvasWidth - 1);
            var tx = target.NativeX + (int)Math.Clamp(Math.Round((txLogical - target.X) * target.Width / Math.Max(1, target.CanvasWidth)), 0, target.Width - 1);
            var ty = edge == CrossEdge.Bottom
                ? Clamp(target.NativeY + extra, target.NativeY + EntryInset, target.NativeY + target.Height - 1 - EntryInset)
                : Clamp(target.NativeY + target.Height - 1 - extra, target.NativeY + EntryInset, target.NativeY + target.Height - 1 - EntryInset);
            return (tx, ty);
        }
    }

    private static (int X, int Y) MapGapBridgeEntry(
        SharedMonitor from, SharedMonitor target, CrossEdge edge, double crossing, double overshootLogical)
    {
        var tr = RectOf(target);
        var horizontal = edge is CrossEdge.Left or CrossEdge.Right;
        var extra = Math.Max(EntryInset, ScaleOvershootToPixels(target, horizontal, overshootLogical));

        // 统一按真实共享逻辑坐标直接投影并裁剪到对端边界（与 MonitorTopologyRouter 完全一致），
        // 保证跨间隙落点始终是物理空间中最近的点，绝不把平板顶边跳变到对端最顶部
        if (horizontal)
        {
            var tx = edge == CrossEdge.Right
                ? Clamp(target.NativeX + extra, target.NativeX + EntryInset, target.NativeX + target.Width - 1 - EntryInset)
                : Clamp(target.NativeX + target.Width - 1 - extra, target.NativeX + EntryInset, target.NativeX + target.Width - 1 - EntryInset);
            var clampedY = Math.Clamp(crossing, tr.Y, tr.Bottom - 1);
            var ty = target.NativeY + (int)Math.Clamp(Math.Round((clampedY - tr.Y) * target.Height / Math.Max(1, tr.Height)), 2, Math.Max(2, target.Height - 3));
            return (tx, Clamp(ty, target.NativeY, target.NativeY + target.Height - 1));
        }
        else
        {
            var ty = edge == CrossEdge.Bottom
                ? Clamp(target.NativeY + extra, target.NativeY + EntryInset, target.NativeY + target.Height - 1 - EntryInset)
                : Clamp(target.NativeY + target.Height - 1 - extra, target.NativeY + EntryInset, target.NativeY + target.Height - 1 - EntryInset);
            var clampedX = Math.Clamp(crossing, tr.X, tr.Right - 1);
            var tx = target.NativeX + (int)Math.Clamp(Math.Round((clampedX - tr.X) * target.Width / Math.Max(1, tr.Width)), 2, Math.Max(2, target.Width - 3));
            return (Clamp(tx, target.NativeX, target.NativeX + target.Width - 1), ty);
        }
    }

    // ------------------------------------------------------------------ internals

    private KvmRouteDecision EnterPeerLocked(SharedMonitor peer, int peerX, int peerY, int leaveX, int leaveY)
    {
        _onRemote = true;
        _activePeerOwner = peer.Owner;
        _remoteX = peerX;
        _remoteY = peerY;
        _leaveLocalX = leaveX;
        _leaveLocalY = leaveY;
        _hasLeavePoint = true;
        return new(KvmRouteActionKind.EnterPeer, peer.Owner, peerX, peerY, leaveX, leaveY);
    }

    private KvmRouteDecision ReturnLocalLocked(int localX, int localY)
    {
        _onRemote = false;
        _activePeerOwner = string.Empty;
        _leaveLocalX = localX;
        _leaveLocalY = localY;
        _hasLeavePoint = true;
        return new(KvmRouteActionKind.ReturnLocal, _localOwner, localX, localY, localX, localY);
    }

    private KvmRouteDecision ForceReturnLocalLocked()
    {
        _onRemote = false;
        _activePeerOwner = string.Empty;
        if (_localMonitors.Count == 0)
            return new(KvmRouteActionKind.ReturnLocal, _localOwner, _leaveLocalX, _leaveLocalY, _leaveLocalX, _leaveLocalY);

        var preferred = _hasLeavePoint
            ? FindCurrent(_localMonitors, _leaveLocalX, _leaveLocalY) ?? NearestMonitor(_localMonitors, _leaveLocalX, _leaveLocalY)
            : _localMonitors.FirstOrDefault(m => m.Primary) ?? _localMonitors[0];
        var rx = _hasLeavePoint
            ? Clamp(_leaveLocalX, preferred.NativeX, preferred.NativeX + preferred.Width - 1)
            : preferred.NativeX + preferred.Width / 2;
        var ry = _hasLeavePoint
            ? Clamp(_leaveLocalY, preferred.NativeY, preferred.NativeY + preferred.Height - 1)
            : preferred.NativeY + preferred.Height / 2;
        return new(KvmRouteActionKind.ReturnLocal, _localOwner, rx, ry, rx, ry);
    }

    private static bool Contains(SharedMonitor m, int x, int y) =>
        x >= m.NativeX && x < m.NativeX + m.Width && y >= m.NativeY && y < m.NativeY + m.Height;

    private static bool Touches(SharedMonitor m, int x, int y) =>
        x >= m.NativeX - SeamTolerance && x < m.NativeX + m.Width + SeamTolerance &&
        y >= m.NativeY - SeamTolerance && y < m.NativeY + m.Height + SeamTolerance;

    private static SharedMonitor? FindCurrent(List<SharedMonitor> list, int x, int y) =>
        list.FirstOrDefault(m => Contains(m, x, y)) ?? list.FirstOrDefault(m => Touches(m, x, y));

    private static SharedMonitor? FindMonitorAt(List<SharedMonitor> list, int x, int y) =>
        list.FirstOrDefault(m => Contains(m, x, y));

    private static bool ContainsAny(List<SharedMonitor> list, int x, int y) => FindMonitorAt(list, x, y) != null;

    private static SharedMonitor NearestMonitor(List<SharedMonitor> list, int x, int y) =>
        list.OrderBy(m =>
        {
            var cx = Clamp(x, m.NativeX, m.NativeX + m.Width - 1);
            var cy = Clamp(y, m.NativeY, m.NativeY + m.Height - 1);
            long dx = x - cx, dy = y - cy;
            return dx * dx + dy * dy;
        }).First();

    private static SharedLayoutRect RectOf(SharedMonitor m) => new(m.X, m.Y, m.CanvasWidth, m.CanvasHeight);

    private static int Clamp(int value, int min, int max) => max < min ? min : Math.Clamp(value, min, max);

    private static bool IsMenuTriggerModifier(ushort vk) => vk is 0x12 or 0xA4 or 0xA5 or 0x5B or 0x5C; // Alt / Win

    private static bool IsModifier(ushort vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;
}
