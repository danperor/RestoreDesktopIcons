using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Interop;
using System.Windows.Threading;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.Input;
using DrawPoint = System.Drawing.Point;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 基于 Win32 Raw Input（RIDEV_INPUTSINK）的高性能只读鼠标位移监听服务：
/// - 运行在独立高优先级后台 STA 消息线程（HWND_MESSAGE），彻底与主 WPF UI 线程解耦，UI 卡顿时零积压抵消；
/// - 使用高精度 Stopwatch 单调毫秒时钟与在线 DPI 增益校准器，适配 400~8000 DPI 鼠标、加速曲线与触控板；
/// - 严格过滤 MOUSE_MOVE_ABSOLUTE 绝对坐标帧，防止远程桌面/触摸屏/数位板误触发；
/// - Stop() 立即注销设备并关闭消息线程，关闭态 0 开销。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public sealed unsafe class RawMouseInputWatcher : IDisposable
{
    internal const int WmInput = 0x00FF;
    internal const ushort HidUsagePageGeneric = 0x01;
    internal const ushort HidUsageGenericMouse = 0x02;
    internal const uint RimTypeMouse = 0;
    internal const ushort MouseMoveAbsolute = 0x0001;
    internal const ushort RiMouseLeftButtonDown = 0x0001;
    internal const ushort RiMouseRightButtonDown = 0x0004;
    internal const ushort RiMouseMiddleButtonDown = 0x0010;
    private const ushort ButtonDownMask = RiMouseLeftButtonDown | RiMouseRightButtonDown | RiMouseMiddleButtonDown;
    private const long CalibrationIntervalMs = 40;
    private const long DpiCacheTtlMs = 2000;

    private readonly object _lifecycleLock = new();
    private readonly CursorDeltaCalibrator _calibrator = new();

    private Thread? _workerThread;
    private Dispatcher? _workerDispatcher;
    private HwndSource? _messageHost;
    private volatile bool _isRegistered;
    private volatile bool _resetCalibratorPending;
    private Action<long, int, int>? _onMove;
    private Action<long>? _onButtonDown;
    private long _lastCalibrationSampleMs = long.MinValue;
    private long _lastDpiRefreshMs = long.MinValue;
    private HMONITOR _cachedMonitor;
    private double _cachedDpiScaleX = 1.0;
    private double _cachedDpiScaleY = 1.0;
    private RECT _cachedMonitorRect;
    private bool _hasCachedMonitorRect;
    private bool _disposed;

    public bool IsRunning => _isRegistered && _workerThread is { IsAlive: true };
    internal double CurrentCalibrationGain => _calibrator.CurrentGain;
    internal bool HasCalibratedGain => _calibrator.HasCalibrated;

    /// <summary>
    /// 纯解析过滤函数（供单元测试 C08 直接校验绝对坐标帧过滤与按键标志识别）。
    /// </summary>
    internal static bool TryParseRawMouseSample(
        uint headerType,
        ushort usFlags,
        ushort buttonFlags,
        int lastX,
        int lastY,
        out int dx,
        out int dy,
        out bool buttonDown)
    {
        dx = 0;
        dy = 0;
        buttonDown = false;

        if (headerType != RimTypeMouse)
            return false;

        // 严禁把远程桌面/触摸屏/数位板的绝对坐标帧当作超大相对位移
        if ((usFlags & MouseMoveAbsolute) != 0)
            return false;

        buttonDown = (buttonFlags & ButtonDownMask) != 0;
        dx = lastX;
        dy = lastY;
        return true;
    }

    public bool Start(Action<long, int, int> onMove, Action<long> onButtonDown)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _onMove = onMove;
            _onButtonDown = onButtonDown;

            if (IsRunning)
                return true;

            var readyEvent = new ManualResetEventSlim(false);
            bool startedOk = false;

            var thread = new Thread(() =>
            {
                bool registeredOnThisThread = false;
                try
                {
                    _workerDispatcher = Dispatcher.CurrentDispatcher;
                    EnsureMessageHost();
                    if (_messageHost == null || _messageHost.Handle == IntPtr.Zero)
                    {
                        AppLogger.Warn("[CursorShake] 初始化 Raw Input 隐藏消息窗口失败");
                        return;
                    }

                    var rid = new RAWINPUTDEVICE
                    {
                        usUsagePage = HidUsagePageGeneric,
                        usUsage = HidUsageGenericMouse,
                        dwFlags = RAWINPUTDEVICE_FLAGS.RIDEV_INPUTSINK,
                        hwndTarget = new HWND(_messageHost.Handle)
                    };

                    bool ok = PInvoke.RegisterRawInputDevices(
                        new ReadOnlySpan<RAWINPUTDEVICE>(in rid),
                        (uint)sizeof(RAWINPUTDEVICE));

                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        AppLogger.Warn($"[CursorShake] RegisterRawInputDevices 注册失败，错误码={err}");
                        DisposeMessageHost();
                        return;
                    }

                    _isRegistered = true;
                    registeredOnThisThread = true;
                    _resetCalibratorPending = true;
                    _lastCalibrationSampleMs = long.MinValue;
                    startedOk = true;
                    AppLogger.Info("[CursorShake] Raw Input 鼠标监听已启动 (独立 STA 线程, RIDEV_INPUTSINK, HWND_MESSAGE)");
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("[CursorShake] 启动 Raw Input 鼠标监听异常", ex);
                    DisposeMessageHost();
                }
                finally
                {
                    readyEvent.Set();
                }

                if (!registeredOnThisThread)
                    return;

                try
                {
                    Dispatcher.Run();
                }
                catch (Exception ex)
                {
                    AppLogger.Debug($"[CursorShake] Raw Input 消息循环退出异常: {ex.Message}");
                }
                finally
                {
                    UnregisterDevice();
                    DisposeMessageHost();
                }
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "CursorShakeRawInput_Thread"
            };

            thread.SetApartmentState(ApartmentState.STA);
            _workerThread = thread;
            thread.Start();

            bool signaled = readyEvent.Wait(1500);
            if (signaled)
            {
                readyEvent.Dispose();
            }
            if (!startedOk)
            {
                _workerThread = null;
                _workerDispatcher = null;
                _isRegistered = false;
                return false;
            }

            return true;
        }
    }

    public void Stop()
    {
        Thread? threadToJoin;
        lock (_lifecycleLock)
        {
            _onMove = null;
            _onButtonDown = null;
            _resetCalibratorPending = true;

            Dispatcher? dispatcher = _workerDispatcher;
            threadToJoin = _workerThread;
            _workerDispatcher = null;
            _workerThread = null;
            _isRegistered = false;

            if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                try
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                }
                catch (Exception ex)
                {
                    AppLogger.Debug($"[CursorShake] 关闭 Raw Input 消息泵异常: {ex.Message}");
                }
            }
        }

        if (threadToJoin != null && threadToJoin != Thread.CurrentThread && threadToJoin.IsAlive)
        {
            try
            {
                threadToJoin.Join(500);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Stop();
    }

    private void EnsureMessageHost()
    {
        if (_messageHost != null && !_messageHost.IsDisposed)
            return;

        var parameters = new HwndSourceParameters("RestoreDesktopIcons_RawMouseInputHost")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            ParentWindow = new IntPtr(-3) // HWND_MESSAGE
        };

        _messageHost = new HwndSource(parameters);
        _messageHost.AddHook(WndProc);
    }

    private void UnregisterDevice()
    {
        try
        {
            var rid = new RAWINPUTDEVICE
            {
                usUsagePage = HidUsagePageGeneric,
                usUsage = HidUsageGenericMouse,
                dwFlags = RAWINPUTDEVICE_FLAGS.RIDEV_REMOVE,
                hwndTarget = HWND.Null
            };

            bool ok = PInvoke.RegisterRawInputDevices(
                new ReadOnlySpan<RAWINPUTDEVICE>(in rid),
                (uint)sizeof(RAWINPUTDEVICE));

            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                AppLogger.Debug($"[CursorShake] RIDEV_REMOVE 注销返回失败，错误码={err}");
            }
            else
            {
                AppLogger.Info("[CursorShake] Raw Input 鼠标监听已注销 (RIDEV_REMOVE)");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[CursorShake] 注销 Raw Input 异常: {ex.Message}");
        }
        finally
        {
            _isRegistered = false;
        }
    }

    private void DisposeMessageHost()
    {
        if (_messageHost == null)
            return;

        try
        {
            _messageHost.RemoveHook(WndProc);
            _messageHost.Dispose();
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[CursorShake] 释放 Raw Input 消息窗口异常: {ex.Message}");
        }
        finally
        {
            _messageHost = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmInput)
        {
            ProcessRawInput(lParam);
        }
        return IntPtr.Zero;
    }

    private void ProcessRawInput(IntPtr lParam)
    {
        var hRawInput = new HRAWINPUT(lParam);
        uint headerSize = (uint)sizeof(RAWINPUTHEADER);

        const int StackBufferSize = 128;
        byte* stackBuffer = stackalloc byte[StackBufferSize];
        uint cbSize = StackBufferSize;

        uint copied = PInvoke.GetRawInputData(
            hRawInput,
            RAW_INPUT_DATA_COMMAND_FLAGS.RID_INPUT,
            stackBuffer,
            &cbSize,
            headerSize);

        if (copied != uint.MaxValue)
        {
            if (copied >= headerSize + (uint)sizeof(RAWMOUSE))
            {
                DispatchRawInput((RAWINPUT*)stackBuffer);
            }
            return;
        }

        uint requiredSize = 0;
        uint probe = PInvoke.GetRawInputData(
            hRawInput,
            RAW_INPUT_DATA_COMMAND_FLAGS.RID_INPUT,
            null,
            &requiredSize,
            headerSize);

        if (probe == uint.MaxValue || requiredSize < headerSize + (uint)sizeof(RAWMOUSE) || requiredSize > 4096)
            return;

        byte[] rented = ArrayPool<byte>.Shared.Rent((int)requiredSize);
        try
        {
            fixed (byte* pRented = rented)
            {
                uint rentedSize = requiredSize;
                uint copiedRented = PInvoke.GetRawInputData(
                    hRawInput,
                    RAW_INPUT_DATA_COMMAND_FLAGS.RID_INPUT,
                    pRented,
                    &rentedSize,
                    headerSize);

                if (copiedRented != uint.MaxValue && copiedRented >= headerSize + (uint)sizeof(RAWMOUSE))
                {
                    DispatchRawInput((RAWINPUT*)pRented);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void DispatchRawInput(RAWINPUT* raw)
    {
        if (!TryParseRawMouseSample(
                raw->header.dwType,
                (ushort)raw->data.mouse.usFlags,
                raw->data.mouse.Anonymous.Anonymous.usButtonFlags,
                raw->data.mouse.lLastX,
                raw->data.mouse.lLastY,
                out int dx,
                out int dy,
                out bool buttonDown))
        {
            return;
        }

        if (_resetCalibratorPending)
        {
            _resetCalibratorPending = false;
            _calibrator.ResetPendingWindow();
            _lastCalibrationSampleMs = long.MinValue;
        }

        long nowMs = CursorShakeClock.GetNowMs();
        if (buttonDown)
        {
            _calibrator.ResetPendingWindow();
            _onButtonDown?.Invoke(nowMs);
        }

        if (dx != 0 || dy != 0)
        {
            // 严格顺序：先按当前增益归一化并累加原始位移，再按 40ms 节拍采样屏幕坐标，避免首包错位
            var (normDx, normDy) = _calibrator.NormalizeRawDelta(dx, dy);

            if (_lastCalibrationSampleMs == long.MinValue || nowMs - _lastCalibrationSampleMs >= CalibrationIntervalMs)
            {
                _lastCalibrationSampleMs = nowMs;
                if (PInvoke.GetCursorPos(out DrawPoint cursorPt))
                {
                    var (dpiX, dpiY, rc, hasRect) = GetCachedMonitorDpiScale(cursorPt, nowMs);
                    bool isNearMonitorEdge = hasRect &&
                        (cursorPt.X <= rc.left + 4 ||
                         cursorPt.X >= rc.right - 5 ||
                         cursorPt.Y <= rc.top + 4 ||
                         cursorPt.Y >= rc.bottom - 5);
                    _calibrator.ObserveScreenSample(nowMs, cursorPt.X, cursorPt.Y, dpiX, dpiY, isNearMonitorEdge);
                }
            }

            if (normDx != 0 || normDy != 0)
            {
                _onMove?.Invoke(nowMs, normDx, normDy);
            }
        }
    }

    private (double ScaleX, double ScaleY, RECT MonitorRect, bool HasMonitorRect) GetCachedMonitorDpiScale(DrawPoint cursorPt, long nowMs)
    {
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(8, 1))
            {
                HMONITOR hMon = PInvoke.MonitorFromPoint(cursorPt, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
                bool ttlExpired = _lastDpiRefreshMs == long.MinValue || nowMs - _lastDpiRefreshMs >= DpiCacheTtlMs;
                if (!hMon.IsNull && (hMon != _cachedMonitor || ttlExpired))
                {
                    _cachedMonitor = hMon;
                    _lastDpiRefreshMs = nowMs;
                    if (PInvoke.GetDpiForMonitor(hMon, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY).Succeeded &&
                        dpiX > 0 && dpiY > 0)
                    {
                        _cachedDpiScaleX = dpiX / 96.0;
                        _cachedDpiScaleY = dpiY / 96.0;
                    }
                    else
                    {
                        _cachedDpiScaleX = 1.0;
                        _cachedDpiScaleY = 1.0;
                    }

                    var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
                    if (PInvoke.GetMonitorInfo(hMon, &mi))
                    {
                        _cachedMonitorRect = mi.rcMonitor;
                        _hasCachedMonitorRect = true;
                    }
                    else
                    {
                        _cachedMonitorRect = default;
                        _hasCachedMonitorRect = false;
                    }
                }
            }
        }
        catch { }

        return (_cachedDpiScaleX, _cachedDpiScaleY, _cachedMonitorRect, _hasCachedMonitorRect);
    }
}
