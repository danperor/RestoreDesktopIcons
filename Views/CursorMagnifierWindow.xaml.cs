using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RestoreDesktopIcons.Services;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;
using DrawPoint = System.Drawing.Point;
using WpfPixelFormats = System.Windows.Media.PixelFormats;

namespace RestoreDesktopIcons.Views;

/// <summary>
/// 晃动鼠标放大定位透明穿透浮层窗口：
/// - 运行在独立 AboveNormal STA 线程，固定 260×260 DIP 逻辑尺寸，绝不每帧改变窗口尺寸；
/// - 预烘焙超采样精灵位图（含原始 DropShadowEffect），动画期间零实时高斯模糊 Shader 重绘、零矢量重光栅；
/// - CompositionTarget.Rendering 按 RenderingTime 去重；Holding 稳态跳过冗余变换上传，跟踪帧使用 SWP_NOZORDER 减少 DWM 负担；
/// - 按 HMONITOR + TTL 缓存 DPI，并在 WM_DPICHANGED 时即时失效刷新，兼容混合 DPI 跨屏无缝切换。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public partial class CursorMagnifierWindow : Window
{
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const int WmDpiChanged = 0x02E0;
    private const int IdcArrow = 32512;
    private const int IdcIBeam = 32513;
    private const int IdcHand = 32649;
    private const int IdcAppStarting = 32650;
    private const long DpiCacheTtlMs = 2000;
    private const long TopmostEnsureIntervalMs = 500;

    private static readonly Rect ArrowBoundsDip = new(-8, -8, 30, 36);
    private static readonly Rect AppStartingBoundsDip = new(-8, -8, 38, 42);
    private static readonly Rect HandBoundsDip = new(-15, -8, 34, 38);
    private static readonly Rect IBeamBoundsDip = new(-19, -19, 38, 38);

    private static readonly HWND HwndTopmost = new((nint)(-1));
    private static readonly IntPtr StandardArrowHandle = LoadSystemCursorHandle(IdcArrow);
    private static readonly IntPtr StandardAppStartingHandle = LoadSystemCursorHandle(IdcAppStarting);
    private static readonly IntPtr StandardHandHandle = LoadSystemCursorHandle(IdcHand);
    private static readonly IntPtr StandardIBeamHandle = LoadSystemCursorHandle(IdcIBeam);

    private readonly record struct BakedSprite(BitmapSource Bitmap, Rect BoundsDip);

    private enum StandardSpriteKind
    {
        Arrow = 0,
        AppStarting = 1,
        Hand = 2,
        IBeam = 3
    }

    private readonly Dictionary<StandardSpriteKind, BakedSprite> _bakedSprites = new(4);
    private Effect? _originalCustomCursorEffect;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _isRenderingSubscribed;
    private bool _allowClose;
    private bool _repositionPending;
    private bool _layoutWarmed;
    private IntPtr _lastCursorHandle;
    private double _targetScaleHint = CursorMagnifierAnimator.DefaultScale;
    private double _bakedScaleFactor;
    private double _lastAppliedScale = double.NaN;
    private double _lastAppliedOpacity = double.NaN;
    private int _lastWinPhysX = int.MinValue;
    private int _lastWinPhysY = int.MinValue;
    private long _lastTopmostEnsureMs = long.MinValue;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private HMONITOR _cachedMonitor;
    private double _cachedMonScaleX = 1.0;
    private double _cachedMonScaleY = 1.0;
    private double _cachedWinDpiScale = 1.0;
    private long _lastDpiRefreshMs = long.MinValue;
    private double _lastCursorDpiScaleX = 1.0;
    private double _lastCursorDpiScaleY = 1.0;
    private Action<long>? _renderTickCallback;

    public bool IsRenderingSubscribed => _isRenderingSubscribed;

    public CursorMagnifierWindow()
    {
        InitializeComponent();
        _originalCustomCursorEffect = CustomCursorImage.Effect;
        SourceInitialized += OnSourceInitialized;
        Closed += OnClosed;
    }

    /// <summary>
    /// 预先创建 HWND 并应用穿透无激活样式，确保首次唤起定位时窗口句柄与样式已就绪。
    /// </summary>
    public void EnsureInitialized()
    {
        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = new WindowInteropHelper(this).EnsureHandle();
        }
    }

    /// <summary>
    /// 更新用户设定目标倍数（用于按 1:1 物理清晰度预烘焙超采样精灵位图）。
    /// </summary>
    public void SetTargetScaleHint(double targetScale)
    {
        double clamped = CursorMagnifierAnimator.ClampScale(targetScale);
        if (Math.Abs(_targetScaleHint - clamped) < 0.05)
            return;

        _targetScaleHint = clamped;
        InvalidateBakedSprites();
    }

    /// <summary>
    /// 预先完成离屏布局与 4 种标准光标精灵烘焙（隐藏态 0% 持续占用，彻底消除首次晃动冷启动卡顿）。
    /// </summary>
    public void PrewarmSprites()
    {
        EnsureLayoutWarmed();
        double bakeScale = ComputeDesiredBakeScale();
        EnsureSpritesBakedForScale(bakeScale);

        // 默认预装高清箭头精灵，首帧直接显示无需等待烘焙
        if (TryGetOrBakeStandardSprite(StandardSpriteKind.Arrow, out BakedSprite sprite))
        {
            ApplyBakedSprite(sprite);
            _lastCursorHandle = StandardArrowHandle;
        }
    }

    /// <summary>
    /// 开始呈现并按显示器刷新率订阅 CompositionTarget.Rendering。
    /// </summary>
    public void BeginSession(Action<long> onRenderTick, double initialScale, double initialOpacity, IntPtr currentHCursor)
    {
        EnsureInitialized();
        _renderTickCallback = onRenderTick;
        _lastRenderingTime = TimeSpan.MinValue;
        _lastWinPhysX = int.MinValue;
        _lastWinPhysY = int.MinValue;
        _lastAppliedScale = double.NaN;
        _lastAppliedOpacity = double.NaN;

        long nowMs = CursorShakeClock.GetNowMs();
        RefreshCursorAppearance(currentHCursor, force: _lastCursorHandle == IntPtr.Zero || currentHCursor != _lastCursorHandle);
        ApplyTransform(initialScale, initialOpacity);
        RepositionToCurrentCursor(nowMs, forceTopmost: true);

        if (!IsVisible)
        {
            Show();
            // Show 后再次对齐一次顶层位置，防止 DWM 首次映射偏移
            RepositionToCurrentCursor(nowMs, forceTopmost: true);
        }

        SubscribeRendering();
    }

    /// <summary>
    /// 更新单帧缩放、透明度、光标外观与物理定位（兼容旧签名）。
    /// </summary>
    public void UpdateFrame(double scale, double opacity, IntPtr currentHCursor) =>
        UpdateFrame(scale, opacity, currentHCursor, CursorShakeClock.GetNowMs());

    /// <summary>
    /// 更新单帧缩放、透明度、光标外观与物理定位（跳过稳态冗余位图上传与 Z 序重排）。
    /// </summary>
    public void UpdateFrame(double scale, double opacity, IntPtr currentHCursor, long nowMs)
    {
        if (currentHCursor != IntPtr.Zero && currentHCursor != _lastCursorHandle)
        {
            RefreshCursorAppearance(currentHCursor, force: false);
        }

        ApplyTransform(scale, opacity);
        bool forceTopmost = _lastTopmostEnsureMs == long.MinValue || nowMs - _lastTopmostEnsureMs >= TopmostEnsureIntervalMs;
        RepositionToCurrentCursor(nowMs, forceTopmost);
    }

    /// <summary>
    /// 结束会话：立即退订 CompositionTarget.Rendering 并隐藏窗口（0 占用）。
    /// </summary>
    public void EndSession()
    {
        UnsubscribeRendering();
        _renderTickCallback = null;
        _lastRenderingTime = TimeSpan.MinValue;
        _lastWinPhysX = int.MinValue;
        _lastWinPhysY = int.MinValue;
        ApplyTransform(1.0, 0.0);

        if (IsVisible)
        {
            Hide();
        }
    }

    /// <summary>
    /// 允许窗口销毁并彻底释放资源。
    /// </summary>
    public void ForceClose()
    {
        if (_allowClose)
            return;

        _allowClose = true;
        EndSession();

        try
        {
            Close();
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[CursorShake] 关闭光标放大浮层异常: {ex.Message}");
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            EndSession();
            return;
        }
        base.OnClosing(e);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == IntPtr.Zero)
            return;

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        ApplyExtendedStyles();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        UnsubscribeRendering();
        _renderTickCallback = null;
        _bakedSprites.Clear();
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
        _hwnd = IntPtr.Zero;
    }

    private void ApplyExtendedStyles()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        try
        {
            var hwnd = new HWND(_hwnd);
            nint exStyle = PInvoke.GetWindowLongPtr(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
            long updated = exStyle | WsExTransparent | WsExToolWindow | WsExNoActivate;
            PInvoke.SetWindowLongPtr(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, new IntPtr(updated));
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[CursorShake] 设置透明穿透扩展样式失败", ex);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDpiChanged && !_repositionPending)
        {
            _lastDpiRefreshMs = long.MinValue;
            IntPtr prevCursor = _lastCursorHandle;
            InvalidateBakedSprites();

            if (IsVisible)
            {
                _repositionPending = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                {
                    _repositionPending = false;
                    if (IsVisible)
                    {
                        RepositionToCurrentCursor(CursorShakeClock.GetNowMs(), forceTopmost: true);
                        RefreshCursorAppearance(prevCursor, force: true);
                    }
                });
            }
        }
        return IntPtr.Zero;
    }

    private void SubscribeRendering()
    {
        if (_isRenderingSubscribed)
            return;

        CompositionTarget.Rendering += OnCompositionRendering;
        _isRenderingSubscribed = true;
    }

    private void UnsubscribeRendering()
    {
        if (!_isRenderingSubscribed)
            return;

        CompositionTarget.Rendering -= OnCompositionRendering;
        _isRenderingSubscribed = false;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        // WPF 在同帧发生额外布局/重绘时会重复触发 Rendering，按 RenderingTime 去重保证每刷新周期严格步进一次
        if (e is RenderingEventArgs rea)
        {
            if (rea.RenderingTime == _lastRenderingTime)
                return;
            _lastRenderingTime = rea.RenderingTime;
        }

        _renderTickCallback?.Invoke(CursorShakeClock.GetNowMs());
    }

    private void ApplyTransform(double scale, double opacity)
    {
        double safeScale = Math.Clamp(double.IsFinite(scale) ? scale : 1.0, 1.0, CursorMagnifierAnimator.MaxScale + 0.5);
        double safeOpacity = Math.Clamp(double.IsFinite(opacity) ? opacity : 0.0, 0.0, 1.0);

        // Holding 稳态下缩放与透明度未变时跳过属性赋值，避免 WPF 重复上传 390×390 分层位图
        if (!double.IsNaN(_lastAppliedScale) &&
            Math.Abs(safeScale - _lastAppliedScale) < 0.0005 &&
            Math.Abs(safeOpacity - _lastAppliedOpacity) < 0.001)
        {
            return;
        }

        _lastAppliedScale = safeScale;
        _lastAppliedOpacity = safeOpacity;
        CursorScaleTransform.ScaleX = safeScale;
        CursorScaleTransform.ScaleY = safeScale;
        CursorAnchor.Opacity = safeOpacity;
    }

    private void RepositionToCurrentCursor(long nowMs, bool forceTopmost)
    {
        if (_hwnd == IntPtr.Zero)
            return;

        if (!PInvoke.GetCursorPos(out DrawPoint cursorPt))
            return;

        var (scaleX, scaleY) = GetAnchorDpiScale(cursorPt.X, cursorPt.Y, nowMs);
        var (winPhysX, winPhysY) = CursorMagnifierGeometry.ComputeWindowTopLeftPhysical(
            cursorPt.X,
            cursorPt.Y,
            scaleX,
            scaleY);

        if (!forceTopmost && winPhysX == _lastWinPhysX && winPhysY == _lastWinPhysY)
            return;

        _lastWinPhysX = winPhysX;
        _lastWinPhysY = winPhysY;

        SET_WINDOW_POS_FLAGS flags =
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_NOOWNERZORDER;

        if (forceTopmost)
        {
            _lastTopmostEnsureMs = nowMs;
            PInvoke.SetWindowPos(new HWND(_hwnd), HwndTopmost, winPhysX, winPhysY, 0, 0, flags);
        }
        else
        {
            flags |= SET_WINDOW_POS_FLAGS.SWP_NOZORDER;
            PInvoke.SetWindowPos(new HWND(_hwnd), HWND.Null, winPhysX, winPhysY, 0, 0, flags);
        }
    }

    private (double ScaleX, double ScaleY) GetAnchorDpiScale(int cursorPhysX, int cursorPhysY, long nowMs)
    {
        var (monScaleX, monScaleY, winScale) = GetCachedDpiScales(cursorPhysX, cursorPhysY, nowMs);
        _lastCursorDpiScaleX = monScaleX;
        _lastCursorDpiScaleY = monScaleY;

        // 若窗口正跨过混合 DPI 接缝导致 HWND 实际渲染 DPI 尚未切换，以窗口实际 DPI 计算锚点像素偏移
        if (Math.Abs(winScale - monScaleX) > 0.001 || Math.Abs(winScale - monScaleY) > 0.001)
        {
            return (winScale, winScale);
        }

        return (monScaleX, monScaleY);
    }

    private (double MonScaleX, double MonScaleY, double WinScale) GetCachedDpiScales(int cursorPhysX, int cursorPhysY, long nowMs)
    {
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(8, 1))
            {
                HMONITOR hMonitor = PInvoke.MonitorFromPoint(
                    new DrawPoint(cursorPhysX, cursorPhysY),
                    MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);

                bool ttlExpired = _lastDpiRefreshMs == long.MinValue || nowMs - _lastDpiRefreshMs >= DpiCacheTtlMs;
                if (!hMonitor.IsNull && (hMonitor != _cachedMonitor || ttlExpired))
                {
                    _cachedMonitor = hMonitor;
                    _lastDpiRefreshMs = nowMs;

                    if (PInvoke.GetDpiForMonitor(hMonitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY).Succeeded &&
                        dpiX > 0 && dpiY > 0)
                    {
                        _cachedMonScaleX = dpiX / 96.0;
                        _cachedMonScaleY = dpiY / 96.0;
                    }
                    else
                    {
                        DpiScale wpfDpi = VisualTreeHelper.GetDpi(this);
                        _cachedMonScaleX = wpfDpi.DpiScaleX > 0.1 ? wpfDpi.DpiScaleX : 1.0;
                        _cachedMonScaleY = wpfDpi.DpiScaleY > 0.1 ? wpfDpi.DpiScaleY : 1.0;
                    }

                    if (_hwnd != IntPtr.Zero && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
                    {
                        uint winDpi = PInvoke.GetDpiForWindow(new HWND(_hwnd));
                        _cachedWinDpiScale = winDpi > 0 ? winDpi / 96.0 : _cachedMonScaleX;
                    }
                    else
                    {
                        _cachedWinDpiScale = _cachedMonScaleX;
                    }
                }
            }
        }
        catch { }

        return (_cachedMonScaleX, _cachedMonScaleY, _cachedWinDpiScale);
    }

    private void RefreshCursorAppearance(IntPtr hCursor, bool force)
    {
        if (!force && hCursor == _lastCursorHandle)
            return;

        _lastCursorHandle = hCursor;

        if (hCursor == IntPtr.Zero || hCursor == StandardArrowHandle)
        {
            if (TryGetOrBakeStandardSprite(StandardSpriteKind.Arrow, out BakedSprite sprite))
            {
                ApplyBakedSprite(sprite);
            }
            else
            {
                ShowVectorLayer(ArrowCursorLayer);
                AppStartingBadge.Visibility = Visibility.Collapsed;
            }
            return;
        }

        if (hCursor == StandardAppStartingHandle)
        {
            if (TryGetOrBakeStandardSprite(StandardSpriteKind.AppStarting, out BakedSprite sprite))
            {
                ApplyBakedSprite(sprite);
            }
            else
            {
                ShowVectorLayer(ArrowCursorLayer);
                AppStartingBadge.Visibility = Visibility.Visible;
            }
            return;
        }

        if (hCursor == StandardHandHandle)
        {
            if (TryGetOrBakeStandardSprite(StandardSpriteKind.Hand, out BakedSprite sprite))
            {
                ApplyBakedSprite(sprite);
            }
            else
            {
                ShowVectorLayer(HandCursorLayer);
            }
            return;
        }

        if (hCursor == StandardIBeamHandle)
        {
            if (TryGetOrBakeStandardSprite(StandardSpriteKind.IBeam, out BakedSprite sprite))
            {
                ApplyBakedSprite(sprite);
            }
            else
            {
                ShowVectorLayer(IBeamCursorLayer);
            }
            return;
        }

        // 异形/自定义光标：通过 GetIconInfo 读取真实 Hotspot 并渲染为 BitmapSource
        if (TryCaptureCustomCursor(hCursor, _lastCursorDpiScaleX, _lastCursorDpiScaleY, out BitmapSource? bitmap, out int hotspotX, out int hotspotY) &&
            bitmap != null)
        {
            double dipX = _lastCursorDpiScaleX > 0.1 ? _lastCursorDpiScaleX : 1.0;
            double dipY = _lastCursorDpiScaleY > 0.1 ? _lastCursorDpiScaleY : 1.0;

            CustomCursorImage.Effect = _originalCustomCursorEffect;
            RenderOptions.SetBitmapScalingMode(CustomCursorImage, BitmapScalingMode.Linear);
            CustomCursorImage.Source = bitmap;
            CustomCursorImage.Width = bitmap.PixelWidth / dipX;
            CustomCursorImage.Height = bitmap.PixelHeight / dipY;
            Canvas.SetLeft(CustomCursorImage, -hotspotX / dipX);
            Canvas.SetTop(CustomCursorImage, -hotspotY / dipY);
            ShowVectorLayer(CustomCursorImage);
            return;
        }

        // 降级回标准高清箭头，确保永远不会显示空白
        if (TryGetOrBakeStandardSprite(StandardSpriteKind.Arrow, out BakedSprite fallback))
        {
            ApplyBakedSprite(fallback);
        }
        else
        {
            ShowVectorLayer(ArrowCursorLayer);
            AppStartingBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyBakedSprite(BakedSprite sprite)
    {
        // 阴影已按目标倍率超采样烘焙进位图，运行期清除实时 Effect 并使用线性采样，彻底杜绝每帧高斯模糊重绘
        CustomCursorImage.Effect = null;
        RenderOptions.SetBitmapScalingMode(CustomCursorImage, BitmapScalingMode.Linear);
        CustomCursorImage.Source = sprite.Bitmap;
        CustomCursorImage.Width = sprite.BoundsDip.Width;
        CustomCursorImage.Height = sprite.BoundsDip.Height;
        Canvas.SetLeft(CustomCursorImage, sprite.BoundsDip.X);
        Canvas.SetTop(CustomCursorImage, sprite.BoundsDip.Y);
        ShowVectorLayer(CustomCursorImage);
    }

    private void InvalidateBakedSprites()
    {
        _bakedSprites.Clear();
        _bakedScaleFactor = 0.0;
        _lastCursorHandle = IntPtr.Zero;
    }

    private double ComputeDesiredBakeScale()
    {
        double dpi = 1.0;
        if (PInvoke.GetCursorPos(out DrawPoint pt))
        {
            var (monX, monY, _) = GetCachedDpiScales(pt.X, pt.Y, CursorShakeClock.GetNowMs());
            dpi = Math.Max(monX, monY);
        }
        else
        {
            dpi = Math.Max(_cachedMonScaleX, _cachedMonScaleY);
        }

        dpi = Math.Clamp(double.IsFinite(dpi) ? dpi : 1.0, 1.0, 3.0);
        return Math.Clamp(_targetScaleHint * dpi, 3.0, 8.0);
    }

    private void EnsureSpritesBakedForScale(double desiredBakeScale)
    {
        if (Math.Abs(_bakedScaleFactor - desiredBakeScale) > 0.25)
        {
            InvalidateBakedSprites();
            _bakedScaleFactor = desiredBakeScale;
        }

        TryGetOrBakeStandardSprite(StandardSpriteKind.Arrow, out _);
        TryGetOrBakeStandardSprite(StandardSpriteKind.AppStarting, out _);
        TryGetOrBakeStandardSprite(StandardSpriteKind.Hand, out _);
        TryGetOrBakeStandardSprite(StandardSpriteKind.IBeam, out _);
    }

    private void EnsureLayoutWarmed()
    {
        if (_layoutWarmed)
            return;

        _layoutWarmed = true;
        var size = new System.Windows.Size(CursorMagnifierGeometry.WindowDipSize, CursorMagnifierGeometry.WindowDipSize);
        RootCanvas.Measure(size);
        RootCanvas.Arrange(new Rect(size));
        RootCanvas.UpdateLayout();
    }

    private bool TryGetOrBakeStandardSprite(StandardSpriteKind kind, out BakedSprite sprite)
    {
        double desiredScale = ComputeDesiredBakeScale();
        if (Math.Abs(_bakedScaleFactor - desiredScale) > 0.25)
        {
            InvalidateBakedSprites();
            _bakedScaleFactor = desiredScale;
        }

        if (_bakedSprites.TryGetValue(kind, out sprite))
            return true;

        EnsureLayoutWarmed();

        Canvas layer;
        Rect boundsDip;
        bool showBadge = false;

        switch (kind)
        {
            case StandardSpriteKind.Arrow:
                layer = ArrowCursorLayer;
                boundsDip = ArrowBoundsDip;
                showBadge = false;
                break;
            case StandardSpriteKind.AppStarting:
                layer = ArrowCursorLayer;
                boundsDip = AppStartingBoundsDip;
                showBadge = true;
                break;
            case StandardSpriteKind.Hand:
                layer = HandCursorLayer;
                boundsDip = HandBoundsDip;
                break;
            case StandardSpriteKind.IBeam:
                layer = IBeamCursorLayer;
                boundsDip = IBeamBoundsDip;
                break;
            default:
                sprite = default;
                return false;
        }

        BitmapSource? bitmap = BakeLayerToBitmap(layer, boundsDip, _bakedScaleFactor, showBadge);
        if (bitmap == null)
        {
            sprite = default;
            return false;
        }

        sprite = new BakedSprite(bitmap, boundsDip);
        _bakedSprites[kind] = sprite;
        return true;
    }

    private BitmapSource? BakeLayerToBitmap(Canvas layer, Rect boundsDip, double bakeScale, bool showAppStartingBadge)
    {
        Visibility prevLayerVis = layer.Visibility;
        Visibility prevBadgeVis = AppStartingBadge.Visibility;
        try
        {
            layer.Visibility = Visibility.Visible;
            if (ReferenceEquals(layer, ArrowCursorLayer))
            {
                AppStartingBadge.Visibility = showAppStartingBadge ? Visibility.Visible : Visibility.Collapsed;
            }
            RootCanvas.UpdateLayout();

            int pxW = Math.Clamp((int)Math.Ceiling(boundsDip.Width * bakeScale), 16, 512);
            int pxH = Math.Clamp((int)Math.Ceiling(boundsDip.Height * bakeScale), 16, 512);

            var brush = new VisualBrush(layer)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = boundsDip,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, pxW, pxH),
                Stretch = Stretch.Fill,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top
            };

            var dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
            {
                dc.DrawRectangle(brush, null, new Rect(0, 0, pxW, pxH));
            }

            var rtb = new RenderTargetBitmap(pxW, pxH, 96, 96, WpfPixelFormats.Pbgra32);
            rtb.Render(dv);
            if (!HasAnyVisiblePixel(rtb))
                return null;

            rtb.Freeze();
            return rtb;
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[CursorShake] 预烘焙超采样光标精灵失败，将回退矢量渲染: {ex.Message}");
            return null;
        }
        finally
        {
            layer.Visibility = prevLayerVis;
            if (ReferenceEquals(layer, ArrowCursorLayer))
            {
                AppStartingBadge.Visibility = prevBadgeVis;
            }
        }
    }

    private static bool HasAnyVisiblePixel(BitmapSource bitmap)
    {
        int w = bitmap.PixelWidth;
        int h = bitmap.PixelHeight;
        int stride = w * 4;
        byte[] buffer = new byte[stride * h];
        bitmap.CopyPixels(buffer, stride, 0);
        for (int i = 3; i < buffer.Length; i += 4)
        {
            if (buffer[i] > 8)
                return true;
        }
        return false;
    }

    private void ShowVectorLayer(UIElement active)
    {
        ArrowCursorLayer.Visibility = ReferenceEquals(active, ArrowCursorLayer) ? Visibility.Visible : Visibility.Collapsed;
        HandCursorLayer.Visibility = ReferenceEquals(active, HandCursorLayer) ? Visibility.Visible : Visibility.Collapsed;
        IBeamCursorLayer.Visibility = ReferenceEquals(active, IBeamCursorLayer) ? Visibility.Visible : Visibility.Collapsed;
        CustomCursorImage.Visibility = ReferenceEquals(active, CustomCursorImage) ? Visibility.Visible : Visibility.Collapsed;
    }

    private static unsafe bool TryCaptureCustomCursor(
        IntPtr rawHCursor,
        double dpiScaleX,
        double dpiScaleY,
        out BitmapSource? bitmap,
        out int hotspotX,
        out int hotspotY)
    {
        bitmap = null;
        hotspotX = 0;
        hotspotY = 0;

        if (rawHCursor == IntPtr.Zero)
            return false;

        ICONINFO iconInfo = default;
        if (!PInvoke.GetIconInfo(new HICON(rawHCursor), &iconInfo))
            return false;

        try
        {
            hotspotX = (int)iconInfo.xHotspot;
            hotspotY = (int)iconInfo.yHotspot;

            int width = 0;
            int height = 0;
            if (!iconInfo.hbmColor.IsNull)
            {
                BITMAP bmColor = default;
                if (PInvoke.GetObject(iconInfo.hbmColor, sizeof(BITMAP), &bmColor) > 0)
                {
                    width = bmColor.bmWidth;
                    height = Math.Abs(bmColor.bmHeight);
                }
            }
            else if (!iconInfo.hbmMask.IsNull)
            {
                BITMAP bmMask = default;
                if (PInvoke.GetObject(iconInfo.hbmMask, sizeof(BITMAP), &bmMask) > 0)
                {
                    width = bmMask.bmWidth;
                    height = Math.Abs(bmMask.bmHeight) / 2;
                }
            }

            if (width <= 0 || height <= 0)
            {
                width = Math.Max(32, (int)Math.Round(32 * dpiScaleX));
                height = Math.Max(32, (int)Math.Round(32 * dpiScaleY));
            }

            width = Math.Clamp(width, 1, 256);
            height = Math.Clamp(height, 1, 256);

            int stride = width * 4;
            int byteCount = stride * height;
            byte[]? pixels = RenderCursorToBgra32(new HICON(rawHCursor), width, height, byteCount, fillColorArgb: 0x00000000);
            if (pixels == null)
                return false;

            bool hasAlpha = false;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }

            // 兼容旧版 24 位掩码光标与单色 XOR 反色光标（如十字线、调整大小双箭头）
            if (!hasAlpha)
            {
                byte[]? onBlack = RenderCursorToBgra32(new HICON(rawHCursor), width, height, byteCount, fillColorArgb: 0xFF000000);
                byte[]? onWhite = RenderCursorToBgra32(new HICON(rawHCursor), width, height, byteCount, fillColorArgb: 0xFFFFFFFF);
                if (onBlack == null || onWhite == null)
                    return false;

                for (int i = 0; i < byteCount; i += 4)
                {
                    int b0 = onBlack[i];
                    int g0 = onBlack[i + 1];
                    int r0 = onBlack[i + 2];
                    int b1 = onWhite[i];
                    int g1 = onWhite[i + 1];
                    int r1 = onWhite[i + 2];

                    if (b1 < b0 || g1 < g0 || r1 < r0)
                    {
                        pixels[i] = 0x2A;
                        pixels[i + 1] = 0x17;
                        pixels[i + 2] = 0x0F;
                        pixels[i + 3] = 0xFF;
                    }
                    else
                    {
                        int diff = Math.Max(r1 - r0, Math.Max(g1 - g0, b1 - b0));
                        int alpha = Math.Clamp(255 - diff, 0, 255);
                        pixels[i] = (byte)b0;
                        pixels[i + 1] = (byte)g0;
                        pixels[i + 2] = (byte)r0;
                        pixels[i + 3] = (byte)alpha;
                    }
                }
            }

            var source = BitmapSource.Create(
                width,
                height,
                96,
                96,
                WpfPixelFormats.Pbgra32,
                palette: null,
                pixels,
                stride);
            source.Freeze();
            bitmap = source;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[CursorShake] 采集自定义光标位图失败: {ex.Message}");
            return false;
        }
        finally
        {
            if (!iconInfo.hbmColor.IsNull)
                PInvoke.DeleteObject(iconInfo.hbmColor);
            if (!iconInfo.hbmMask.IsNull)
                PInvoke.DeleteObject(iconInfo.hbmMask);
        }
    }

    private static unsafe byte[]? RenderCursorToBgra32(
        HICON hIcon,
        int width,
        int height,
        int byteCount,
        uint fillColorArgb)
    {
        HDC screenDc = HDC.Null;
        HDC memDc = HDC.Null;
        HBITMAP hDib = HBITMAP.Null;
        HGDIOBJ oldObj = HGDIOBJ.Null;

        try
        {
            screenDc = PInvoke.GetDC(HWND.Null);
            if (screenDc.IsNull)
                return null;

            memDc = PInvoke.CreateCompatibleDC(screenDc);
            if (memDc.IsNull)
                return null;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)sizeof(BITMAPINFOHEADER),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            void* bits = null;
            hDib = PInvoke.CreateDIBSection(memDc, &bmi, DIB_USAGE.DIB_RGB_COLORS, &bits, HANDLE.Null, 0);
            if (hDib.IsNull || bits == null)
                return null;

            oldObj = PInvoke.SelectObject(memDc, new HGDIOBJ(hDib.Value));
            var pixelSpan = new Span<uint>(bits, width * height);
            pixelSpan.Fill(fillColorArgb);

            if (!PInvoke.DrawIconEx(memDc, 0, 0, hIcon, width, height, 0, HBRUSH.Null, DI_FLAGS.DI_NORMAL))
                return null;

            byte[] result = new byte[byteCount];
            Marshal.Copy((IntPtr)bits, result, 0, byteCount);
            return result;
        }
        finally
        {
            if (!oldObj.IsNull && !memDc.IsNull)
                PInvoke.SelectObject(memDc, oldObj);
            if (!hDib.IsNull)
                PInvoke.DeleteObject(hDib);
            if (!memDc.IsNull)
                PInvoke.DeleteDC(memDc);
            if (!screenDc.IsNull)
                PInvoke.ReleaseDC(HWND.Null, screenDc);
        }
    }

    private static unsafe IntPtr LoadSystemCursorHandle(int resourceId)
    {
        try
        {
            var cursor = PInvoke.LoadCursor(HINSTANCE.Null, new PCWSTR((char*)(nuint)resourceId));
            return cursor.IsNull ? IntPtr.Zero : (IntPtr)cursor.Value;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }
}
