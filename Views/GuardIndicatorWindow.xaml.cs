using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Cursors = System.Windows.Input.Cursors;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace RestoreDesktopIcons.Views;

public partial class GuardIndicatorWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTransparent = 0x00000020;
    private const int WmDpiChanged = 0x02E0;
    private const int WmDisplayChange = 0x007E;
    private const int WmSettingChange = 0x001A;
    private const uint MonitorDefaultToPrimary = 1;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const double RingCenter = 26;
    private const double RingRadius = 22;
    private const double MaxCapsuleTextWidth = 196;

    private static readonly Dictionary<string, Brush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer _capsuleCollapseTimer;
    private HwndSource? _hwndSource;
    private SmartLockGuardVisualState _visualState = SmartLockGuardVisualState.Starting;
    private bool _hasInitializedState;
    private DateTime? _lastObservedPauseUntilUtc;
    private DateTime? _pauseObservedStartUtc;
    private DateTime? _pauseObservedUntilUtc;
    private bool _isSpinnerRunning;
    private bool _isFailedPulseRunning;
    private bool _isShieldFlipRunning;
    private bool _isCapsuleExpanded;
    private double _capsuleTargetWidth;
    private int _capsuleAnimationToken;
    private bool? _lastAppliedInteractive;
    private bool _repositionPending;
    private bool _nativeStyleErrorLogged;

    public event Action? RestartRequested;
    public event Action? ShowConfigRequested;

    public bool AllowClose { get; set; }

    public GuardIndicatorWindow()
    {
        InitializeComponent();
        Rect workArea = SystemParameters.WorkArea;
        Left = Math.Max(workArea.Left, workArea.Right - Width - 16);
        Top = Math.Max(workArea.Top, workArea.Bottom - Height - 16);

        _capsuleCollapseTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
        _capsuleCollapseTimer.Tick += OnCapsuleCollapseTimerTick;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        SizeChanged += OnSizeChanged;
        Closed += OnClosed;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
    }

    public void SetStatus(
        SmartLockGuardVisualState state,
        SmartLockGuardStatus? status,
        DateTime nowUtc,
        string? detail = null)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => SetStatus(state, status, nowUtc, detail));
            return;
        }

        SmartLockGuardVisualState previousState = _visualState;
        bool hasPreviousState = _hasInitializedState;
        DateTime? previousPauseUntilUtc = _lastObservedPauseUntilUtc;

        _visualState = state;
        _hasInitializedState = true;
        _lastObservedPauseUntilUtc = state == SmartLockGuardVisualState.Paused ? status?.PauseUntilUtc : null;

        bool isFailed = state == SmartLockGuardVisualState.Failed;
        var cursor = isFailed ? Cursors.Hand : Cursors.Arrow;
        HitTargetEllipse.Cursor = cursor;
        CapsuleBorder.Cursor = cursor;

        GuardIndicatorVisualSpec spec = GuardIndicatorVisualPolicy.GetVisualSpec(state);
        ApplyVisualSpec(spec);

        bool shouldFlip = GuardIndicatorVisualPolicy.ShouldAnimateShieldFlip(state, status);
        UpdateShieldFlipAnimation(shouldFlip);

        string tooltip;
        if (state == SmartLockGuardVisualState.Paused)
        {
            tooltip = BuildPausedToolTip(status, nowUtc, detail);
            UpdatePauseProgress(status, nowUtc);
        }
        else
        {
            _pauseObservedStartUtc = null;
            _pauseObservedUntilUtc = null;
            SetProgressArc(0);
            tooltip = state switch
            {
                SmartLockGuardVisualState.Guarding => CombineToolTip(
                    shouldFlip
                        ? "隐私守护中 · 正在静默复核主人身份，面向镜头即可保持不锁屏"
                        : "隐私守护中，离席将自动锁屏",
                    detail),
                SmartLockGuardVisualState.Starting => CombineToolTip("守护自检中", detail),
                SmartLockGuardVisualState.Recovering => CombineToolTip("守护恢复中", detail),
                SmartLockGuardVisualState.Degraded => CombineToolTip("保护退化", status?.DegradedReason ?? detail),
                SmartLockGuardVisualState.Failed => CombineToolTip("保护失效：左键立即重启，右键打开详情", detail),
                _ => CombineToolTip("状态未知，正在确认保护状态", detail)
            };
        }

        HitTargetEllipse.ToolTip = tooltip;
        CapsuleBorder.ToolTip = tooltip;

        string capsuleText = GuardIndicatorVisualPolicy.BuildCapsuleText(state, status, nowUtc);
        if (GuardIndicatorVisualPolicy.ShouldTriggerCapsuleToast(
                hasPreviousState,
                previousState,
                state,
                previousPauseUntilUtc,
                _lastObservedPauseUntilUtc))
        {
            ShowCapsuleToast(capsuleText, spec, GuardIndicatorVisualPolicy.GetCapsuleDuration(state));
        }
        else if (_isCapsuleExpanded)
        {
            CapsuleBorder.BorderBrush = GetBrush(spec.CapsuleBorderHex);
            if (!string.Equals(CapsuleText.Text, capsuleText, StringComparison.Ordinal))
            {
                double measuredWidth = MeasureCapsuleTextWidth(capsuleText);
                if (measuredWidth > _capsuleTargetWidth)
                {
                    _capsuleTargetWidth = measuredWidth;
                    double currentWidth = double.IsNaN(CapsuleTextClip.Width) ? 0 : CapsuleTextClip.Width;
                    var growAnim = new DoubleAnimation(currentWidth, measuredWidth, TimeSpan.FromMilliseconds(140))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    CapsuleTextClip.BeginAnimation(WidthProperty, growAnim);
                }
            }
        }

        ApplyExtendedStyles(isFailed);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void ApplyVisualSpec(GuardIndicatorVisualSpec spec)
    {
        ShieldPath.Fill = GetBrush(spec.ShieldFillHex);
        ShieldPath.Stroke = GetBrush(spec.ShieldStrokeHex);
        BaseRing.Stroke = GetBrush(spec.BaseRingHex);
        ProgressArc.Stroke = GetBrush(spec.AccentHex);
        SpinnerArc.Stroke = GetBrush(spec.AccentHex);

        Brush glyphBrush = GetBrush(spec.GlyphStrokeHex);
        GlyphCheckmark.Stroke = glyphBrush;
        GlyphPause.Stroke = glyphBrush;
        GlyphExclamation.Stroke = glyphBrush;
        GlyphQuestion.Stroke = glyphBrush;

        GlyphCheckmark.Visibility = spec.Glyph == GuardShieldGlyph.Checkmark ? Visibility.Visible : Visibility.Collapsed;
        GlyphPause.Visibility = spec.Glyph == GuardShieldGlyph.Pause ? Visibility.Visible : Visibility.Collapsed;
        GlyphExclamation.Visibility = spec.Glyph == GuardShieldGlyph.Exclamation ? Visibility.Visible : Visibility.Collapsed;
        GlyphQuestion.Visibility = spec.Glyph == GuardShieldGlyph.Question ? Visibility.Visible : Visibility.Collapsed;

        UpdateRingAnimations(spec.RingMode);
    }

    private void UpdateRingAnimations(GuardRingAnimationMode mode)
    {
        bool shouldSpin = mode == GuardRingAnimationMode.Spinning;
        if (shouldSpin != _isSpinnerRunning)
        {
            _isSpinnerRunning = shouldSpin;
            if (shouldSpin)
            {
                SpinnerLayer.Visibility = Visibility.Visible;
                var spinAnim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1350))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                SpinnerRotateTransform.BeginAnimation(RotateTransform.AngleProperty, spinAnim);
            }
            else
            {
                SpinnerRotateTransform.BeginAnimation(RotateTransform.AngleProperty, null);
                SpinnerRotateTransform.Angle = 0;
                SpinnerLayer.Visibility = Visibility.Collapsed;
            }
        }

        bool shouldPulse = mode == GuardRingAnimationMode.BreathingAlert;
        if (shouldPulse != _isFailedPulseRunning)
        {
            _isFailedPulseRunning = shouldPulse;
            if (shouldPulse)
            {
                var pulseAnim = new DoubleAnimation(1.0, 0.35, TimeSpan.FromMilliseconds(1050))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                BaseRing.BeginAnimation(OpacityProperty, pulseAnim);
            }
            else
            {
                BaseRing.BeginAnimation(OpacityProperty, null);
                BaseRing.Opacity = 1.0;
            }
        }
    }

    private void UpdateShieldFlipAnimation(bool shouldFlip)
    {
        if (shouldFlip == _isShieldFlipRunning) return;
        _isShieldFlipRunning = shouldFlip;

        if (shouldFlip)
        {
            var anim = new DoubleAnimationUsingKeyFrames
            {
                Duration = new Duration(TimeSpan.FromMilliseconds(900)),
                RepeatBehavior = RepeatBehavior.Forever
            };
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(225)), new SineEase { EasingMode = EasingMode.EaseIn }));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(-1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(450)), new SineEase { EasingMode = EasingMode.EaseOut }));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(675)), new SineEase { EasingMode = EasingMode.EaseIn }));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(900)), new SineEase { EasingMode = EasingMode.EaseOut }));
            ShieldFlipTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        }
        else
        {
            ShieldFlipTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ShieldFlipTransform.ScaleX = 1.0;
        }
    }

    private double MeasureCapsuleTextWidth(string text)
    {
        CapsuleText.Text = text;
        CapsuleText.Measure(new Size(MaxCapsuleTextWidth, 44));
        return Math.Clamp(Math.Ceiling(CapsuleText.DesiredSize.Width) + 4, 0, MaxCapsuleTextWidth);
    }

    private void ShowCapsuleToast(string text, GuardIndicatorVisualSpec spec, TimeSpan duration)
    {
        _capsuleCollapseTimer.Stop();
        int token = ++_capsuleAnimationToken;
        _isCapsuleExpanded = true;

        CapsuleBorder.BorderBrush = GetBrush(spec.CapsuleBorderHex);
        CapsuleBorder.Visibility = Visibility.Visible;

        double targetWidth = MeasureCapsuleTextWidth(text);
        _capsuleTargetWidth = targetWidth;

        double currentWidth = double.IsNaN(CapsuleTextClip.Width) ? 0 : CapsuleTextClip.Width;
        var widthAnim = new DoubleAnimation(currentWidth, targetWidth, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var opacityAnim = new DoubleAnimation(CapsuleBorder.Opacity, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        CapsuleTextClip.BeginAnimation(WidthProperty, widthAnim);
        CapsuleBorder.BeginAnimation(OpacityProperty, opacityAnim);

        _capsuleCollapseTimer.Interval = duration;
        _capsuleCollapseTimer.Tag = token;
        _capsuleCollapseTimer.Start();
    }

    private void OnCapsuleCollapseTimerTick(object? sender, EventArgs e)
    {
        _capsuleCollapseTimer.Stop();
        if (_capsuleCollapseTimer.Tag is int tagToken && tagToken != _capsuleAnimationToken) return;
        CollapseCapsuleToast();
    }

    private void CollapseCapsuleToast()
    {
        int token = ++_capsuleAnimationToken;
        _isCapsuleExpanded = false;
        _capsuleTargetWidth = 0;

        double currentWidth = double.IsNaN(CapsuleTextClip.Width) ? 0 : CapsuleTextClip.Width;
        var widthAnim = new DoubleAnimation(currentWidth, 0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var opacityAnim = new DoubleAnimation(CapsuleBorder.Opacity, 0.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        widthAnim.Completed += (_, _) =>
        {
            if (token != _capsuleAnimationToken) return;
            CapsuleTextClip.BeginAnimation(WidthProperty, null);
            CapsuleTextClip.Width = 0;
            CapsuleBorder.BeginAnimation(OpacityProperty, null);
            CapsuleBorder.Opacity = 0;
            CapsuleBorder.Visibility = Visibility.Collapsed;
        };

        CapsuleTextClip.BeginAnimation(WidthProperty, widthAnim);
        CapsuleBorder.BeginAnimation(OpacityProperty, opacityAnim);
    }

    private static string CombineToolTip(string headline, string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? headline : $"{headline}\n{detail}";

    private static string BuildPausedToolTip(SmartLockGuardStatus? status, DateTime nowUtc, string? detail)
    {
        string headline = "离席锁屏暂停中，外环为剩余倒计时";
        if (status?.PauseUntilUtc is null) return CombineToolTip(headline, detail);

        DateTime pauseUntilUtc = GuardIndicatorHealthPolicy.NormalizeUtc(status.PauseUntilUtc.Value);
        TimeSpan remaining = pauseUntilUtc - nowUtc;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        DateTime recoveryLocal = pauseUntilUtc.ToLocalTime();
        string recoveryFormat = recoveryLocal.Date == DateTime.Now.Date ? "HH:mm:ss" : "MM-dd HH:mm:ss";
        return CombineToolTip(
            $"离席锁屏暂停中，剩余 {Math.Max(0, (int)remaining.TotalMinutes):00}:{remaining.Seconds:00}，将于 {recoveryLocal.ToString(recoveryFormat)} 自动恢复",
            detail);
    }

    private void UpdatePauseProgress(SmartLockGuardStatus? status, DateTime nowUtc)
    {
        if (status?.PauseUntilUtc is null)
        {
            SetProgressArc(0);
            return;
        }

        DateTime untilUtc = GuardIndicatorHealthPolicy.NormalizeUtc(status.PauseUntilUtc.Value);
        DateTime startUtc;
        if (status.PauseStartedUtc is { } startedUtc)
        {
            startUtc = GuardIndicatorHealthPolicy.NormalizeUtc(startedUtc);
            _pauseObservedStartUtc = startUtc;
            _pauseObservedUntilUtc = untilUtc;
        }
        else
        {
            if (_pauseObservedStartUtc is null || _pauseObservedUntilUtc != untilUtc)
            {
                _pauseObservedStartUtc = nowUtc;
                _pauseObservedUntilUtc = untilUtc;
            }
            startUtc = _pauseObservedStartUtc.Value;
        }

        SetProgressArc(GuardIndicatorHealthPolicy.ComputePauseProgress(startUtc, untilUtc, nowUtc));
    }

    private void SetProgressArc(double fraction)
    {
        bool visible = fraction > 0.0005;
        ProgressArc.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ProgressArcUnderlay.Visibility = ProgressArc.Visibility;
        if (!visible) return;

        double angle = Math.Min(359.999, 360.0 * Math.Clamp(fraction, 0, 1));
        double radians = angle * Math.PI / 180.0;
        var startPoint = new Point(RingCenter, RingCenter - RingRadius);
        var endPoint = new Point(
            RingCenter + RingRadius * Math.Sin(radians),
            RingCenter - RingRadius * Math.Cos(radians));
        var figure = new PathFigure { StartPoint = startPoint, IsClosed = false };
        figure.Segments.Add(new ArcSegment(
            endPoint,
            new Size(RingRadius, RingRadius),
            0,
            angle > 180,
            SweepDirection.Clockwise,
            true));
        var geometry = new PathGeometry(new[] { figure });
        ProgressArc.Data = geometry;
        ProgressArcUnderlay.Data = geometry;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WindowProcedure);
        ApplyExtendedStyles(_visualState == SmartLockGuardVisualState.Failed, force: true);
        ScheduleReposition();
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => ScheduleReposition();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => ScheduleReposition();

    private void OnClosed(object? sender, EventArgs e)
    {
        _capsuleCollapseTimer.Stop();
        _capsuleCollapseTimer.Tick -= OnCapsuleCollapseTimerTick;
        _capsuleAnimationToken++;
        UpdateRingAnimations(GuardRingAnimationMode.Static);
        UpdateShieldFlipAnimation(false);
        CapsuleTextClip.BeginAnimation(WidthProperty, null);
        CapsuleBorder.BeginAnimation(OpacityProperty, null);

        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WindowProcedure);
            _hwndSource = null;
        }
    }

    private IntPtr WindowProcedure(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is WmDpiChanged or WmDisplayChange or WmSettingChange)
        {
            ScheduleReposition();
        }
        return IntPtr.Zero;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => ScheduleReposition();

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.WorkArea)) ScheduleReposition();
    }

    private void ScheduleReposition()
    {
        if (_repositionPending || !IsLoaded) return;
        _repositionPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _repositionPending = false;
            RepositionToWorkArea();
        });
    }

    private void RepositionToWorkArea()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || ActualWidth <= 0 || ActualHeight <= 0) return;

            IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToPrimary);
            var info = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return;

            uint dpi = GetDpiForWindow(hwnd);
            double scaleX = dpi > 0 ? dpi / 96.0 : VisualTreeHelper.GetDpi(this).DpiScaleX;
            double scaleY = dpi > 0 ? dpi / 96.0 : VisualTreeHelper.GetDpi(this).DpiScaleY;
            if (scaleX <= 0) scaleX = 1;
            if (scaleY <= 0) scaleY = 1;

            int width = (int)Math.Ceiling(ActualWidth * scaleX);
            int height = (int)Math.Ceiling(ActualHeight * scaleY);
            int marginX = (int)Math.Round(16 * scaleX);
            int marginY = (int)Math.Round(16 * scaleY);
            int x = info.Work.Right - width - marginX;
            int y = info.Work.Bottom - height - marginY;
            SetWindowPos(hwnd, new IntPtr(-1), x, y, 0, 0, SwpNoSize | SwpNoActivate);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("守护指示器工作区定位失败", ex);
        }
    }

    private void ApplyExtendedStyles(bool interactive, bool force = false)
    {
        if (!force && _lastAppliedInteractive == interactive) return;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt32();
            style |= WsExNoActivate | WsExToolWindow;
            style = interactive ? style & ~WsExTransparent : style | WsExTransparent;
            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style));
            IsHitTestVisible = true;
            _lastAppliedInteractive = interactive;
            _nativeStyleErrorLogged = false;
        }
        catch (Exception ex)
        {
            if (!_nativeStyleErrorLogged)
            {
                _nativeStyleErrorLogged = true;
                AppLogger.Warn("守护指示器 Win32 扩展样式设置失败", ex);
            }
            IsHitTestVisible = interactive;
        }
    }

    private void InteractiveArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_visualState != SmartLockGuardVisualState.Failed) return;
        e.Handled = true;
        try { RestartRequested?.Invoke(); }
        catch (Exception ex) { AppLogger.Error("守护指示器手动重启操作异常", ex); }
    }

    private void InteractiveArea_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_visualState != SmartLockGuardVisualState.Failed) return;
        e.Handled = true;
        try { ShowConfigRequested?.Invoke(); }
        catch (Exception ex) { AppLogger.Error("守护指示器打开详情操作异常", ex); }
    }

    private static Brush GetBrush(string color)
    {
        if (BrushCache.TryGetValue(color, out Brush? cached)) return cached;
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        BrushCache[color] = brush;
        return brush;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int CbSize;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newValue);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
