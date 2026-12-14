using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Input;
using System.Windows.Interop;
using RestoreDesktopIcons.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 轻量全局热键服务（用于可选呼出 3 秒速记条）：
/// - 使用独立隐藏消息窗口（HWND_MESSAGE），主窗口最小化隐藏到托盘时同样稳定响应；
/// - 默认不注册，仅在用户主动启用时注册，冲突时返回友好提示而不影响程序稳定性。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class GlobalHotkeyService
{
    private const int WmHotKey = 0x0312;
    private const int QuickAddHotkeyId = 0x51A1;

    private static HwndSource? _messageHost;
    private static bool _isRegistered;
    private static Action? _onTriggered;

    public static bool IsRegistered => _isRegistered;

    public static bool TryApply(
        bool enabled,
        TodoHotkeyModifiers modifiers,
        string keyName,
        Action onTriggered,
        out string? errorMessage)
    {
        errorMessage = null;
        _onTriggered = onTriggered;

        UnregisterCurrent();

        if (!enabled)
            return true;

        if (modifiers == TodoHotkeyModifiers.None)
        {
            errorMessage = "请至少选择一个修饰键（如 Alt / Ctrl / Shift），避免影响正常打字输入。";
            return false;
        }

        if (!TryParseKey(keyName, out Key wpfKey))
        {
            errorMessage = $"无法识别按键「{keyName}」，请重新选择快捷键。";
            return false;
        }

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(wpfKey);
        if (vk == 0)
        {
            errorMessage = $"按键「{keyName}」无法映射为系统虚拟键码。";
            return false;
        }

        EnsureMessageHost();
        if (_messageHost == null || _messageHost.Handle == IntPtr.Zero)
        {
            errorMessage = "初始化系统热键监听窗口失败。";
            return false;
        }

        var modFlags = (HOT_KEY_MODIFIERS)(uint)modifiers | HOT_KEY_MODIFIERS.MOD_NOREPEAT;
        bool ok = PInvoke.RegisterHotKey(new HWND(_messageHost.Handle), QuickAddHotkeyId, modFlags, vk);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            string combo = FormatHotkeyDisplay(modifiers, keyName);
            errorMessage = $"快捷键 {combo} 注册失败（可能已被其他软件占用，错误码 {err}），请换一个组合。";
            AppLogger.Warn($"[Hotkey] {errorMessage}");
            return false;
        }

        _isRegistered = true;
        AppLogger.Info($"[Hotkey] 已注册随手备忘全局快捷键: {FormatHotkeyDisplay(modifiers, keyName)}");
        return true;
    }

    public static void Shutdown()
    {
        UnregisterCurrent();
        _onTriggered = null;

        if (_messageHost != null)
        {
            try
            {
                _messageHost.RemoveHook(WndProc);
                _messageHost.Dispose();
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"[Hotkey] 释放消息窗口异常: {ex.Message}");
            }
            _messageHost = null;
        }
    }

    public static bool TryParseKey(string? keyName, out Key key)
    {
        key = Key.None;
        if (string.IsNullOrWhiteSpace(keyName))
            return false;

        if (!Enum.TryParse<Key>(keyName.Trim(), ignoreCase: true, out var parsed))
            return false;

        if (parsed is Key.None or Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System)
        {
            return false;
        }

        key = parsed;
        return true;
    }

    public static string FormatHotkeyDisplay(TodoHotkeyModifiers modifiers, string keyName)
    {
        var parts = new List<string>(4);
        if (modifiers.HasFlag(TodoHotkeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(TodoHotkeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(TodoHotkeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(TodoHotkeyModifiers.Win)) parts.Add("Win");

        string cleanKey = string.IsNullOrWhiteSpace(keyName) ? "M" : keyName.Trim();
        if (cleanKey.Length == 2 && cleanKey[0] == 'D' && char.IsDigit(cleanKey[1]))
            cleanKey = cleanKey[1].ToString();

        parts.Add(cleanKey);
        return string.Join("+", parts);
    }

    private static void EnsureMessageHost()
    {
        if (_messageHost != null && !_messageHost.IsDisposed)
            return;

        var parameters = new HwndSourceParameters("RestoreDesktopIcons_GlobalHotkeyHost")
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

    private static void UnregisterCurrent()
    {
        if (_isRegistered && _messageHost != null && _messageHost.Handle != IntPtr.Zero)
        {
            try
            {
                PInvoke.UnregisterHotKey(new HWND(_messageHost.Handle), QuickAddHotkeyId);
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"[Hotkey] 注销系统热键异常: {ex.Message}");
            }
        }
        _isRegistered = false;
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey && wParam.ToInt32() == QuickAddHotkeyId)
        {
            handled = true;
            try
            {
                _onTriggered?.Invoke();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[Hotkey] 执行全局热键回调异常", ex);
            }
        }
        return IntPtr.Zero;
    }
}
