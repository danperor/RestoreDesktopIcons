using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 基于 Win32 Raw Input（RIDEV_INPUTSINK）的高性能只读鼠标位移监听服务：
/// - 绝不使用 WH_MOUSE_LL 低级鼠标钩子，不阻塞鼠标消息链，1000Hz 回报率鼠标 0 卡顿；
/// - 复用独立隐藏消息窗口（HWND_MESSAGE）接收 WM_INPUT；
/// - WM_INPUT 热路径使用栈上缓冲解析，做到 0 托管堆分配；
/// - 严格过滤 MOUSE_MOVE_ABSOLUTE 绝对坐标帧，防止远程桌面/触摸屏/数位板误触发；
/// - Stop() 立即调用 RIDEV_REMOVE 注销设备并释放 HwndSource，关闭态 0 开销。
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

    private HwndSource? _messageHost;
    private bool _isRegistered;
    private Action<long, int, int>? _onMove;
    private Action<long>? _onButtonDown;
    private bool _disposed;

    public bool IsRunning => _isRegistered && _messageHost != null && !_messageHost.IsDisposed;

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
        ObjectDisposedException.ThrowIf(_disposed, this);

        _onMove = onMove;
        _onButtonDown = onButtonDown;

        if (IsRunning)
            return true;

        try
        {
            EnsureMessageHost();
            if (_messageHost == null || _messageHost.Handle == IntPtr.Zero)
            {
                AppLogger.Warn("[CursorShake] 初始化 Raw Input 隐藏消息窗口失败");
                return false;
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
                return false;
            }

            _isRegistered = true;
            AppLogger.Info("[CursorShake] Raw Input 鼠标监听已启动 (RIDEV_INPUTSINK, HWND_MESSAGE)");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[CursorShake] 启动 Raw Input 鼠标监听异常", ex);
            DisposeMessageHost();
            return false;
        }
    }

    public void Stop()
    {
        UnregisterDevice();
        DisposeMessageHost();
        _onMove = null;
        _onButtonDown = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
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
        if (!_isRegistered)
            return;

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

        // x64 下标准 RAWINPUT 为 48 字节，栈上 128 字节缓冲覆盖绝大多数报文，实现 1000Hz 热路径零托管堆分配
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

        // 仅在极少数超长扩展报文超出栈缓冲时走 ArrayPool 兜底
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

        long nowMs = Environment.TickCount64;
        if (buttonDown)
        {
            _onButtonDown?.Invoke(nowMs);
        }

        if (dx != 0 || dy != 0)
        {
            _onMove?.Invoke(nowMs, dx, dy);
        }
    }
}
