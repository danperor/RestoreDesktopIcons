using System.Runtime.Versioning;
using System.Windows.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Views;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;
using WpfApplication = System.Windows.Application;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 晃动鼠标放大定位光标总协调器（CursorShakeLocate Coordinator）：
/// 协调 Raw Input 监听、纯算法晃动检测、透明穿透 WPF 浮层、五重自动避让与配置原子持久化。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class CursorShakeLocateCoordinator
{
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;
    private const int VkMButton = 0x04;
    private const int FullscreenRecheckIntervalMs = 200;

    private static readonly CursorShakeDetector Detector = new();
    private static readonly CursorMagnifierAnimator Animator = new();

    private static RawMouseInputWatcher? _watcher;
    private static CursorMagnifierWindow? _overlayWindow;
    private static bool _isInitialized;
    private static bool _isEnabled = true;
    private static CursorShakeSensitivity _sensitivity = CursorShakeSensitivity.Normal;
    private static double _magnificationScale = CursorMagnifierAnimator.DefaultScale;
    private static volatile bool _isSessionLockedOrSuspended;
    private static long _lastFullscreenCheckMs;

    /// <summary>
    /// 开关、灵敏度或放大倍数变更时触发（供主界面与托盘菜单实时刷新）。
    /// </summary>
    public static event Action? StateChanged;

    public static bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
                return;

            _isEnabled = value;
            ApplyWatcherState();
            SaveCurrentSettings();
            StateChanged?.Invoke();
        }
    }

    public static CursorShakeSensitivity Sensitivity
    {
        get => _sensitivity;
        set
        {
            var normalized = Enum.IsDefined(value) ? value : CursorShakeSensitivity.Normal;
            if (_sensitivity == normalized)
                return;

            _sensitivity = normalized;
            Detector.Sensitivity = normalized;
            SaveCurrentSettings();
            StateChanged?.Invoke();
            AppLogger.Info($"[CursorShake] 已切换灵敏度为: {normalized}");
        }
    }

    public static double MagnificationScale
    {
        get => _magnificationScale;
        set
        {
            double clamped = CursorMagnifierAnimator.ClampScale(value);
            if (Math.Abs(_magnificationScale - clamped) < 0.001)
                return;

            _magnificationScale = clamped;
            Animator.TargetScale = clamped;
            SaveCurrentSettings();
            StateChanged?.Invoke();
            AppLogger.Info($"[CursorShake] 已切换放大倍数为: {clamped:0.#}x");
        }
    }

    public static bool IsWatcherRunning => _watcher?.IsRunning == true;

    public static void Initialize(AppSettingsModel settings)
    {
        if (_isInitialized)
            return;

        _isInitialized = true;
        _isEnabled = settings.CursorShakeLocateEnabled;
        _sensitivity = Enum.IsDefined(settings.CursorShakeSensitivity)
            ? settings.CursorShakeSensitivity
            : CursorShakeSensitivity.Normal;
        _magnificationScale = CursorMagnifierAnimator.ClampScale(settings.CursorShakeMaxScale);

        Detector.Sensitivity = _sensitivity;
        Animator.TargetScale = _magnificationScale;
        _isSessionLockedOrSuspended = IdleDetectionService.TryQueryIsSessionLocked() == true;

        PrivacyCurtainService.ActiveStateChanged += OnPrivacyCurtainActiveStateChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        ApplyWatcherState();
    }

    public static void Shutdown()
    {
        if (!_isInitialized && _watcher == null && _overlayWindow == null)
            return;

        _isInitialized = false;

        PrivacyCurtainService.ActiveStateChanged -= OnPrivacyCurtainActiveStateChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        StopWatcher();
        DestroyOverlayWindow();
        Detector.Reset();
        Animator.HideImmediate();
    }

    private static void ApplyWatcherState()
    {
        if (_isEnabled && _isInitialized)
        {
            EnsureWatcherRunning();
            AppLogger.Info($"[CursorShake] 晃动放大定位光标已启用 (灵敏度={_sensitivity}, 倍数={_magnificationScale:0.#}x)");
        }
        else
        {
            StopWatcher();
            HideOverlayImmediate(Environment.TickCount64, applyCooldown: false);
            Detector.Reset();
            AppLogger.Info("[CursorShake] 晃动放大定位光标已停用，Raw Input 已注销");
        }
    }

    private static void EnsureWatcherRunning()
    {
        _watcher ??= new RawMouseInputWatcher();
        if (!_watcher.IsRunning)
        {
            _watcher.Start(OnRawMouseMove, OnRawMouseButtonDown);
        }
    }

    private static void StopWatcher()
    {
        if (_watcher != null)
        {
            _watcher.Dispose();
            _watcher = null;
        }
    }

    private static void EnsureOverlayWindow()
    {
        if (_overlayWindow != null)
            return;

        _overlayWindow = new CursorMagnifierWindow();
        _overlayWindow.EnsureInitialized();
    }

    private static void DestroyOverlayWindow()
    {
        if (_overlayWindow == null)
            return;

        var window = _overlayWindow;
        _overlayWindow = null;
        window.ForceClose();
    }

    private static void OnRawMouseMove(long nowMs, int dx, int dy)
    {
        if (!_isEnabled || _isSessionLockedOrSuspended || PrivacyCurtainService.IsActive)
            return;

        // 避让 1 前置：鼠标按键按住期间（画图/拖拽/框选）直接丢弃样本，
        // 防止拖拽来回移动攒满折返后，松开鼠标再微移 1px 误触发放大。
        if (IsAnyMouseButtonPressed())
        {
            Detector.DiscardSamples();
            return;
        }

        CursorShakeEvent evt = Detector.RecordMove(nowMs, dx, dy, Animator.IsAcceptingKeepAlive);
        if (evt == CursorShakeEvent.None)
            return;

        if (evt == CursorShakeEvent.KeepAlive)
        {
            Animator.ExtendHold(nowMs);
            return;
        }

        // 其余避让（光标不可见 / 全屏应用 / 锁屏隐私遮罩）：拦截后顺手清空残留样本，防止切出后残留误触发
        if (!CanTriggerMagnifier(out IntPtr hCursor))
        {
            Detector.DiscardSamples();
            return;
        }

        Animator.TriggerShake(nowMs);
        CursorMagnifierFrame firstFrame = Animator.Update(nowMs);
        _lastFullscreenCheckMs = nowMs;

        EnsureOverlayWindow();
        _overlayWindow?.BeginSession(OnRenderTick, firstFrame.Scale, firstFrame.Opacity, hCursor);
    }

    private static void OnRawMouseButtonDown(long nowMs)
    {
        // 避让 5：点击鼠标立即触发快速缩回（若已在常规缩回途中也会加速快收），
        // 同时清空残留晃动样本并启动冷却，杜绝点击松手后微移 1px 二次弹起。
        if (Animator.IsVisible)
        {
            Animator.TriggerClickShrink(nowMs);
            Detector.NotifyShrinkCompleted(nowMs);
        }
        else
        {
            Detector.DiscardSamples();
        }
    }

    private static void OnRenderTick(long nowMs)
    {
        if (!_isEnabled || _isSessionLockedOrSuspended || PrivacyCurtainService.IsActive)
        {
            HideOverlayImmediate(nowMs, applyCooldown: false);
            return;
        }

        bool wasAcceptingKeepAlive = Animator.IsAcceptingKeepAlive;

        bool cursorVisible = TryGetVisibleCursor(out IntPtr hCursor);
        if (!cursorVisible && Animator.IsAcceptingKeepAlive)
        {
            Animator.TriggerNormalShrink(nowMs);
        }
        else if (Animator.IsAcceptingKeepAlive && nowMs - _lastFullscreenCheckMs >= FullscreenRecheckIntervalMs)
        {
            _lastFullscreenCheckMs = nowMs;
            if (DesktopLayoutProfileManager.IsForegroundFullscreenApp())
            {
                Animator.TriggerNormalShrink(nowMs);
            }
        }

        CursorMagnifierFrame frame = Animator.Update(nowMs);
        if (frame.JustHidden || frame.Phase == CursorMagnifierPhase.Hidden)
        {
            _overlayWindow?.EndSession();
            Detector.NotifyShrinkCompleted(nowMs);
            return;
        }

        // 从 Expanding/Holding 首次转入 Shrinking 时丢弃残留旧样本，避免停晃后单次反向移动借用旧折返反弹
        if (wasAcceptingKeepAlive && frame.Phase == CursorMagnifierPhase.Shrinking)
        {
            Detector.DiscardSamples();
        }

        _overlayWindow?.UpdateFrame(frame.Scale, frame.Opacity, hCursor);
    }

    private static bool CanTriggerMagnifier(out IntPtr hCursor)
    {
        hCursor = IntPtr.Zero;

        // 1. 鼠标按键按住避让（画图、拖拽窗口、框选绝不误触发）
        if (IsAnyMouseButtonPressed())
            return false;

        // 2. 系统光标不可见避让（FPS 视角锁定、打字自动隐藏指针）
        if (!TryGetVisibleCursor(out hCursor))
            return false;

        // 3. 全屏应用避让（全屏游戏 / 全屏视频）
        if (DesktopLayoutProfileManager.IsForegroundFullscreenApp())
            return false;

        // 4. 隐私遮罩 / 锁屏 / 睡眠避让
        if (_isSessionLockedOrSuspended ||
            PrivacyCurtainService.IsActive ||
            IdleDetectionService.TryQueryIsSessionLocked() == true)
        {
            return false;
        }

        return true;
    }

    private static bool IsAnyMouseButtonPressed() =>
        (PInvoke.GetAsyncKeyState(VkLButton) & 0x8000) != 0 ||
        (PInvoke.GetAsyncKeyState(VkRButton) & 0x8000) != 0 ||
        (PInvoke.GetAsyncKeyState(VkMButton) & 0x8000) != 0;

    private static unsafe bool TryGetVisibleCursor(out IntPtr hCursor)
    {
        hCursor = IntPtr.Zero;
        var info = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
        if (!PInvoke.GetCursorInfo(ref info))
            return false;

        if ((info.flags & CURSORINFO_FLAGS.CURSOR_SHOWING) == 0)
            return false;

        hCursor = info.hCursor.IsNull ? IntPtr.Zero : (IntPtr)info.hCursor.Value;
        return true;
    }

    private static void HideOverlayImmediate(long nowMs, bool applyCooldown = true)
    {
        Animator.HideImmediate();
        _overlayWindow?.EndSession();
        if (applyCooldown)
        {
            Detector.NotifyShrinkCompleted(nowMs);
        }
        else
        {
            Detector.Reset();
        }
    }

    private static void OnPrivacyCurtainActiveStateChanged(bool isActive)
    {
        if (!isActive)
            return;

        RunOnUiThread(() => HideOverlayImmediate(Environment.TickCount64, applyCooldown: false));
    }

    private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _isSessionLockedOrSuspended = true;
            RunOnUiThread(() => HideOverlayImmediate(Environment.TickCount64, applyCooldown: false));
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _isSessionLockedOrSuspended = false;
            RunOnUiThread(() => Detector.Reset());
        }
    }

    private static void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _isSessionLockedOrSuspended = true;
            RunOnUiThread(() => HideOverlayImmediate(Environment.TickCount64, applyCooldown: false));
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _isSessionLockedOrSuspended = IdleDetectionService.TryQueryIsSessionLocked() == true;
            RunOnUiThread(() => Detector.Reset());
        }
    }

    private static void RunOnUiThread(Action action)
    {
        Dispatcher? dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.InvokeAsync(action);
        }
    }

    private static void SaveCurrentSettings()
    {
        try
        {
            AppSettingsModel settings = LayoutStorageService.LoadSettings();
            settings.CursorShakeLocateEnabled = _isEnabled;
            settings.CursorShakeSensitivity = _sensitivity;
            settings.CursorShakeMaxScale = _magnificationScale;
            LayoutStorageService.SaveSettings(settings);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[CursorShake] 保存配置异常", ex);
        }
    }
}
