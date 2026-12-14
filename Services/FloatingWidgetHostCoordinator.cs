using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using WpfApplication = System.Windows.Application;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 支持随活跃浮窗数量动态调整卡片列表最大高度的浮窗契约（优化高 DPI 笔记本单列堆叠体验）
/// </summary>
public interface IAdaptiveFloatingWidget
{
    void ApplyAdaptiveCardsMaxHeight(double maxHeight);
}

/// <summary>
/// 多桌面提醒浮窗运行时协调宿主：
/// - 统一接入「信用满分守护」与「随手备忘守护」等独立浮窗；
/// - 委托纯算法引擎 FloatingWidgetStackTracker 按触发先后顺序自下而上递进排布；
/// - 复用隐藏窗口时先零闪烁精确测量真实高度再定位展示（修复 B03）；
/// - 隐私遮罩激活期间采用临时挂起语义保留原 TriggerSequence，撤除后严格恢复原堆叠顺序（修复 B04）；
/// - 为位移动画引入代际防重校验，杜绝旧 Completed 回调篡改拖拽或新动画（修复 B05）；
/// - 监听 DisplaySettingsChanged 分辨率/多屏变化并支持右下角磁吸复位（D01 / D02 / D03 / D04）。
/// </summary>
public static class FloatingWidgetHostCoordinator
{
    public const string CreditGuardKey = "CreditGuard";
    public const string TodoMemoKey = "TodoMemo";

    private static readonly TimeSpan SettleAnimationDuration = TimeSpan.FromMilliseconds(220);
    private const double PositionEpsilon = 0.8;

    private sealed class HostedWidgetEntry
    {
        public required Window Window { get; init; }
        public double FallbackWidth { get; set; } = 404;
        public double FallbackHeight { get; set; } = 200;
        public double? PreferredLeft { get; set; }
        public double? PreferredTop { get; set; }
        public bool IsDragging { get; set; }
        public bool IsMeasuringReveal { get; set; }
        public DateTime ShownAtUtc { get; set; }
        public long AnimationGeneration { get; set; }
    }

    private static readonly FloatingWidgetStackTracker _tracker = new();
    private static readonly Dictionary<string, HostedWidgetEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private static bool _displayEventsHooked;
    private static bool _isShuttingDown;

    public static void Initialize()
    {
        _isShuttingDown = false;
        EnsureDisplaySettingsHook();
    }

    /// <summary>
    /// 应用退出前静默清理全部浮窗引用与事件监听，避免逐个关闭时触发无谓下沉动画（D04）
    /// </summary>
    public static void ShutdownAll()
    {
        _isShuttingDown = true;

        if (_displayEventsHooked)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _displayEventsHooked = false;
        }

        foreach (var entry in _entries.Values)
        {
            CancelAnimations(entry);
        }

        _entries.Clear();
        _tracker.Clear();
    }

    public static bool IsWidgetSuspended(string widgetKey) => _tracker.IsSuspended(widgetKey);

    public static StackWorkArea GetCurrentWorkArea()
    {
        Rect wa = SystemParameters.WorkArea;
        return new StackWorkArea(wa.Left, wa.Top, wa.Width, wa.Height);
    }

    /// <summary>
    /// 展示或刷新指定浮窗，并在冲突时按触发先后自动递进向上排布
    /// </summary>
    public static void ShowOrUpdateWidget(
        string widgetKey,
        Window window,
        double estimatedHeight,
        double? preferredLeft,
        double? preferredTop)
    {
        if (window == null || _isShuttingDown) return;
        EnsureDisplaySettingsHook();

        bool wasVisible = window.IsVisible;
        double safeEstHeight = Math.Max(80, estimatedHeight);
        double width = ResolveWindowWidth(window, 404);

        if (!_entries.TryGetValue(widgetKey, out var entry) || !ReferenceEquals(entry.Window, window))
        {
            entry = new HostedWidgetEntry
            {
                Window = window,
                FallbackWidth = width,
                FallbackHeight = safeEstHeight,
                PreferredLeft = preferredLeft,
                PreferredTop = preferredTop,
                ShownAtUtc = DateTime.UtcNow
            };
            _entries[widgetKey] = entry;
        }
        else
        {
            entry.FallbackWidth = width;
            entry.FallbackHeight = safeEstHeight;
            entry.PreferredLeft = preferredLeft;
            entry.PreferredTop = preferredTop;
            if (!wasVisible)
                entry.ShownAtUtc = DateTime.UtcNow;
        }

        StackWorkArea workArea = GetCurrentWorkArea();

        // 计算将要同时可见的浮窗数量，先动态适配卡片列表 MaxHeight（D03）
        int projectedVisibleCount = _tracker.ActiveCount + (_tracker.IsActive(widgetKey) ? 0 : 1);
        ApplyAdaptiveMaxHeightToAll(workArea, projectedVisibleCount, window);

        // 若因浮窗数量变化导致其他已可见浮窗的 MaxHeight 收缩/放宽，先同步刷新它们的真实高度再计算坐标，消除 1 帧跳动
        SyncOtherVisibleWidgetDimensions(widgetKey, workArea);

        if (!wasVisible)
        {
            // B03 核心修复：隐藏复用的窗口可能残留上次不同卡片数时的旧 ActualHeight。
            // 先以 Opacity=0 显示并强制同步 UpdateLayout() 拿到真实渲染尺寸，再精准定位并瞬时显现，零错位零跳动！
            entry.IsMeasuringReveal = true;
            double originalOpacity = window.Opacity <= 0.01 ? 1.0 : window.Opacity;
            try
            {
                // 先在预估位置显示测量
                var preLayout = _tracker.ShowOrUpdate(
                    widgetKey,
                    width,
                    safeEstHeight,
                    preferredLeft,
                    preferredTop,
                    workArea);

                if (preLayout.TryGetValue(widgetKey, out var prePos))
                {
                    ApplyPositionImmediate(entry, prePos.Left, prePos.Top);
                }

                window.Opacity = 0;
                window.Show();
                window.UpdateLayout();

                double measuredW = ResolveWindowWidth(window, width);
                double measuredH = window.ActualHeight > 1 ? window.ActualHeight : safeEstHeight;

                var exactLayout = _tracker.ShowOrUpdate(
                    widgetKey,
                    measuredW,
                    measuredH,
                    preferredLeft,
                    preferredTop,
                    workArea);

                if (exactLayout.TryGetValue(widgetKey, out var exactPos))
                {
                    ApplyPositionImmediate(entry, exactPos.Left, exactPos.Top);
                }

                window.Opacity = originalOpacity;

                // 其余已可见浮窗按需平滑让位
                ApplyLayoutToWindows(exactLayout, animateExceptKey: widgetKey, allowAnimate: true);
            }
            finally
            {
                window.Opacity = originalOpacity;
                entry.IsMeasuringReveal = false;
            }
        }
        else
        {
            window.UpdateLayout();
            double measuredW = ResolveWindowWidth(window, width);
            double measuredH = window.ActualHeight > 1 ? window.ActualHeight : safeEstHeight;

            var layout = _tracker.ShowOrUpdate(
                widgetKey,
                measuredW,
                measuredH,
                preferredLeft,
                preferredTop,
                workArea);

            ApplyLayoutToWindows(layout, animateExceptKey: null, allowAnimate: true);
        }

        // 布局后置微校一次（应对图片/字体异步测量微差）
        WpfApplication.Current?.Dispatcher.InvokeAsync(
            () => NotifyWidgetSizeChanged(widgetKey),
            DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 隐私遮罩激活等场景的临时挂起：立即隐藏窗口但完整保留原 TriggerSequence，解除后维持原堆叠顺序（B04）
    /// </summary>
    public static void SuspendWidgetForPrivacy(string widgetKey, Window? window = null)
    {
        if (_isShuttingDown) return;

        if (_entries.TryGetValue(widgetKey, out var entry))
        {
            window ??= entry.Window;
            CancelAnimations(entry);
        }

        if (window != null && window.IsVisible)
        {
            window.Hide();
        }

        var layout = _tracker.Suspend(widgetKey, GetCurrentWorkArea());
        ApplyLayoutToWindows(layout, animateExceptKey: null, allowAnimate: false);
    }

    /// <summary>
    /// 真正关闭/隐藏指定浮窗，并立即驱动上方剩余浮窗平滑下沉补位至底部基准位
    /// </summary>
    public static void HideWidget(string widgetKey, Window? window = null)
    {
        if (_entries.TryGetValue(widgetKey, out var existing))
        {
            window ??= existing.Window;
            CancelAnimations(existing);
        }

        if (window != null && window.IsVisible)
        {
            window.Hide();
        }

        if (_isShuttingDown)
        {
            _tracker.Hide(widgetKey, GetCurrentWorkArea());
            return;
        }

        StackWorkArea workArea = GetCurrentWorkArea();
        var layout = _tracker.Hide(widgetKey, workArea);
        ApplyAdaptiveMaxHeightToAll(workArea, _tracker.ActiveCount, extraWindow: null);
        ApplyLayoutToWindows(layout, animateExceptKey: null, allowAnimate: true);
    }

    /// <summary>
    /// 窗口销毁时注销引用并触发其余浮窗补位
    /// </summary>
    public static void UnregisterWidget(string widgetKey, Window? window = null)
    {
        if (_entries.TryGetValue(widgetKey, out var existing) &&
            (window == null || ReferenceEquals(existing.Window, window)))
        {
            CancelAnimations(existing);
            _entries.Remove(widgetKey);
        }

        if (_isShuttingDown)
        {
            _tracker.Hide(widgetKey, GetCurrentWorkArea());
            return;
        }

        StackWorkArea workArea = GetCurrentWorkArea();
        var layout = _tracker.Hide(widgetKey, workArea);
        ApplyAdaptiveMaxHeightToAll(workArea, _tracker.ActiveCount, extraWindow: null);
        ApplyLayoutToWindows(layout, animateExceptKey: null, allowAnimate: true);
    }

    /// <summary>
    /// 当浮窗卡片增减导致真实高度变化时调用，重新校准堆叠间距
    /// </summary>
    public static void NotifyWidgetSizeChanged(string widgetKey)
    {
        if (_isShuttingDown || !_tracker.IsActive(widgetKey))
            return;
        if (!_entries.TryGetValue(widgetKey, out var entry))
            return;
        if (entry.IsDragging || entry.IsMeasuringReveal || !entry.Window.IsVisible)
            return;

        double width = ResolveWindowWidth(entry.Window, entry.FallbackWidth);
        double height = ResolveWindowHeight(entry.Window, entry.FallbackHeight);

        var layout = _tracker.ShowOrUpdate(
            widgetKey,
            width,
            height,
            entry.PreferredLeft,
            entry.PreferredTop,
            GetCurrentWorkArea());

        bool justShown = (DateTime.UtcNow - entry.ShownAtUtc).TotalMilliseconds < 250;
        ApplyLayoutToWindows(layout, animateExceptKey: justShown ? widgetKey : null, allowAnimate: true);
    }

    /// <summary>
    /// 用户开始拖拽浮窗前调用：清除属性动画锁并递增代际，防止旧 Completed 回调干扰拖拽（B05）
    /// </summary>
    public static void BeginUserDrag(string widgetKey)
    {
        if (_entries.TryGetValue(widgetKey, out var entry))
        {
            entry.IsDragging = true;
            CancelAnimations(entry);
        }
    }

    /// <summary>
    /// 用户结束拖拽浮窗后调用：
    /// - 若拖回右下角默认停靠位附近（< 36px），自动吸附并清除自定义坐标恢复自动递进堆叠（D02）；
    /// - 否则保存用户自定义坐标并通知其余浮窗按需平滑避让。
    /// </summary>
    public static void EndUserDrag(
        string widgetKey,
        double? droppedLeft,
        double? droppedTop,
        out bool snappedToDefaultDock)
    {
        snappedToDefaultDock = false;
        if (!_entries.TryGetValue(widgetKey, out var entry))
            return;

        entry.IsDragging = false;
        StackWorkArea workArea = GetCurrentWorkArea();

        if (droppedLeft.HasValue && droppedTop.HasValue)
        {
            double w = ResolveWindowWidth(entry.Window, entry.FallbackWidth);
            double h = ResolveWindowHeight(entry.Window, entry.FallbackHeight);

            if (FloatingWidgetStackCoordinator.ShouldSnapBackToDefaultDock(
                droppedLeft.Value, droppedTop.Value, w, h, workArea))
            {
                entry.PreferredLeft = null;
                entry.PreferredTop = null;
                snappedToDefaultDock = true;
            }
            else
            {
                entry.PreferredLeft = droppedLeft;
                entry.PreferredTop = droppedTop;
            }
        }

        if (!_tracker.IsActive(widgetKey))
            return;

        var layout = _tracker.UpdatePreferredPosition(
            widgetKey,
            entry.PreferredLeft,
            entry.PreferredTop,
            workArea);

        ApplyLayoutToWindows(layout, animateExceptKey: null, allowAnimate: true);
    }

    /// <summary>
    /// 清除指定浮窗的自定义停靠坐标，恢复为默认右下角自动停靠并平滑归位
    /// </summary>
    public static void ResetPreferredPosition(string widgetKey)
    {
        if (_entries.TryGetValue(widgetKey, out var entry))
        {
            entry.PreferredLeft = null;
            entry.PreferredTop = null;
        }

        if (!_tracker.IsActive(widgetKey))
            return;

        var layout = _tracker.UpdatePreferredPosition(widgetKey, null, null, GetCurrentWorkArea());
        ApplyLayoutToWindows(layout, animateExceptKey: null, allowAnimate: true);
    }

    private static void EnsureDisplaySettingsHook()
    {
        if (_displayEventsHooked) return;
        _displayEventsHooked = true;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private static void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_isShuttingDown) return;

        WpfApplication.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown || _tracker.ActiveCount == 0) return;

            StackWorkArea workArea = GetCurrentWorkArea();
            ApplyAdaptiveMaxHeightToAll(workArea, _tracker.ActiveCount, extraWindow: null);

            foreach (var kv in _entries.ToList())
            {
                if (_tracker.IsActive(kv.Key) && kv.Value.Window.IsVisible && !kv.Value.IsDragging)
                {
                    kv.Value.Window.UpdateLayout();
                    double w = ResolveWindowWidth(kv.Value.Window, kv.Value.FallbackWidth);
                    double h = ResolveWindowHeight(kv.Value.Window, kv.Value.FallbackHeight);
                    _tracker.ShowOrUpdate(kv.Key, w, h, kv.Value.PreferredLeft, kv.Value.PreferredTop, workArea);
                }
            }

            var layout = _tracker.ComputeCurrentLayout(workArea);
            ApplyLayoutToWindows(layout, animateExceptKey: null, allowAnimate: false);
        });
    }

    private static void ApplyAdaptiveMaxHeightToAll(StackWorkArea workArea, int visibleCount, Window? extraWindow)
    {
        double maxCardsHeight = FloatingWidgetStackCoordinator.ComputeAdaptiveCardsMaxHeight(
            workArea.Height,
            Math.Max(1, visibleCount));

        foreach (var entry in _entries.Values)
        {
            if (entry.Window is IAdaptiveFloatingWidget adaptive)
            {
                adaptive.ApplyAdaptiveCardsMaxHeight(maxCardsHeight);
            }
        }

        if (extraWindow is IAdaptiveFloatingWidget extraAdaptive)
        {
            extraAdaptive.ApplyAdaptiveCardsMaxHeight(maxCardsHeight);
        }
    }

    private static void SyncOtherVisibleWidgetDimensions(string excludeWidgetKey, StackWorkArea workArea)
    {
        foreach (var kv in _entries)
        {
            if (string.Equals(kv.Key, excludeWidgetKey, StringComparison.OrdinalIgnoreCase))
                continue;

            var other = kv.Value;
            if (!_tracker.IsActive(kv.Key) || other.IsDragging || other.IsMeasuringReveal || !other.Window.IsVisible)
                continue;

            other.Window.UpdateLayout();
            double otherW = ResolveWindowWidth(other.Window, other.FallbackWidth);
            double otherH = ResolveWindowHeight(other.Window, other.FallbackHeight);
            _tracker.ShowOrUpdate(kv.Key, otherW, otherH, other.PreferredLeft, other.PreferredTop, workArea);
        }
    }

    private static void CancelAnimations(HostedWidgetEntry entry)
    {
        entry.AnimationGeneration++;
        Window window = entry.Window;
        double curLeft = window.Left;
        double curTop = window.Top;
        window.BeginAnimation(Window.LeftProperty, null);
        window.BeginAnimation(Window.TopProperty, null);
        if (!double.IsNaN(curLeft)) window.Left = curLeft;
        if (!double.IsNaN(curTop)) window.Top = curTop;
    }

    private static void ApplyLayoutToWindows(
        IReadOnlyDictionary<string, FloatingWidgetPlacement> layout,
        string? animateExceptKey,
        bool allowAnimate)
    {
        foreach (var kv in layout)
        {
            if (!_entries.TryGetValue(kv.Key, out var entry))
                continue;

            Window win = entry.Window;
            if (entry.IsDragging || entry.IsMeasuringReveal || !win.IsVisible)
                continue;

            var target = kv.Value;
            bool skipAnim = !allowAnimate ||
                            string.Equals(kv.Key, animateExceptKey, StringComparison.OrdinalIgnoreCase);

            if (skipAnim)
            {
                ApplyPositionImmediate(entry, target.Left, target.Top);
            }
            else
            {
                AnimateWindowPosition(entry, target.Left, target.Top);
            }
        }
    }

    private static void ApplyPositionImmediate(HostedWidgetEntry entry, double left, double top)
    {
        entry.AnimationGeneration++;
        Window window = entry.Window;
        window.BeginAnimation(Window.LeftProperty, null);
        window.BeginAnimation(Window.TopProperty, null);
        window.Left = left;
        window.Top = top;
    }

    private static void AnimateWindowPosition(HostedWidgetEntry entry, double targetLeft, double targetTop)
    {
        Window window = entry.Window;
        double curLeft = double.IsNaN(window.Left) ? targetLeft : window.Left;
        double curTop = double.IsNaN(window.Top) ? targetTop : window.Top;

        bool moveLeft = Math.Abs(curLeft - targetLeft) >= PositionEpsilon;
        bool moveTop = Math.Abs(curTop - targetTop) >= PositionEpsilon;

        if (!moveLeft && !moveTop)
            return;

        // B05 修复：为本轮动画签发唯一代际号，旧动画的延迟 Completed 回调一律安全丢弃
        long generation = ++entry.AnimationGeneration;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        if (moveLeft)
        {
            var animLeft = new DoubleAnimation(curLeft, targetLeft, SettleAnimationDuration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            animLeft.Completed += (_, _) =>
            {
                if (entry.AnimationGeneration != generation || entry.IsDragging || !window.IsVisible)
                    return;
                window.Left = targetLeft;
                window.BeginAnimation(Window.LeftProperty, null);
            };
            window.BeginAnimation(Window.LeftProperty, animLeft, HandoffBehavior.SnapshotAndReplace);
        }

        if (moveTop)
        {
            var animTop = new DoubleAnimation(curTop, targetTop, SettleAnimationDuration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            animTop.Completed += (_, _) =>
            {
                if (entry.AnimationGeneration != generation || entry.IsDragging || !window.IsVisible)
                    return;
                window.Top = targetTop;
                window.BeginAnimation(Window.TopProperty, null);
            };
            window.BeginAnimation(Window.TopProperty, animTop, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static double ResolveWindowWidth(Window window, double fallback)
    {
        if (window.ActualWidth > 1) return window.ActualWidth;
        if (!double.IsNaN(window.Width) && window.Width > 1) return window.Width;
        return fallback;
    }

    private static double ResolveWindowHeight(Window window, double fallback)
    {
        if (window.ActualHeight > 1) return window.ActualHeight;
        if (!double.IsNaN(window.Height) && window.Height > 1) return window.Height;
        return Math.Max(80, fallback);
    }
}
