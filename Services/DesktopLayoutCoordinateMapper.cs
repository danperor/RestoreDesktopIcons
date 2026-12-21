using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

public sealed record LiveDesktopIconDescriptor(
    IntPtr Pidl,
    string DisplayName,
    string ParsingName,
    string? PidlBase64,
    string? ShortcutTarget,
    int CurrentX,
    int CurrentY);

public sealed record PlannedIconMove(
    IntPtr Pidl,
    string DisplayName,
    int CurrentX,
    int CurrentY,
    int TargetX,
    int TargetY,
    bool IsMatchedFromSnapshot,
    bool WasRemappedOrClamped,
    int TargetMonitorIndex);

public sealed record RestoreLayoutPlan(
    List<PlannedIconMove> Moves,
    int MatchedCount,
    int RemappedOrClampedCount,
    int RelocatedNewIconCount,
    bool IsExactSameTopology,
    string TopologyMappingSummary);

/// <summary>
/// 桌面图标多屏拓扑映射、四轮精准身份匹配与网格防冲突排布纯算法引擎（零 COM / 零 UI 依赖）
/// </summary>
public static class DesktopLayoutCoordinateMapper
{
    private const int DefaultGridOffsetX = 22;
    private const int DefaultGridOffsetY = 2;

    public static RestoreLayoutPlan BuildRestorePlan(
        LayoutSnapshotModel snapshot,
        DisplayTopologyModel currentTopology,
        IReadOnlyList<LiveDesktopIconDescriptor> liveItems,
        int liveGridSpacingX,
        int liveGridSpacingY)
    {
        int stepX = liveGridSpacingX > 20 ? liveGridSpacingX : (snapshot.GridSpacingX > 20 ? snapshot.GridSpacingX : 80);
        int stepY = liveGridSpacingY > 20 ? liveGridSpacingY : (snapshot.GridSpacingY > 20 ? snapshot.GridSpacingY : 80);

        // 1. 四轮独立分层匹配，彻底消灭单循环共享 ShortcutTarget 抢坑
        var matchedPairs = MatchIconsMultiPass(snapshot.Icons, liveItems);
        var matchedPidlSet = new HashSet<IntPtr>(matchedPairs.Select(p => p.Live.Pidl));

        var currentMonitors = BuildEffectiveMonitors(currentTopology);
        var savedMonitors = snapshot.Topology?.Monitors is { Count: > 0 }
            ? snapshot.Topology.Monitors
            : [];

        bool sameGeometry = snapshot.Topology != null && snapshot.Topology.MatchesSameLayoutGeometry(currentTopology);
        bool sameSpacing = snapshot.GridSpacingX <= 20 || snapshot.GridSpacingY <= 20 ||
                           (Math.Abs(snapshot.GridSpacingX - stepX) <= 2 && Math.Abs(snapshot.GridSpacingY - stepY) <= 2);
        bool exactSameTopology = sameGeometry && sameSpacing;

        // 2. 构建旧屏幕 -> 新屏幕的确定性配对表
        var monitorMap = PairSavedMonitorsToCurrent(savedMonitors, currentMonitors);

        // 从当前桌面现存图标推断每块屏幕真实的网格起点偏移（例如 Win11 常见的 +22, +2）
        var gridOrigins = InferMonitorGridOrigins(currentMonitors, liveItems, stepX, stepY);

        // 按原生归属屏优先、溢出屏次之排序，防止副屏拔掉后溢出图标抢占主屏原住民的格子
        var pendingPlacements = new List<(IconItemModel Saved, LiveDesktopIconDescriptor Live, int SavedMonIdx, int TargetMonIdx, bool IsOverflow)>();
        foreach (var (saved, live) in matchedPairs)
        {
            int savedMonIdx = FindOwningMonitorIndex(saved.X, saved.Y, savedMonitors);
            if (savedMonIdx >= 0 && monitorMap.TryGetValue(savedMonIdx, out var mapping))
            {
                pendingPlacements.Add((saved, live, savedMonIdx, mapping.TargetIndex, mapping.IsOverflow));
            }
            else
            {
                int primaryIdx = FindPrimaryMonitorIndex(currentMonitors);
                pendingPlacements.Add((saved, live, -1, primaryIdx, savedMonitors.Count > 0));
            }
        }

        var orderedPlacements = pendingPlacements
            .OrderBy(p => p.IsOverflow ? 1 : 0)
            .ThenBy(p => p.Saved.X)
            .ThenBy(p => p.Saved.Y)
            .ToList();

        var occupiedCells = new HashSet<(int MonIdx, int Col, int Row)>();
        var moves = new List<PlannedIconMove>(liveItems.Count);
        int remappedOrClampedCount = 0;

        foreach (var item in orderedPlacements)
        {
            var targetMon = currentMonitors[item.TargetMonIdx];
            var targetWa = GetEffectiveWorkArea(targetMon);
            var (originOffX, originOffY) = gridOrigins[item.TargetMonIdx];

            int desiredX;
            int desiredY;
            bool wasRemapped = item.IsOverflow;

            if (exactSameTopology && !item.IsOverflow && IsInsideWorkAreaMargin(item.Saved.X, item.Saved.Y, targetWa, stepX, stepY))
            {
                // 同拓扑 + 同间距：100% 像素级原样坐标，绝不篡改哪怕 1 像素！
                desiredX = item.Saved.X;
                desiredY = item.Saved.Y;
            }
            else if (item.SavedMonIdx >= 0 && item.SavedMonIdx < savedMonitors.Count)
            {
                var savedMon = savedMonitors[item.SavedMonIdx];
                var savedWa = GetEffectiveWorkArea(savedMon);
                int relX = item.Saved.X - savedWa.Left;
                int relY = item.Saved.Y - savedWa.Top;

                bool sameMonSize = savedWa.Width == targetWa.Width && savedWa.Height == targetWa.Height;
                if (!item.IsOverflow && sameMonSize && sameSpacing)
                {
                    // 典型场景：主屏分辨率不变，仅因插拔副屏导致 ClientBounds 原点变化 (0,0) <-> (1324,1440)
                    desiredX = targetWa.Left + relX;
                    desiredY = targetWa.Top + relY;
                    wasRemapped = desiredX != item.Saved.X || desiredY != item.Saved.Y;
                }
                else
                {
                    // 分辨率或 DPI/网格间距发生变化，或副屏移除溢出：按网格槽位精确映射
                    int savedStepX = snapshot.GridSpacingX > 20 ? snapshot.GridSpacingX : stepX;
                    int savedStepY = snapshot.GridSpacingY > 20 ? snapshot.GridSpacingY : stepY;
                    int col = Math.Max(0, (int)Math.Round((relX - originOffX) / (double)savedStepX));
                    int row = Math.Max(0, (int)Math.Round((relY - originOffY) / (double)savedStepY));

                    var (maxCols, maxRows) = ComputeGridCapacity(targetWa, originOffX, originOffY, stepX, stepY);
                    int clampedCol = Math.Clamp(col, 0, Math.Max(0, maxCols - 1));
                    int clampedRow = Math.Clamp(row, 0, Math.Max(0, maxRows - 1));

                    desiredX = targetWa.Left + originOffX + clampedCol * stepX;
                    desiredY = targetWa.Top + originOffY + clampedRow * stepY;
                    wasRemapped = true;
                }
            }
            else
            {
                // 极旧无 Topology 快照兜底
                desiredX = item.Saved.X;
                desiredY = item.Saved.Y;
                wasRemapped = !IsInsideWorkAreaMargin(desiredX, desiredY, targetWa, stepX, stepY);
            }

            // 严格校验并分配目标屏内的唯一空闲网格槽位（同拓扑原样且无冲突时保留精确像素）
            var (finalX, finalY, cellCol, cellRow, adjustedByCollision) = ResolveValidSlotOnMonitor(
                desiredX,
                desiredY,
                targetWa,
                originOffX,
                originOffY,
                stepX,
                stepY,
                item.TargetMonIdx,
                occupiedCells,
                preserveExactPixelIfFree: exactSameTopology && !wasRemapped);

            occupiedCells.Add((item.TargetMonIdx, cellCol, cellRow));
            if (wasRemapped || adjustedByCollision)
            {
                remappedOrClampedCount++;
            }

            moves.Add(new PlannedIconMove(
                item.Live.Pidl,
                item.Live.DisplayName,
                item.Live.CurrentX,
                item.Live.CurrentY,
                finalX,
                finalY,
                IsMatchedFromSnapshot: true,
                WasRemappedOrClamped: wasRemapped || adjustedByCollision,
                TargetMonitorIndex: item.TargetMonIdx));
        }

        // 3. 处理桌面上新增的未匹配图标：若当前站在已匹配目标格里，必须规划到同屏空位让路！
        int relocatedNewCount = 0;
        foreach (var live in liveItems)
        {
            if (matchedPidlSet.Contains(live.Pidl)) continue;

            int monIdx = FindOwningMonitorIndex(live.CurrentX, live.CurrentY, currentMonitors);
            if (monIdx < 0) monIdx = FindPrimaryMonitorIndex(currentMonitors);

            var monWa = GetEffectiveWorkArea(currentMonitors[monIdx]);
            var (offX, offY) = gridOrigins[monIdx];
            var (curCol, curRow) = ToGridCell(live.CurrentX, live.CurrentY, monWa, offX, offY, stepX, stepY);

            bool collides = occupiedCells.Contains((monIdx, curCol, curRow));
            bool outOfBounds = !IsInsideWorkAreaMargin(live.CurrentX, live.CurrentY, monWa, stepX, stepY);

            if (!collides && !outOfBounds)
            {
                // 不挡路的新图标保持原位不动，同时占住它的格防止后面的新图标撞上去
                occupiedCells.Add((monIdx, curCol, curRow));
                continue;
            }

            var (freeX, freeY, freeCol, freeRow, _) = ResolveValidSlotOnMonitor(
                live.CurrentX,
                live.CurrentY,
                monWa,
                offX,
                offY,
                stepX,
                stepY,
                monIdx,
                occupiedCells,
                preserveExactPixelIfFree: false);

            occupiedCells.Add((monIdx, freeCol, freeRow));
            relocatedNewCount++;

            moves.Add(new PlannedIconMove(
                live.Pidl,
                live.DisplayName,
                live.CurrentX,
                live.CurrentY,
                freeX,
                freeY,
                IsMatchedFromSnapshot: false,
                WasRemappedOrClamped: true,
                TargetMonitorIndex: monIdx));
        }

        string summary = exactSameTopology
            ? "拓扑与网格完全一致（原样像素恢复）"
            : $"跨拓扑智能映射（快照 {snapshot.Topology?.Summary ?? "未知"} -> 当前 {currentTopology.Summary}）";

        return new RestoreLayoutPlan(
            moves,
            matchedPairs.Count,
            remappedOrClampedCount,
            relocatedNewCount,
            exactSameTopology,
            summary);
    }

    /// <summary>
    /// 四轮独立分层匹配：彻底杜绝共享 ShortcutTarget (如 chrome_proxy.exe / Trae CN.exe) 互相抢坑
    /// </summary>
    public static List<(IconItemModel Saved, LiveDesktopIconDescriptor Live)> MatchIconsMultiPass(
        IReadOnlyList<IconItemModel> savedIcons,
        IReadOnlyList<LiveDesktopIconDescriptor> liveItems)
    {
        var results = new List<(IconItemModel, LiveDesktopIconDescriptor)>(Math.Min(savedIcons.Count, liveItems.Count));
        var usedSaved = new HashSet<int>();
        var usedLive = new HashSet<IntPtr>();

        // Pass 1: 绝对 ParsingName (GUID / 完整文件路径)
        var liveByParsing = new Dictionary<string, LiveDesktopIconDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var live in liveItems)
        {
            if (!string.IsNullOrWhiteSpace(live.ParsingName) && !liveByParsing.ContainsKey(live.ParsingName))
                liveByParsing[live.ParsingName] = live;
        }
        for (int i = 0; i < savedIcons.Count; i++)
        {
            var s = savedIcons[i];
            if (!string.IsNullOrWhiteSpace(s.ParsingName) &&
                liveByParsing.TryGetValue(s.ParsingName, out var live) &&
                usedLive.Add(live.Pidl))
            {
                usedSaved.Add(i);
                results.Add((s, live));
            }
        }

        // Pass 2: 二进制 PIDL Base64
        var liveByPidl = new Dictionary<string, LiveDesktopIconDescriptor>(StringComparer.Ordinal);
        foreach (var live in liveItems)
        {
            if (!usedLive.Contains(live.Pidl) && !string.IsNullOrWhiteSpace(live.PidlBase64) && !liveByPidl.ContainsKey(live.PidlBase64))
                liveByPidl[live.PidlBase64] = live;
        }
        for (int i = 0; i < savedIcons.Count; i++)
        {
            if (usedSaved.Contains(i)) continue;
            var s = savedIcons[i];
            if (!string.IsNullOrWhiteSpace(s.PidlBase64) &&
                liveByPidl.TryGetValue(s.PidlBase64, out var live) &&
                usedLive.Add(live.Pidl))
            {
                usedSaved.Add(i);
                results.Add((s, live));
            }
        }

        // Pass 3: 唯一 DisplayName（优先处理 Public\Desktop <-> Users\Desktop 迁移的同名项）
        var remainingLiveByDisplay = liveItems
            .Where(l => !usedLive.Contains(l.Pidl) && !string.IsNullOrWhiteSpace(l.DisplayName))
            .GroupBy(l => l.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var remainingSavedDisplayCounts = savedIcons
            .Where((_, idx) => !usedSaved.Contains(idx))
            .Where(s => !string.IsNullOrWhiteSpace(s.DisplayName))
            .GroupBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < savedIcons.Count; i++)
        {
            if (usedSaved.Contains(i)) continue;
            var s = savedIcons[i];
            if (!string.IsNullOrWhiteSpace(s.DisplayName) &&
                remainingSavedDisplayCounts.GetValueOrDefault(s.DisplayName) == 1 &&
                remainingLiveByDisplay.TryGetValue(s.DisplayName, out var live) &&
                usedLive.Add(live.Pidl))
            {
                usedSaved.Add(i);
                results.Add((s, live));
            }
        }

        // Pass 4: 仅当 ShortcutTarget 在剩余未匹配项中 1 对 1 唯一时匹配（彻底防止 chrome_proxy.exe 等互抢）
        var remainingLiveByTarget = liveItems
            .Where(l => !usedLive.Contains(l.Pidl) && !string.IsNullOrWhiteSpace(l.ShortcutTarget))
            .GroupBy(l => l.ShortcutTarget!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var remainingSavedTargetCounts = savedIcons
            .Where((_, idx) => !usedSaved.Contains(idx))
            .Where(s => !string.IsNullOrWhiteSpace(s.ShortcutTarget))
            .GroupBy(s => s.ShortcutTarget!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < savedIcons.Count; i++)
        {
            if (usedSaved.Contains(i)) continue;
            var s = savedIcons[i];
            if (!string.IsNullOrWhiteSpace(s.ShortcutTarget) &&
                remainingSavedTargetCounts.GetValueOrDefault(s.ShortcutTarget) == 1 &&
                remainingLiveByTarget.TryGetValue(s.ShortcutTarget, out var live) &&
                usedLive.Add(live.Pidl))
            {
                usedSaved.Add(i);
                results.Add((s, live));
            }
        }

        return results;
    }

    private static Dictionary<int, (int TargetIndex, bool IsOverflow)> PairSavedMonitorsToCurrent(
        IReadOnlyList<MonitorInfoModel> savedMonitors,
        IReadOnlyList<MonitorInfoModel> currentMonitors)
    {
        var map = new Dictionary<int, (int TargetIndex, bool IsOverflow)>();
        if (savedMonitors.Count == 0 || currentMonitors.Count == 0) return map;

        var usedCurrent = new HashSet<int>();
        int curPrimary = FindPrimaryMonitorIndex(currentMonitors);

        // 1. 主屏永远优先配对当前主屏
        for (int s = 0; s < savedMonitors.Count; s++)
        {
            if (savedMonitors[s].IsPrimary && usedCurrent.Add(curPrimary))
            {
                map[s] = (curPrimary, false);
                break;
            }
        }

        // 2. 副屏按优先级配对：HardwareId+分辨率 > HardwareId > 分辨率+DeviceName > 分辨率 > DeviceName > 剩余顺序
        var unmatchedSaved = Enumerable.Range(0, savedMonitors.Count).Where(i => !map.ContainsKey(i)).ToList();
        Func<MonitorInfoModel, MonitorInfoModel, bool>[] matchers =
        [
            (sm, cm) => !string.IsNullOrEmpty(sm.HardwareId) && string.Equals(sm.HardwareId, cm.HardwareId, StringComparison.OrdinalIgnoreCase) && sm.Bounds.Width == cm.Bounds.Width && sm.Bounds.Height == cm.Bounds.Height,
            (sm, cm) => !string.IsNullOrEmpty(sm.HardwareId) && string.Equals(sm.HardwareId, cm.HardwareId, StringComparison.OrdinalIgnoreCase),
            (sm, cm) => string.Equals(sm.DeviceName, cm.DeviceName, StringComparison.OrdinalIgnoreCase) && sm.Bounds.Width == cm.Bounds.Width && sm.Bounds.Height == cm.Bounds.Height,
            (sm, cm) => sm.Bounds.Width == cm.Bounds.Width && sm.Bounds.Height == cm.Bounds.Height,
            (sm, cm) => string.Equals(sm.DeviceName, cm.DeviceName, StringComparison.OrdinalIgnoreCase),
            (_, _) => true
        ];

        foreach (var matcher in matchers)
        {
            foreach (int sIdx in unmatchedSaved.ToList())
            {
                int foundCur = -1;
                for (int cIdx = 0; cIdx < currentMonitors.Count; cIdx++)
                {
                    if (!usedCurrent.Contains(cIdx) && matcher(savedMonitors[sIdx], currentMonitors[cIdx]))
                    {
                        foundCur = cIdx;
                        break;
                    }
                }
                if (foundCur >= 0)
                {
                    usedCurrent.Add(foundCur);
                    map[sIdx] = (foundCur, false);
                    unmatchedSaved.Remove(sIdx);
                }
            }
        }

        // 3. 拔掉副屏后多出来的旧屏幕，标记为 IsOverflow=true 回收至主屏
        foreach (int sIdx in unmatchedSaved)
        {
            map[sIdx] = (curPrimary, true);
        }

        return map;
    }

    private static (int X, int Y, int Col, int Row, bool Adjusted) ResolveValidSlotOnMonitor(
        int desiredX,
        int desiredY,
        RectModel wa,
        int offX,
        int offY,
        int stepX,
        int stepY,
        int monIdx,
        HashSet<(int MonIdx, int Col, int Row)> occupied,
        bool preserveExactPixelIfFree)
    {
        var (maxCols, maxRows) = ComputeGridCapacity(wa, offX, offY, stepX, stepY);
        var (rawCol, rawRow) = ToGridCell(desiredX, desiredY, wa, offX, offY, stepX, stepY);
        int startCol = Math.Clamp(rawCol, 0, Math.Max(0, maxCols - 1));
        int startRow = Math.Clamp(rawRow, 0, Math.Max(0, maxRows - 1));

        bool wasClamped = startCol != rawCol || startRow != rawRow;
        if (!wasClamped && !occupied.Contains((monIdx, startCol, startRow)))
        {
            if (preserveExactPixelIfFree && IsInsideWorkAreaMargin(desiredX, desiredY, wa, stepX, stepY))
                return (desiredX, desiredY, startCol, startRow, false);

            int sx = wa.Left + offX + startCol * stepX;
            int sy = wa.Top + offY + startRow * stepY;
            return (sx, sy, startCol, startRow, sx != desiredX || sy != desiredY);
        }

        // 严格在目标屏 [0..maxCols-1] x [0..maxRows-1] 内按列优先寻找最近空闲槽（绝不越界！）
        int col = startCol;
        int row = startRow;
        int totalSlots = Math.Max(1, maxCols * maxRows);
        for (int tried = 0; tried < totalSlots; tried++)
        {
            if (!occupied.Contains((monIdx, col, row)))
            {
                int sx = wa.Left + offX + col * stepX;
                int sy = wa.Top + offY + row * stepY;
                return (sx, sy, col, row, true);
            }

            row++;
            if (row >= maxRows)
            {
                row = 0;
                col = (col + 1) % Math.Max(1, maxCols);
            }
        }

        // 极端兜底：屏幕全满，仍严格钳制在工作区内
        int fallbackX = Math.Clamp(wa.Left + offX + startCol * stepX, wa.Left + 4, Math.Max(wa.Left + 4, wa.Right - stepX));
        int fallbackY = Math.Clamp(wa.Top + offY + startRow * stepY, wa.Top + 2, Math.Max(wa.Top + 2, wa.Bottom - stepY));
        return (fallbackX, fallbackY, startCol, startRow, true);
    }

    private static (int OffX, int OffY)[] InferMonitorGridOrigins(
        IReadOnlyList<MonitorInfoModel> monitors,
        IReadOnlyList<LiveDesktopIconDescriptor> liveItems,
        int stepX,
        int stepY)
    {
        var origins = new (int, int)[monitors.Count];
        for (int i = 0; i < monitors.Count; i++)
        {
            var wa = GetEffectiveWorkArea(monitors[i]);
            var modXs = new List<int>();
            var modYs = new List<int>();
            foreach (var item in liveItems)
            {
                if (item.CurrentX >= wa.Left && item.CurrentX < wa.Right &&
                    item.CurrentY >= wa.Top && item.CurrentY < wa.Bottom)
                {
                    int mx = (item.CurrentX - wa.Left) % stepX;
                    int my = (item.CurrentY - wa.Top) % stepY;
                    if (mx >= 0 && mx < stepX) modXs.Add(mx);
                    if (my >= 0 && my < stepY) modYs.Add(my);
                }
            }

            int offX = modXs.Count > 0
                ? modXs.GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key
                : Math.Min(DefaultGridOffsetX, Math.Max(0, stepX / 4));
            int offY = modYs.Count > 0
                ? modYs.GroupBy(y => y).OrderByDescending(g => g.Count()).First().Key
                : Math.Min(DefaultGridOffsetY, Math.Max(0, stepY / 8));
            origins[i] = (offX, offY);
        }
        return origins;
    }

    private static (int MaxCols, int MaxRows) ComputeGridCapacity(RectModel wa, int offX, int offY, int stepX, int stepY)
    {
        int usableW = Math.Max(stepX, wa.Width - offX);
        int usableH = Math.Max(stepY, wa.Height - offY);
        int cols = Math.Max(1, (usableW + stepX / 5) / stepX);
        int rows = Math.Max(1, (usableH + stepY / 5) / stepY);
        return (cols, rows);
    }

    private static (int Col, int Row) ToGridCell(int x, int y, RectModel wa, int offX, int offY, int stepX, int stepY)
    {
        int col = (int)Math.Round((x - wa.Left - offX) / (double)stepX);
        int row = (int)Math.Round((y - wa.Top - offY) / (double)stepY);
        return (col, row);
    }

    private static bool IsInsideWorkAreaMargin(int x, int y, RectModel wa, int stepX, int stepY)
    {
        int minIconEdgeX = Math.Min(48, stepX / 2);
        int minIconEdgeY = Math.Min(48, stepY / 2);
        return x >= wa.Left && x <= wa.Right - minIconEdgeX &&
               y >= wa.Top && y <= wa.Bottom - minIconEdgeY;
    }

    public static int FindOwningMonitorIndex(int x, int y, IReadOnlyList<MonitorInfoModel> monitors)
    {
        if (monitors.Count == 0) return -1;

        for (int i = 0; i < monitors.Count; i++)
        {
            var cb = monitors[i].ClientBounds.Width > 0 ? monitors[i].ClientBounds : monitors[i].Bounds;
            if (x >= cb.Left && x < cb.Right && y >= cb.Top && y < cb.Bottom)
                return i;
        }

        // 不在任何屏幕内部时，按到矩形边界的最短欧氏距离（而非中心点距离）选取最近屏
        int bestIdx = 0;
        double minDistSq = double.MaxValue;
        for (int i = 0; i < monitors.Count; i++)
        {
            var cb = monitors[i].ClientBounds.Width > 0 ? monitors[i].ClientBounds : monitors[i].Bounds;
            int dx = x < cb.Left ? cb.Left - x : (x >= cb.Right ? x - cb.Right + 1 : 0);
            int dy = y < cb.Top ? cb.Top - y : (y >= cb.Bottom ? y - cb.Bottom + 1 : 0);
            double d2 = (double)dx * dx + (double)dy * dy;
            if (d2 < minDistSq)
            {
                minDistSq = d2;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static int FindPrimaryMonitorIndex(IReadOnlyList<MonitorInfoModel> monitors)
    {
        for (int i = 0; i < monitors.Count; i++)
            if (monitors[i].IsPrimary) return i;
        return 0;
    }

    private static RectModel GetEffectiveWorkArea(MonitorInfoModel mon) =>
        mon.ClientWorkArea.Width > 0 ? mon.ClientWorkArea :
        mon.ClientBounds.Width > 0 ? mon.ClientBounds : mon.WorkArea;

    private static List<MonitorInfoModel> BuildEffectiveMonitors(DisplayTopologyModel topology)
    {
        if (topology.Monitors.Count > 0) return topology.Monitors;
        var vs = topology.VirtualScreen;
        var r = new RectModel(0, 0, Math.Max(800, vs.Width), Math.Max(600, vs.Height));
        return [new MonitorInfoModel { DeviceName = "DEFAULT", IsPrimary = true, Bounds = r, WorkArea = r, ClientBounds = r, ClientWorkArea = r }];
    }
}