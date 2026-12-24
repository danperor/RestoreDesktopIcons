using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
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
/// - 固定 260×260 DIP 逻辑尺寸，绝不每帧修改 Width/Height，避免 Layered Window 重建离屏位图闪烁掉帧；
/// - 设置 WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE，永不抢焦点、永不拦截点击；
/// - 平时保持 Hide() 且退订 CompositionTarget.Rendering（0% CPU / 0% GPU）；
/// - 中心锚点 (130, 130) DIP 精确对齐真实物理光标 Hotspot，兼容混合 DPI 跨屏无缝切换；
/// - 标准光标使用高清矢量渲染，异形光标降级使用 GetIconInfo + 32 位 DIB 绘制并在 finally 严格释放 GDI 句柄。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public partial class CursorMagnifierWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const int WmDpiChanged = 0x02E0;
    private const int IdcArrow = 32512;
    private const int IdcIBeam = 32513;
    private const int IdcHand = 32649;
    private const int IdcAppStarting = 32650;

    private static readonly HWND HwndTopmost = new((nint)(-1));
    private static readonly IntPtr StandardArrowHandle = LoadSystemCursorHandle(IdcArrow);
    private static readonly IntPtr StandardAppStartingHandle = LoadSystemCursorHandle(IdcAppStarting);
    private static readonly IntPtr StandardHandHandle = LoadSystemCursorHandle(IdcHand);
    private static readonly IntPtr StandardIBeamHandle = LoadSystemCursorHandle(IdcIBeam);

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _isRenderingSubscribed;
    private bool _allowClose;
    private bool _repositionPending;
    private IntPtr _lastCursorHandle;
    private double _lastCursorDpiScaleX = 1.0;
    private double _lastCursorDpiScaleY = 1.0;
    private Action<long>? _renderTickCallback;

    public bool IsRenderingSubscribed => _isRenderingSubscribed;

    public CursorMagnifierWindow()
    {
        InitializeComponent();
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
    /// 开始呈现并按显示器刷新率订阅 CompositionTarget.Rendering。
    /// </summary>
    public void BeginSession(Action<long> onRenderTick, double initialScale, double initialOpacity, IntPtr currentHCursor)
    {
        EnsureInitialized();
        _renderTickCallback = onRenderTick;

        RefreshCursorAppearance(currentHCursor, force: currentHCursor != _lastCursorHandle);
        ApplyTransform(initialScale, initialOpacity);
        RepositionToCurrentCursor();

        if (!IsVisible)
        {
            Show();
            // Show 后再次对齐一次顶层位置，防止 DWM 首次映射偏移
            RepositionToCurrentCursor();
        }

        SubscribeRendering();
    }

    /// <summary>
    /// 更新单帧缩放、透明度、光标外观与物理定位。
    /// </summary>
    public void UpdateFrame(double scale, double opacity, IntPtr currentHCursor)
    {
        if (currentHCursor != IntPtr.Zero && currentHCursor != _lastCursorHandle)
        {
            RefreshCursorAppearance(currentHCursor, force: false);
        }

        ApplyTransform(scale, opacity);
        RepositionToCurrentCursor();
    }

    /// <summary>
    /// 结束会话：立即退订 CompositionTarget.Rendering 并隐藏窗口（0 占用）。
    /// </summary>
    public void EndSession()
    {
        UnsubscribeRendering();
        _renderTickCallback = null;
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
        if (msg == WmDpiChanged && IsVisible && !_repositionPending)
        {
            _repositionPending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                _repositionPending = false;
                if (IsVisible)
                {
                    RepositionToCurrentCursor();
                    if (_lastCursorHandle != IntPtr.Zero)
                    {
                        RefreshCursorAppearance(_lastCursorHandle, force: true);
                    }
                }
            });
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
        _renderTickCallback?.Invoke(Environment.TickCount64);
    }

    private void ApplyTransform(double scale, double opacity)
    {
        double safeScale = Math.Clamp(double.IsFinite(scale) ? scale : 1.0, 1.0, CursorMagnifierAnimator.MaxScale + 0.5);
        double safeOpacity = Math.Clamp(double.IsFinite(opacity) ? opacity : 0.0, 0.0, 1.0);
        CursorScaleTransform.ScaleX = safeScale;
        CursorScaleTransform.ScaleY = safeScale;
        CursorAnchor.Opacity = safeOpacity;
    }

    private void RepositionToCurrentCursor()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        if (!PInvoke.GetCursorPos(out DrawPoint cursorPt))
            return;

        var (scaleX, scaleY) = GetAnchorDpiScale(cursorPt.X, cursorPt.Y);
        var (winPhysX, winPhysY) = CursorMagnifierGeometry.ComputeWindowTopLeftPhysical(
            cursorPt.X,
            cursorPt.Y,
            scaleX,
            scaleY);

        PInvoke.SetWindowPos(
            new HWND(_hwnd),
            HwndTopmost,
            winPhysX,
            winPhysY,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
            SET_WINDOW_POS_FLAGS.SWP_NOOWNERZORDER);
    }

    private (double ScaleX, double ScaleY) GetAnchorDpiScale(int cursorPhysX, int cursorPhysY)
    {
        var (monScaleX, monScaleY) = GetMonitorDpiScaleAtPoint(cursorPhysX, cursorPhysY);
        _lastCursorDpiScaleX = monScaleX;
        _lastCursorDpiScaleY = monScaleY;

        // 优先使用 MonitorFromPoint + GetDpiForMonitor；若窗口正跨过混合 DPI 接缝导致 HWND 实际渲染 DPI 尚未切换，
        // 以窗口实际 DPI 计算锚点像素偏移，确保放大尖端在任何过渡帧都严丝合缝钉在真实光标上
        if (_hwnd != IntPtr.Zero && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
        {
            uint winDpi = PInvoke.GetDpiForWindow(new HWND(_hwnd));
            if (winDpi > 0)
            {
                double winScale = winDpi / 96.0;
                if (Math.Abs(winScale - monScaleX) > 0.001 || Math.Abs(winScale - monScaleY) > 0.001)
                {
                    return (winScale, winScale);
                }
            }
        }

        return (monScaleX, monScaleY);
    }

    private (double ScaleX, double ScaleY) GetMonitorDpiScaleAtPoint(int cursorPhysX, int cursorPhysY)
    {
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(8, 1))
            {
                HMONITOR hMonitor = PInvoke.MonitorFromPoint(
                    new DrawPoint(cursorPhysX, cursorPhysY),
                    MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);

                if (!hMonitor.IsNull &&
                    PInvoke.GetDpiForMonitor(hMonitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY).Succeeded &&
                    dpiX > 0 && dpiY > 0)
                {
                    return (dpiX / 96.0, dpiY / 96.0);
                }
            }
        }
        catch { }

        if (_hwnd != IntPtr.Zero && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
        {
            uint winDpi = PInvoke.GetDpiForWindow(new HWND(_hwnd));
            if (winDpi > 0)
            {
                double scale = winDpi / 96.0;
                return (scale, scale);
            }
        }

        DpiScale wpfDpi = VisualTreeHelper.GetDpi(this);
        double fx = wpfDpi.DpiScaleX > 0.1 ? wpfDpi.DpiScaleX : 1.0;
        double fy = wpfDpi.DpiScaleY > 0.1 ? wpfDpi.DpiScaleY : 1.0;
        return (fx, fy);
    }

    private void RefreshCursorAppearance(IntPtr hCursor, bool force)
    {
        if (!force && hCursor == _lastCursorHandle)
            return;

        _lastCursorHandle = hCursor;

        if (hCursor == IntPtr.Zero || hCursor == StandardArrowHandle)
        {
            ShowVectorLayer(ArrowCursorLayer);
            AppStartingBadge.Visibility = Visibility.Collapsed;
            return;
        }

        if (hCursor == StandardAppStartingHandle)
        {
            ShowVectorLayer(ArrowCursorLayer);
            AppStartingBadge.Visibility = Visibility.Visible;
            return;
        }

        if (hCursor == StandardHandHandle)
        {
            ShowVectorLayer(HandCursorLayer);
            return;
        }

        if (hCursor == StandardIBeamHandle)
        {
            ShowVectorLayer(IBeamCursorLayer);
            return;
        }

        // 异形/自定义光标：通过 GetIconInfo 读取真实 Hotspot 并渲染为 BitmapSource
        if (TryCaptureCustomCursor(hCursor, _lastCursorDpiScaleX, _lastCursorDpiScaleY, out BitmapSource? bitmap, out int hotspotX, out int hotspotY) &&
            bitmap != null)
        {
            double dipX = _lastCursorDpiScaleX > 0.1 ? _lastCursorDpiScaleX : 1.0;
            double dipY = _lastCursorDpiScaleY > 0.1 ? _lastCursorDpiScaleY : 1.0;

            CustomCursorImage.Source = bitmap;
            CustomCursorImage.Width = bitmap.PixelWidth / dipX;
            CustomCursorImage.Height = bitmap.PixelHeight / dipY;
            Canvas.SetLeft(CustomCursorImage, -hotspotX / dipX);
            Canvas.SetTop(CustomCursorImage, -hotspotY / dipY);
            ShowVectorLayer(CustomCursorImage);
            return;
        }

        // 降级回标准高清箭头，确保永远不会显示空白
        ShowVectorLayer(ArrowCursorLayer);
        AppStartingBadge.Visibility = Visibility.Collapsed;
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
                        // 反色 XOR 像素：渲染为高对比度深板岩色不透明像素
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
            // 铁律：彻底释放 GetIconInfo 分配的 GDI 位图句柄，杜绝泄漏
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
                    biHeight = -height, // 负高度表示自顶向下 DIB，与 BitmapSource 排列一致
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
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
            // shared system cursor 句柄不可 DestroyCursor
            var cursor = PInvoke.LoadCursor(HINSTANCE.Null, new PCWSTR((char*)(nuint)resourceId));
            return cursor.IsNull ? IntPtr.Zero : (IntPtr)cursor.Value;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }
}
