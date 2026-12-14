using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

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
    private const int WcaAccentPolicy = 19;
    private const int AccentDisabled = 0;
    private const int AccentEnableAcrylicBlurBehind = 4;
    private const uint AcrylicTintAbgr = 0xB02D1B12;

    private static readonly Brush GreenBrush = CreateBrush("#34D399");
    private static readonly Brush GreenBackgroundBrush = CreateBrush("#2634D399");
    private static readonly Brush YellowBrush = CreateBrush("#FBBF24");
    private static readonly Brush YellowBackgroundBrush = CreateBrush("#26F59E0B");
    private static readonly Brush OrangeBrush = CreateBrush("#FB923C");
    private static readonly Brush OrangeBackgroundBrush = CreateBrush("#26F97316");
    private static readonly Brush RedBrush = CreateBrush("#FB7185");
    private static readonly Brush RedBackgroundBrush = CreateBrush("#33F43F5E");
    private static readonly Brush GrayBrush = CreateBrush("#94A3B8");
    private static readonly Brush GrayBackgroundBrush = CreateBrush("#2694A3B8");

    private HwndSource? _hwndSource;
    private SmartLockGuardVisualState _visualState = SmartLockGuardVisualState.Starting;
    private bool _repositionPending;
    private bool _nativeStyleErrorLogged;

    public event Action? RestartRequested;
    public event Action? ShowConfigRequested;

    public bool AllowClose { get; set; }

    public GuardIndicatorWindow()
    {
        InitializeComponent();
        Rect workArea = SystemParameters.WorkArea;
        Left = Math.Max(workArea.Left, workArea.Right - 280);
        Top = Math.Max(workArea.Top, workArea.Bottom - 100);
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

        _visualState = state;
        ActionsPanel.Visibility = state == SmartLockGuardVisualState.Failed ? Visibility.Visible : Visibility.Collapsed;
        RestartButton.IsEnabled = state == SmartLockGuardVisualState.Failed;
        ConfigButton.IsEnabled = state == SmartLockGuardVisualState.Failed;

        switch (state)
        {
            case SmartLockGuardVisualState.Guarding:
                ApplyVisual("🛡", "隐私守护中", detail ?? "心跳、主循环与保护自检均正常", GreenBrush, GreenBackgroundBrush);
                break;
            case SmartLockGuardVisualState.Paused:
                ApplyPausedVisual(status, nowUtc, detail);
                break;
            case SmartLockGuardVisualState.Starting:
                ApplyVisual("…", "守护自检中", detail ?? "正在等待首次健康快照", OrangeBrush, OrangeBackgroundBrush);
                break;
            case SmartLockGuardVisualState.Recovering:
                ApplyVisual("↻", "守护恢复中", detail ?? "正在恢复核心并等待自检", OrangeBrush, OrangeBackgroundBrush);
                break;
            case SmartLockGuardVisualState.Degraded:
                ApplyVisual("⚠", "保护退化", status?.DegradedReason ?? detail ?? "保护能力不完整", OrangeBrush, OrangeBackgroundBrush);
                break;
            case SmartLockGuardVisualState.Failed:
                ApplyVisual("✕", "保护失效", detail ?? "核心失联且自动恢复失败", RedBrush, RedBackgroundBrush);
                break;
            default:
                ApplyVisual("?", "状态未知", detail ?? "状态数据已过期，无法确认核心状态", GrayBrush, GrayBackgroundBrush);
                break;
        }

        ApplyExtendedStyles(state == SmartLockGuardVisualState.Failed);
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

    private void ApplyVisual(string icon, string text, string detail, Brush accent, Brush iconBackground)
    {
        StatusIcon.Text = icon;
        StatusIcon.Foreground = accent;
        StatusText.Text = text;
        StatusDetail.Text = detail;
        StatusDetail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        IconBorder.Background = iconBackground;
        CapsuleBorder.BorderBrush = accent;
        CapsuleBorder.ToolTip = detail;
    }

    private void ApplyPausedVisual(SmartLockGuardStatus? status, DateTime nowUtc, string? detail)
    {
        if (status?.PauseUntilUtc is null)
        {
            ApplyVisual("Ⅱ", "已暂停", detail ?? "暂停截止时刻暂不可用", YellowBrush, YellowBackgroundBrush);
            return;
        }

        DateTime pauseUntilUtc = status.PauseUntilUtc.Value.Kind == DateTimeKind.Local
            ? status.PauseUntilUtc.Value.ToUniversalTime()
            : DateTime.SpecifyKind(status.PauseUntilUtc.Value, DateTimeKind.Utc);
        TimeSpan remaining = pauseUntilUtc - nowUtc;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        string countdown = $"{Math.Max(0, (int)remaining.TotalMinutes):00}:{remaining.Seconds:00}";
        DateTime recoveryLocal = pauseUntilUtc.ToLocalTime();
        string recoveryFormat = recoveryLocal.Date == DateTime.Now.Date ? "HH:mm:ss" : "MM-dd HH:mm:ss";
        ApplyVisual(
            "Ⅱ",
            $"已暂停 {countdown}",
            detail ?? $"将于 {recoveryLocal.ToString(recoveryFormat)} 自动恢复",
            YellowBrush,
            YellowBackgroundBrush);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WindowProcedure);
        ApplyExtendedStyles(_visualState == SmartLockGuardVisualState.Failed);
        ApplyAcrylic(false);
        ScheduleReposition();
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => ScheduleReposition();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => ScheduleReposition();

    private void OnClosed(object? sender, EventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WindowProcedure);
            _hwndSource = null;
        }
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) ApplyAcrylic(false);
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

    private void ApplyExtendedStyles(bool interactive)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt32();
            style |= WsExNoActivate | WsExToolWindow;
            style = interactive ? style & ~WsExTransparent : style | WsExTransparent;
            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style));
            IsHitTestVisible = true;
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

    private void ApplyAcrylic(bool enabled)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        IntPtr accentPointer = IntPtr.Zero;
        try
        {
            var accent = new AccentPolicy
            {
                AccentState = enabled ? AccentEnableAcrylicBlurBehind : AccentDisabled,
                AccentFlags = enabled ? 2 : 0,
                GradientColor = enabled ? AcrylicTintAbgr : 0,
                AnimationId = 0
            };
            int size = Marshal.SizeOf<AccentPolicy>();
            accentPointer = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(accent, accentPointer, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WcaAccentPolicy,
                Data = accentPointer,
                SizeOfData = size
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"守护指示器玻璃效果不可用，保留半透明降级背景: {ex.Message}");
        }
        finally
        {
            if (accentPointer != IntPtr.Zero) Marshal.FreeHGlobal(accentPointer);
        }
    }

    private void RestartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_visualState != SmartLockGuardVisualState.Failed) return;
        try { RestartRequested?.Invoke(); }
        catch (Exception ex) { AppLogger.Error("守护指示器手动重启操作异常", ex); }
    }

    private void ConfigButton_Click(object sender, RoutedEventArgs e)
    {
        if (_visualState != SmartLockGuardVisualState.Failed) return;
        try { ShowConfigRequested?.Invoke(); }
        catch (Exception ex) { AppLogger.Error("守护指示器打开详情操作异常", ex); }
    }

    private static Brush CreateBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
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

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);
}