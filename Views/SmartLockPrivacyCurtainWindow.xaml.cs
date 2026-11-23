using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace RestoreDesktopIcons.Views;

/// <summary>
/// 单屏全屏隐私毛玻璃遮罩窗口：
/// - 基于 Win32 SetWindowPos 按物理像素精确铺满单块显示器，免疫混合 DPI 错位与留缝；
/// - 优先调用 Windows 10/11 原生 DWM Acrylic 毛玻璃叠加高不透明深色磨砂层，系统禁用透明效果时自动降级为高不透明纯磨砂层；
/// - 禁止外部 Alt+F4 关闭，附加 WS_EX_TOOLWINDOW 不占用 Alt+Tab 列表。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public partial class SmartLockPrivacyCurtainWindow : Window
{
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_DISABLED = 0;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
    private const int WM_DPICHANGED = 0x02E0;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    // AABBGGRR 格式：约 62% 不透明深板岩色 (#0F172A -> R=0F, G=17, B=2A)，搭配 WPF 磨砂叠加层实现高隐私毛玻璃
    private const uint AcrylicTintAbgr = 0x9E2A170F;

    private static readonly SolidColorBrush AcrylicOverlayBrush = CreateFrozenBrush(0xB8, 0x0F, 0x17, 0x2A);
    private static readonly SolidColorBrush SolidFallbackBrush = CreateFrozenBrush(0xF2, 0x0F, 0x17, 0x2A);
    private static readonly SolidColorBrush FadeTransitionBrush = CreateFrozenBrush(0xDC, 0x0F, 0x17, 0x2A);

    private readonly RectModel _physicalBounds;
    private readonly bool _isPrimary;
    private bool _allowProgrammaticClose;
    private bool _isClosingOrFading;
    private bool _requireOwnerVerification;
    private bool _isWakeInputPrompt;
    private HwndSource? _hwndSource;

    public event Action? ActionRequested;
    internal bool IsClosingOrFading => _isClosingOrFading;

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

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    public SmartLockPrivacyCurtainWindow(RectModel physicalBounds, bool isPrimary)
    {
        _physicalBounds = physicalBounds;
        _isPrimary = isPrimary;

        InitializeComponent();

        // 主屏遮罩接管焦点以吞掉核验期间非主人的键盘输入，副屏不抢夺焦点
        ShowActivated = isPrimary;
        PrimaryCard.Visibility = isPrimary ? Visibility.Visible : Visibility.Collapsed;
        SecondaryWatermark.Visibility = isPrimary ? Visibility.Collapsed : Visibility.Visible;

        // 预设初始近似坐标，HWND 就绪后立即通过 Win32 SetWindowPos + 所在屏实际 DPI 精准锁定物理边界与 WPF 逻辑尺寸
        Left = physicalBounds.Left;
        Top = physicalBounds.Top;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr rawHwnd = new WindowInteropHelper(this).Handle;
        if (rawHwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(rawHwnd);
        _hwndSource?.AddHook(WndProc);

        // 添加 WS_EX_TOOLWINDOW 隐藏 Alt+Tab 任务切换图标
        try
        {
            var hwnd = new HWND(rawHwnd);
            int exStyle = PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
            exStyle |= WS_EX_TOOLWINDOW;
            PInvoke.SetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, exStyle);
        }
        catch { }

        ApplyPhysicalBounds(showWindow: false);
        ApplyBackdropEffect(enableAcrylic: true);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // WPF 初次布局与 DPI 缩放后再次锁定精确物理像素边界
        ApplyPhysicalBounds(showWindow: true);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DPICHANGED && !_isClosingOrFading)
        {
            // 允许 WPF 完成 DPI 缩放后再把物理边框重新对齐到显示器精确像素，防止混合 DPI 下留缝
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () => ApplyPhysicalBounds(showWindow: true));
        }
        return IntPtr.Zero;
    }

    private void ApplyPhysicalBounds(bool showWindow)
    {
        if (_isClosingOrFading) return;

        try
        {
            IntPtr rawHwnd = new WindowInteropHelper(this).Handle;
            if (rawHwnd == IntPtr.Zero) return;

            var flags = SET_WINDOW_POS_FLAGS.SWP_NOOWNERZORDER;
            if (showWindow)
            {
                flags |= SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW;
            }
            if (!_isPrimary || !showWindow)
            {
                flags |= SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE;
            }

            // 1. 先按物理像素将 HWND 移动到目标显示器并设好精确尺寸，确保 GetDpi 返回该屏幕的真实 DPI
            PInvoke.SetWindowPos(
                new HWND(rawHwnd),
                new HWND((nint)(-1)), // HWND_TOPMOST
                _physicalBounds.Left,
                _physicalBounds.Top,
                _physicalBounds.Width,
                _physicalBounds.Height,
                flags);

            // 2. 按该屏幕真实 DPI 同步 WPF 逻辑 Left/Top/Width/Height，保证负坐标副屏与混合 DPI 下居中卡片/水印严格居中不偏移
            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0.1 ? dpi.DpiScaleY : 1.0;
            double targetDipL = _physicalBounds.Left / scaleX;
            double targetDipT = _physicalBounds.Top / scaleY;
            double targetDipW = Math.Max(100, _physicalBounds.Width / scaleX);
            double targetDipH = Math.Max(100, _physicalBounds.Height / scaleY);
            if (Math.Abs(Left - targetDipL) > 0.5 || double.IsNaN(Left)) Left = targetDipL;
            if (Math.Abs(Top - targetDipT) > 0.5 || double.IsNaN(Top)) Top = targetDipT;
            if (Math.Abs(Width - targetDipW) > 0.5 || double.IsNaN(Width)) Width = targetDipW;
            if (Math.Abs(Height - targetDipH) > 0.5 || double.IsNaN(Height)) Height = targetDipH;

            // 3. 再次以物理像素收口，消除 DIP 浮点取整可能产生的 1px 边缘细缝
            PInvoke.SetWindowPos(
                new HWND(rawHwnd),
                new HWND((nint)(-1)),
                _physicalBounds.Left,
                _physicalBounds.Top,
                _physicalBounds.Width,
                _physicalBounds.Height,
                flags);
        }
        catch { }
    }

    private void ApplyBackdropEffect(bool enableAcrylic)
    {
        try
        {
            IntPtr rawHwnd = new WindowInteropHelper(this).Handle;
            if (rawHwnd == IntPtr.Zero)
            {
                BackdropOverlay.Background = SolidFallbackBrush;
                return;
            }

            bool allowAcrylic = enableAcrylic &&
                                !SystemParameters.IsRemoteSession &&
                                (RenderCapability.Tier >> 16) >= 2 &&
                                IsSystemTransparencyEnabled();

            if (!allowAcrylic)
            {
                TrySetAccentPolicy(rawHwnd, ACCENT_DISABLED, 0);
                BackdropOverlay.Background = enableAcrylic ? SolidFallbackBrush : FadeTransitionBrush;
                return;
            }

            if (TrySetAccentPolicy(rawHwnd, ACCENT_ENABLE_ACRYLICBLURBEHIND, AcrylicTintAbgr))
            {
                BackdropOverlay.Background = AcrylicOverlayBrush;
            }
            else
            {
                BackdropOverlay.Background = SolidFallbackBrush;
            }
        }
        catch
        {
            BackdropOverlay.Background = SolidFallbackBrush;
        }
    }

    private static bool TrySetAccentPolicy(IntPtr hwnd, int accentState, uint gradientColor)
    {
        IntPtr accentPtr = IntPtr.Zero;
        try
        {
            var accent = new AccentPolicy
            {
                AccentState = accentState,
                AccentFlags = accentState == ACCENT_ENABLE_ACRYLICBLURBEHIND ? 2 : 0,
                GradientColor = gradientColor,
                AnimationId = 0
            };

            int size = Marshal.SizeOf<AccentPolicy>();
            accentPtr = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(accent, accentPtr, false);

            var data = new WindowCompositionAttributeData
            {
                Attribute = WCA_ACCENT_POLICY,
                Data = accentPtr,
                SizeOfData = size
            };

            return SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (accentPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(accentPtr);
            }
        }
    }

    private static bool IsSystemTransparencyEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            if (key?.GetValue("EnableTransparency") is int enabled)
            {
                return enabled != 0;
            }
        }
        catch { }
        return true;
    }

    /// <summary>
    /// 切换为自动静默核验中状态（极简胶囊，不显示多余按钮，验证通过即淡出）
    /// </summary>
    public void SetVerifyingMode(string title, string subtitle, string icon = "🛡️")
    {
        if (!_isPrimary || _isClosingOrFading) return;

        TxtPrimaryIcon.Text = icon;
        TxtPrimaryTitle.Text = title;
        TxtPrimarySubtitle.Text = subtitle;
        BtnAction.Visibility = Visibility.Collapsed;
        BtnAction.IsEnabled = false;
    }

    /// <summary>
    /// 切换为倒计时缓冲状态（显示倒计时与核验/取消按钮）
    /// </summary>
    public void SetCountdownMode(bool requireOwnerVerification, bool isWakeInputPrompt, int remainingSeconds, string? extraHint = null)
    {
        _requireOwnerVerification = requireOwnerVerification;
        _isWakeInputPrompt = isWakeInputPrompt;

        if (!_isPrimary || _isClosingOrFading) return;

        TxtPrimaryIcon.Text = requireOwnerVerification && isWakeInputPrompt ? "🛡️" : "🔒";
        BtnAction.Content = requireOwnerVerification
            ? (isWakeInputPrompt ? "立即核验主人" : "我是主人 (立即验主)")
            : "我在电脑前 (取消)";
        BtnAction.Visibility = Visibility.Visible;
        BtnAction.IsEnabled = true;

        UpdateCountdown(remainingSeconds, extraHint);
    }

    /// <summary>
    /// 刷新倒计时剩余秒数与副文提示
    /// </summary>
    public void UpdateCountdown(int remainingSeconds, string? extraHint = null)
    {
        if (!_isPrimary || _isClosingOrFading) return;

        BtnAction.Visibility = Visibility.Visible;
        BtnAction.IsEnabled = true;

        if (_requireOwnerVerification && _isWakeInputPrompt)
        {
            TxtPrimaryTitle.Text = $"请正对摄像头核验主人 ({remainingSeconds}s)";
            if (string.IsNullOrWhiteSpace(extraHint))
            {
                TxtPrimarySubtitle.Text = "未识别到主人正脸：正每秒自动核验中，请正对镜头即可瞬间恢复（超时自动锁屏）";
            }
        }
        else if (_requireOwnerVerification)
        {
            TxtPrimaryTitle.Text = $"检测到离席，即将自动锁屏 ({remainingSeconds}s)";
            if (string.IsNullOrWhiteSpace(extraHint))
            {
                TxtPrimarySubtitle.Text = "认主模式已开启：正每秒自动核验，面向镜头或点击按钮即可立即恢复";
            }
        }
        else
        {
            TxtPrimaryTitle.Text = $"检测到屏幕前无人，即将自动锁屏 ({remainingSeconds}s)";
            if (string.IsNullOrWhiteSpace(extraHint))
            {
                TxtPrimarySubtitle.Text = "正每秒自动检测回座，回到镜头前、动键鼠或点击下方按钮即可取消";
            }
        }

        if (!string.IsNullOrWhiteSpace(extraHint))
        {
            TxtPrimarySubtitle.Text = extraHint;
        }
    }

    /// <summary>
    /// 切换为“正在执行系统锁屏”保持态（隐藏按钮，保持高不透明遮罩直到 SessionLock 销毁）
    /// </summary>
    public void SetLockingMode(string title, string subtitle)
    {
        if (!_isPrimary || _isClosingOrFading) return;

        TxtPrimaryIcon.Text = "🔒";
        TxtPrimaryTitle.Text = title;
        TxtPrimarySubtitle.Text = subtitle;
        BtnAction.Visibility = Visibility.Collapsed;
        BtnAction.IsEnabled = false;
    }

    /// <summary>
    /// 平滑淡出并关闭遮罩（约 120ms，淡出开始即放行鼠标穿透避免阻塞主人继续办公）
    /// </summary>
    public void BeginFadeOutAndClose(int durationMs = 120)
    {
        if (_isClosingOrFading) return;
        _isClosingOrFading = true;
        IsHitTestVisible = false;

        try
        {
            // 先切回纯半透明磨砂再做 Opacity 淡出，避免 DWM Acrylic 层不随 Window.Opacity 同步淡出导致闪跳
            ApplyBackdropEffect(enableAcrylic: false);

            var anim = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(Math.Max(60, durationMs)))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            anim.Completed += (_, _) => ForceClose();
            BeginAnimation(OpacityProperty, anim);
        }
        catch
        {
            ForceClose();
        }
    }

    /// <summary>
    /// 程序化立即关闭遮罩
    /// </summary>
    public void ForceClose()
    {
        if (_allowProgrammaticClose) return;
        _allowProgrammaticClose = true;
        _isClosingOrFading = true;

        try
        {
            BeginAnimation(OpacityProperty, null);

            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WndProc);
                _hwndSource = null;
            }

            IntPtr rawHwnd = new WindowInteropHelper(this).Handle;
            if (rawHwnd != IntPtr.Zero)
            {
                TrySetAccentPolicy(rawHwnd, ACCENT_DISABLED, 0);
            }
        }
        catch { }

        try
        {
            Close();
        }
        catch { }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowProgrammaticClose)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        // 吞掉遮罩展示期间的快捷键与按键，防 Alt+F4 / Esc 或盲敲底层应用
        e.Handled = true;
        base.OnPreviewKeyDown(e);
    }

    private void BtnAction_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosingOrFading) return;
        ActionRequested?.Invoke();
    }
}
