namespace RestoreDesktopIcons.Services;

/// <summary>
/// 桌面工作区矩形（DIP 坐标系，零 UI 依赖）
/// </summary>
public readonly record struct StackWorkArea(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
}

/// <summary>
/// 参与堆叠布局的单个浮窗描述
/// </summary>
public sealed record FloatingWidgetSlot(
    string WidgetKey,
    long TriggerSequence,
    double Width,
    double Height,
    double? PreferredLeft = null,
    double? PreferredTop = null,
    bool IsSuspended = false);

/// <summary>
/// 计算得到的单个浮窗目标停靠位置
/// </summary>
public sealed record FloatingWidgetPlacement(
    string WidgetKey,
    double Left,
    double Top,
    double Width,
    double Height,
    bool WasDisplacedByCollision)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
}

/// <summary>
/// 多提醒浮窗递进向上堆叠纯算法内核（零 WPF / 零 Win32 依赖）：
/// - 严格按触发先后顺序（TriggerSequence 升序）依次落位；
/// - 先触发者落位在基准位（用户自定义坐标或默认右下角），后触发者若发生碰撞则递进向正上方避让；
/// - 若上方触顶无法容纳，则自动向左换列停靠并夹紧在 WorkArea 内，杜绝重叠或裁切出屏；
/// - 下方先触发浮窗关闭后，重算布局时上方浮窗自动回归底部基准位（或原保存位）；
/// - 支持隐私遮罩临时挂起/恢复（保留原始 TriggerSequence 不颠倒顺序）与右下角磁吸复位判定。
/// </summary>
public static class FloatingWidgetStackCoordinator
{
    public const double DefaultEdgeMargin = 16.0;
    public const double DefaultStackGap = 12.0;
    public const double DefaultSnapBackRadius = 36.0;
    private const double OverlapTolerance = 0.5;
    private const int MaxCollisionIterations = 64;

    public static IReadOnlyDictionary<string, FloatingWidgetPlacement> ComputeLayout(
        IReadOnlyList<FloatingWidgetSlot> activeSlots,
        StackWorkArea workArea,
        double edgeMargin = DefaultEdgeMargin,
        double stackGap = DefaultStackGap)
    {
        var results = new Dictionary<string, FloatingWidgetPlacement>(StringComparer.OrdinalIgnoreCase);
        if (activeSlots == null || activeSlots.Count == 0)
            return results;

        double safeWorkWidth = Math.Max(1.0, workArea.Width);
        double safeWorkHeight = Math.Max(1.0, workArea.Height);
        var safeArea = new StackWorkArea(workArea.Left, workArea.Top, safeWorkWidth, safeWorkHeight);
        double safeMargin = Math.Max(0.0, edgeMargin);
        double safeGap = Math.Max(0.0, stackGap);

        // 严格按触发先后顺序排列（跳过隐私临时挂起项）；同序号时以 WidgetKey 字典序确保确定性
        var ordered = activeSlots
            .Where(s => s != null && !s.IsSuspended && !string.IsNullOrWhiteSpace(s.WidgetKey))
            .OrderBy(s => s.TriggerSequence)
            .ThenBy(s => s.WidgetKey, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var placed = new List<FloatingWidgetPlacement>(ordered.Count);

        foreach (var slot in ordered)
        {
            double w = Math.Max(1.0, slot.Width);
            double h = Math.Max(1.0, slot.Height);

            double baseLeft;
            double baseTop;

            if (slot.PreferredLeft.HasValue && slot.PreferredTop.HasValue)
            {
                baseLeft = ClampCoordinate(slot.PreferredLeft.Value, safeArea.Left, safeArea.Right - w);
                baseTop = ClampCoordinate(slot.PreferredTop.Value, safeArea.Top, safeArea.Bottom - h);
            }
            else
            {
                baseLeft = ClampCoordinate(safeArea.Right - w - safeMargin, safeArea.Left, safeArea.Right - w);
                baseTop = ClampCoordinate(safeArea.Bottom - h - safeMargin, safeArea.Top, safeArea.Bottom - h);
            }

            double candidateLeft = baseLeft;
            double candidateTop = baseTop;
            bool displaced = false;

            for (int iter = 0; iter < MaxCollisionIterations; iter++)
            {
                var collisions = FindCollidingPlacements(placed, candidateLeft, candidateTop, w, h);
                if (collisions.Count == 0)
                    break;

                displaced = true;

                // 优先递进向上方弹出：紧贴所有碰撞块中最高一块的顶部之上，留出 safeGap 间距
                double minCollidingTop = collisions.Min(p => p.Top);
                double pushedUpTop = minCollidingTop - safeGap - h;

                if (pushedUpTop >= safeArea.Top)
                {
                    candidateTop = pushedUpTop;
                    continue;
                }

                // 上方空间不足触顶：向左换列停靠，并从该列底部基准位重新向上试探
                double minCollidingLeft = collisions.Min(p => p.Left);
                double shiftedLeft = minCollidingLeft - safeGap - w;

                if (shiftedLeft >= safeArea.Left)
                {
                    candidateLeft = shiftedLeft;
                    candidateTop = ClampCoordinate(safeArea.Bottom - h - safeMargin, safeArea.Top, safeArea.Bottom - h);
                    continue;
                }

                // 极端小屏兜底：夹紧到屏幕工作区顶部不裁切并结束迭代，避免死循环
                candidateLeft = ClampCoordinate(candidateLeft, safeArea.Left, safeArea.Right - w);
                candidateTop = ClampCoordinate(pushedUpTop, safeArea.Top, safeArea.Bottom - h);
                break;
            }

            candidateLeft = ClampCoordinate(candidateLeft, safeArea.Left, safeArea.Right - w);
            candidateTop = ClampCoordinate(candidateTop, safeArea.Top, safeArea.Bottom - h);

            var placement = new FloatingWidgetPlacement(
                slot.WidgetKey,
                candidateLeft,
                candidateTop,
                w,
                h,
                displaced);

            placed.Add(placement);
            results[slot.WidgetKey] = placement;
        }

        return results;
    }

    /// <summary>
    /// 判定用户手动拖拽结束坐标是否足够靠近右下角默认停靠位（自动吸附并清除自定义固化坐标，恢复自动递进堆叠）
    /// </summary>
    public static bool ShouldSnapBackToDefaultDock(
        double droppedLeft,
        double droppedTop,
        double width,
        double height,
        StackWorkArea workArea,
        double snapRadius = DefaultSnapBackRadius,
        double edgeMargin = DefaultEdgeMargin)
    {
        double w = Math.Max(1.0, width);
        double h = Math.Max(1.0, height);
        double defaultLeft = ClampCoordinate(workArea.Right - w - edgeMargin, workArea.Left, workArea.Right - w);
        double defaultTop = ClampCoordinate(workArea.Bottom - h - edgeMargin, workArea.Top, workArea.Bottom - h);

        return Math.Abs(droppedLeft - defaultLeft) <= snapRadius &&
               Math.Abs(droppedTop - defaultTop) <= snapRadius;
    }

    /// <summary>
    /// 根据屏幕工作区高度与当前活跃浮窗数量动态计算卡片滚动区最大高度，
    /// 让 125%/150% 高 DPI 笔记本在 2 个浮窗同时出现时也能尽量保持单列上下整齐堆叠而非过早横向占屏。
    /// </summary>
    public static double ComputeAdaptiveCardsMaxHeight(
        double workAreaHeight,
        int visibleWidgetCount,
        double widgetChromeHeight = 84.0,
        double edgeMargin = DefaultEdgeMargin,
        double stackGap = DefaultStackGap)
    {
        if (visibleWidgetCount <= 1)
        {
            double singleCap = workAreaHeight - edgeMargin * 2 - widgetChromeHeight;
            return Math.Clamp(singleCap, 180.0, 440.0);
        }

        int stackedSlots = Math.Min(visibleWidgetCount, 2);
        double perWidgetTotal = (workAreaHeight - edgeMargin * 2 - stackGap * (stackedSlots - 1)) / stackedSlots;
        double cardsBudget = perWidgetTotal - widgetChromeHeight;
        return Math.Clamp(cardsBudget, 150.0, 420.0);
    }

    /// <summary>
    /// 检测两个浮窗矩形是否存在物理重叠（用于算法和单测不变量断言）
    /// </summary>
    public static bool RectsOverlap(
        double leftA, double topA, double widthA, double heightA,
        double leftB, double topB, double widthB, double heightB)
    {
        double rightA = leftA + widthA;
        double bottomA = topA + heightA;
        double rightB = leftB + widthB;
        double bottomB = topB + heightB;

        bool horizOverlap = leftA < rightB - OverlapTolerance && rightA > leftB + OverlapTolerance;
        bool vertOverlap = topA < bottomB - OverlapTolerance && bottomA > topB + OverlapTolerance;
        return horizOverlap && vertOverlap;
    }

    private static List<FloatingWidgetPlacement> FindCollidingPlacements(
        List<FloatingWidgetPlacement> placed,
        double left,
        double top,
        double width,
        double height)
    {
        var collisions = new List<FloatingWidgetPlacement>();
        foreach (var p in placed)
        {
            if (RectsOverlap(left, top, width, height, p.Left, p.Top, p.Width, p.Height))
            {
                collisions.Add(p);
            }
        }
        return collisions;
    }

    private static double ClampCoordinate(double value, double min, double max)
    {
        if (max <= min)
            return min;
        return Math.Clamp(value, min, max);
    }
}

/// <summary>
/// 有状态的多浮窗生命周期与触发顺序追踪器（纯内存零 UI 依赖）：
/// - 浮窗由隐藏变为可见时分配单调递增 TriggerSequence；
/// - 隐私遮罩临时挂起（Suspend）期间隐藏但完整保留原 TriggerSequence，恢复后维持原先后堆叠顺序；
/// - 已可见浮窗高度变化时保留原 TriggerSequence 并重算全量坐标；
/// - 下方浮窗真正隐藏/关闭时移出集合，使上方浮窗目标坐标回落至底部基准位；
/// - 曾关闭的浮窗再次显示时获得新序号，自动成为后触发者并向上堆叠。
/// </summary>
public sealed class FloatingWidgetStackTracker
{
    private readonly Dictionary<string, FloatingWidgetSlot> _activeSlots = new(StringComparer.OrdinalIgnoreCase);
    private long _nextSequence;

    public int ActiveCount => _activeSlots.Values.Count(s => !s.IsSuspended);
    public int TotalTrackedCount => _activeSlots.Count;

    public bool IsActive(string widgetKey) =>
        _activeSlots.TryGetValue(widgetKey, out var slot) && !slot.IsSuspended;

    public bool IsSuspended(string widgetKey) =>
        _activeSlots.TryGetValue(widgetKey, out var slot) && slot.IsSuspended;

    public long? GetTriggerSequence(string widgetKey) =>
        _activeSlots.TryGetValue(widgetKey, out var slot) ? slot.TriggerSequence : null;

    public IReadOnlyDictionary<string, FloatingWidgetPlacement> ShowOrUpdate(
        string widgetKey,
        double width,
        double height,
        double? preferredLeft,
        double? preferredTop,
        StackWorkArea workArea,
        double edgeMargin = FloatingWidgetStackCoordinator.DefaultEdgeMargin,
        double stackGap = FloatingWidgetStackCoordinator.DefaultStackGap)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(widgetKey);

        // 若此前仅处于隐私挂起态，恢复时必须沿用原来的 TriggerSequence，绝不颠倒原触发顺序！
        long sequence = _activeSlots.TryGetValue(widgetKey, out var existing)
            ? existing.TriggerSequence
            : ++_nextSequence;

        _activeSlots[widgetKey] = new FloatingWidgetSlot(
            widgetKey,
            sequence,
            width,
            height,
            preferredLeft,
            preferredTop,
            IsSuspended: false);

        return ComputeCurrentLayout(workArea, edgeMargin, stackGap);
    }

    public IReadOnlyDictionary<string, FloatingWidgetPlacement> UpdatePreferredPosition(
        string widgetKey,
        double? preferredLeft,
        double? preferredTop,
        StackWorkArea workArea,
        double edgeMargin = FloatingWidgetStackCoordinator.DefaultEdgeMargin,
        double stackGap = FloatingWidgetStackCoordinator.DefaultStackGap)
    {
        if (_activeSlots.TryGetValue(widgetKey, out var existing))
        {
            _activeSlots[widgetKey] = existing with
            {
                PreferredLeft = preferredLeft,
                PreferredTop = preferredTop
            };
        }

        return ComputeCurrentLayout(workArea, edgeMargin, stackGap);
    }

    /// <summary>
    /// 隐私遮罩激活等临时避让场景：仅挂起可见性，完整保留 TriggerSequence 以便恢复原堆叠顺序
    /// </summary>
    public IReadOnlyDictionary<string, FloatingWidgetPlacement> Suspend(
        string widgetKey,
        StackWorkArea workArea,
        double edgeMargin = FloatingWidgetStackCoordinator.DefaultEdgeMargin,
        double stackGap = FloatingWidgetStackCoordinator.DefaultStackGap)
    {
        if (_activeSlots.TryGetValue(widgetKey, out var existing) && !existing.IsSuspended)
        {
            _activeSlots[widgetKey] = existing with { IsSuspended = true };
        }

        return ComputeCurrentLayout(workArea, edgeMargin, stackGap);
    }

    public void SuspendAll()
    {
        foreach (string key in _activeSlots.Keys.ToList())
        {
            _activeSlots[key] = _activeSlots[key] with { IsSuspended = true };
        }
    }

    public IReadOnlyDictionary<string, FloatingWidgetPlacement> ResumeAll(
        StackWorkArea workArea,
        double edgeMargin = FloatingWidgetStackCoordinator.DefaultEdgeMargin,
        double stackGap = FloatingWidgetStackCoordinator.DefaultStackGap)
    {
        foreach (string key in _activeSlots.Keys.ToList())
        {
            _activeSlots[key] = _activeSlots[key] with { IsSuspended = false };
        }

        return ComputeCurrentLayout(workArea, edgeMargin, stackGap);
    }

    public IReadOnlyDictionary<string, FloatingWidgetPlacement> Hide(
        string widgetKey,
        StackWorkArea workArea,
        double edgeMargin = FloatingWidgetStackCoordinator.DefaultEdgeMargin,
        double stackGap = FloatingWidgetStackCoordinator.DefaultStackGap)
    {
        _activeSlots.Remove(widgetKey);
        return ComputeCurrentLayout(workArea, edgeMargin, stackGap);
    }

    public IReadOnlyDictionary<string, FloatingWidgetPlacement> ComputeCurrentLayout(
        StackWorkArea workArea,
        double edgeMargin = FloatingWidgetStackCoordinator.DefaultEdgeMargin,
        double stackGap = FloatingWidgetStackCoordinator.DefaultStackGap)
    {
        return FloatingWidgetStackCoordinator.ComputeLayout(
            _activeSlots.Values.ToList(),
            workArea,
            edgeMargin,
            stackGap);
    }

    public void Clear()
    {
        _activeSlots.Clear();
    }
}
