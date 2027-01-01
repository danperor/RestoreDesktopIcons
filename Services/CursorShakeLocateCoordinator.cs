using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Views;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 晃动鼠标放大定位光标总协调器（CursorShakeLocate Coordinator）：
/// - Raw Input 运行在独立 AboveNormal STA 后台消息线程；
/// - CursorMagnifierWindow 运行在另一条独立 AboveNormal STA 渲染线程并预先暖机（空闲态 0% CPU/GPU），
///   彻底摆脱主 WPF UI 线程卡顿与冷启动延迟；
/// - 协调纯算法晃动能量检测、连续弹簧放大、多屏同屏避让与配置持久化。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class CursorShakeLocateCoordinator
{
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;
    private const int VkMButton = 0x04;
    private const int FullscreenRecheckIntervalMs = 200;
    private const long SessionLockSelfHealIntervalMs = 1000;
    private const long SuppressLogIntervalMs = 2000;
    private const long NearMissLogIntervalMs = 2000;
    private const long ButtonDiscardLogIntervalMs = 2000;
    private const long TriggerSuccessLogIntervalMs = 800;
    private const int NearMissFlushExtraMs = 65;

    private static readonly object StateLock = new();
    private static readonly object OverlayLifecycleLock = new();
    private static readonly object NearMissTimerLock = new();
    private static readonly CursorShakeDetector Detector = new();
    private static readonly CursorShakeNearMissTracker NearMissTracker = new();
    private static readonly CursorMagnifierAnimator Animator = new();

    private static RawMouseInputWatcher? _watcher;
    private static Thread? _overlayThread;
    private static Dispatcher? _overlayDispatcher;
    private static CursorMagnifierWindow? _overlayWindow;
    private static System.Threading.Timer? _nearMissFlushTimer;
    private static volatile bool _isInitialized;
    private static volatile bool _isEnabled = true;
    private static CursorShakeSensitivity _sensitivity = CursorShakeSensitivity.Normal;
    private static double _magnificationScale = CursorMagnifierAnimator.DefaultScale;
    private static volatile bool _isSessionLockedOrSuspended;
    private static volatile bool _isPrivacyCurtainActive;
    private static long _lastFullscreenCheckMs;
    private static long _lastSessionLockSelfHealMs = long.MinValue;
    private static long _lastSuppressLogMs = long.MinValue;
    private static long _lastNearMissLogMs = long.MinValue;
    private static long _lastButtonDiscardLogMs = long.MinValue;
    private static long _lastTriggerSuccessLogMs = long.MinValue;
    private static bool _shrinkCooldownArmed;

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
            lock (StateLock)
            {
                Detector.Sensitivity = normalized;
                NearMissTracker.Clear();
            }
            DisarmNearMissFlushTimer();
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
            lock (StateLock)
            {
                Animator.TargetScale = clamped;
            }
            RunOnOverlayThread(() => _overlayWindow?.SetTargetScaleHint(clamped));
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

        lock (StateLock)
        {
            Detector.Sensitivity = _sensitivity;
            Animator.TargetScale = _magnificationScale;
            _shrinkCooldownArmed = false;
        }
        _isSessionLockedOrSuspended = IdleDetectionService.TryQueryIsSessionLocked() == true;
        _isPrivacyCurtainActive = PrivacyCurtainService.IsActive;

        PrivacyCurtainService.ActiveStateChanged += OnPrivacyCurtainActiveStateChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        ApplyWatcherState();
    }

    public static void Shutdown()
    {
        if (!_isInitialized && _watcher == null && _overlayThread == null)
            return;

        _isInitialized = false;

        PrivacyCurtainService.ActiveStateChanged -= OnPrivacyCurtainActiveStateChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        StopWatcher();
        DestroyOverlayThread();
        DisposeNearMissFlushTimer();
        Interlocked.Exchange(ref _lastSessionLockSelfHealMs, long.MinValue);
        Interlocked.Exchange(ref _lastSuppressLogMs, long.MinValue);
        Interlocked.Exchange(ref _lastNearMissLogMs, long.MinValue);
        Interlocked.Exchange(ref _lastButtonDiscardLogMs, long.MinValue);
        Interlocked.Exchange(ref _lastTriggerSuccessLogMs, long.MinValue);
        lock (StateLock)
        {
            Detector.Reset();
            NearMissTracker.Clear();
            Animator.HideImmediate();
            _shrinkCooldownArmed = false;
        }
    }

    private static void ApplyWatcherState()
    {
        if (_isEnabled && _isInitialized)
        {
            EnsureOverlayThreadRunning();
            EnsureWatcherRunning();
            AppLogger.Info($"[CursorShake] 晃动放大定位光标已启用 (灵敏度={_sensitivity}, 倍数={_magnificationScale:0.#}x)");
        }
        else
        {
            StopWatcher();
            HideOverlayImmediate(CursorShakeClock.GetNowMs(), applyCooldown: false);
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

    private static void EnsureOverlayThreadRunning()
    {
        lock (OverlayLifecycleLock)
        {
            if (_overlayThread is { IsAlive: true } && _overlayDispatcher != null && !_overlayDispatcher.HasShutdownStarted)
                return;

            var readyEvent = new ManualResetEventSlim(false);
            double initialScale = _magnificationScale;

            var thread = new Thread(() =>
            {
                try
                {
                    _overlayDispatcher = Dispatcher.CurrentDispatcher;
                    var window = new CursorMagnifierWindow();
                    window.EnsureInitialized();
                    window.SetTargetScaleHint(initialScale);
                    window.PrewarmSprites();
                    _overlayWindow = window;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("[CursorShake] 初始化独立光标放大渲染线程失败", ex);
                }
                finally
                {
                    readyEvent.Set();
                }

                if (_overlayWindow == null)
                    return;

                try
                {
                    Dispatcher.Run();
                }
                catch (Exception ex)
                {
                    AppLogger.Debug($"[CursorShake] 光标放大渲染线程退出异常: {ex.Message}");
                }
                finally
                {
                    var window = _overlayWindow;
                    _overlayWindow = null;
                    window?.ForceClose();
                }
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "CursorShakeOverlay_Thread"
            };

            thread.SetApartmentState(ApartmentState.STA);
            _overlayThread = thread;
            thread.Start();

            if (readyEvent.Wait(2000))
            {
                readyEvent.Dispose();
            }
        }
    }

    private static void DestroyOverlayThread()
    {
        Thread? threadToJoin;
        lock (OverlayLifecycleLock)
        {
            Dispatcher? dispatcher = _overlayDispatcher;
            threadToJoin = _overlayThread;
            _overlayDispatcher = null;
            _overlayThread = null;

            if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                try
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                }
                catch (Exception ex)
                {
                    AppLogger.Debug($"[CursorShake] 关闭光标放大渲染线程异常: {ex.Message}");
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

    private static void OnRawMouseMove(long nowMs, int dx, int dy)
    {
        if (!_isEnabled || _isPrivacyCurtainActive)
            return;

        // 锁屏/睡眠标志自愈：若 SystemEvents.SessionUnlock 漏发，每 1000ms 最多查一次实时会话锁屏态并自动恢复
        if (_isSessionLockedOrSuspended)
        {
            long lastHealMs = Interlocked.Read(ref _lastSessionLockSelfHealMs);
            if (lastHealMs != long.MinValue && nowMs - lastHealMs < SessionLockSelfHealIntervalMs)
                return;

            Interlocked.Exchange(ref _lastSessionLockSelfHealMs, nowMs);
            if (IdleDetectionService.TryQueryIsSessionLocked() == false)
            {
                _isSessionLockedOrSuspended = false;
                lock (StateLock)
                {
                    Detector.Reset();
                    NearMissTracker.Clear();
                    _shrinkCooldownArmed = false;
                }
                DisarmNearMissFlushTimer();
                AppLogger.Info("[CursorShake] 检测到会话已解锁但漏发 SessionUnlock，已自动自愈恢复晃动定位");
            }
            else
            {
                return;
            }
        }

        // 避让 1 前置：鼠标按键按住期间（画图/拖拽/框选）直接丢弃样本，防松手误触
        if (IsAnyMouseButtonPressed())
        {
            bool hasButtonDiscardDiag;
            CursorShakeDiagnostics discardDiag = default;
            lock (StateLock)
            {
                hasButtonDiscardDiag = !Animator.IsVisible &&
                    NearMissTracker.TryConsumeOnButtonDiscard(Detector.LastDiagnostics, out discardDiag);
                Detector.DiscardSamples();
            }
            if (hasButtonDiscardDiag)
            {
                DisarmNearMissFlushTimer();
                LogButtonDiscardRateLimited(nowMs, "鼠标按键按住", discardDiag);
            }
            return;
        }

        CursorShakeSample sample;
        CursorShakeDiagnostics moveDiag;
        CursorShakeDiagnostics expiredNearMiss = default;
        bool hasExpiredNearMiss = false;
        int nearMissFlushDelayMs = 0;
        lock (StateLock)
        {
            sample = Detector.EvaluateMove(nowMs, dx, dy, Animator.IsAcceptingKeepAlive);
            moveDiag = Detector.LastDiagnostics;
            if (sample.Event == CursorShakeEvent.None)
            {
                if (Animator.IsAcceptingKeepAlive)
                {
                    if (Detector.IsRecentMotionCalm(nowMs))
                    {
                        Animator.NotifyCalmMotion(nowMs);
                    }
                }
                else if (!Animator.IsVisible)
                {
                    int maxGapMs = Detector.Parameters.MaxGapMs;
                    if (NearMissTracker.ObserveNonTrigger(nowMs, in moveDiag, maxGapMs, out expiredNearMiss, out hasExpiredNearMiss))
                    {
                        nearMissFlushDelayMs = ComputeNearMissFlushDelayMs(maxGapMs);
                    }
                }
            }
            else if (sample.Event == CursorShakeEvent.KeepAlive)
            {
                NearMissTracker.Clear();
                Animator.ExtendHold(nowMs, sample.Intensity);
                return;
            }
            else
            {
                NearMissTracker.Clear();
            }
        }

        if (sample.Event == CursorShakeEvent.None)
        {
            if (hasExpiredNearMiss)
            {
                LogNearMissRateLimited(nowMs, expiredNearMiss);
            }
            if (nearMissFlushDelayMs > 0)
            {
                ArmNearMissFlushTimer(nearMissFlushDelayMs);
            }
            return;
        }

        DisarmNearMissFlushTimer();

        // 锁外执行只读 Win32 避让检查
        if (!CanTriggerMagnifier(out IntPtr hCursor, out bool shouldDiscardSamples, out string suppressReason))
        {
            LogTriggerSuppressedRateLimited(nowMs, suppressReason, moveDiag);
            lock (StateLock)
            {
                if (shouldDiscardSamples)
                {
                    Detector.DiscardSamples();
                    NearMissTracker.Clear();
                }
                else
                {
                    // 瞬时光标隐藏（如 Windows 键入时自动隐藏指针尚未恢复）：回滚本次消费标记，下帧显现立即可触发
                    Detector.RollbackLastConsume();
                }
            }
            return;
        }

        // 防渲染线程未就绪导致 Animator 进入 Visible 态但无人驱动 Update 而永久卡死（严禁在 StateLock 内调用 EnsureOverlayThreadRunning）
        bool overlayReady = IsOverlayReady();
        if (!overlayReady)
        {
            EnsureOverlayThreadRunning();
            overlayReady = IsOverlayReady();
        }

        if (!overlayReady)
        {
            lock (StateLock)
            {
                Detector.RollbackLastConsume();
            }
            LogTriggerSuppressedRateLimited(nowMs, "渲染线程未就绪", moveDiag);
            return;
        }

        lock (StateLock)
        {
            if (!_isInitialized || !_isEnabled || _isSessionLockedOrSuspended || _isPrivacyCurtainActive ||
                Detector.IsInCooldown(nowMs))
            {
                return;
            }

            Animator.TriggerShake(nowMs, sample.Intensity);
            NearMissTracker.Clear();
            _shrinkCooldownArmed = false;
            _lastFullscreenCheckMs = nowMs;
        }

        RunOnOverlayThread(() => ActivateOverlayOnRenderThread(hCursor));
        LogTriggerSuccessRateLimited(nowMs, sample.Intensity, moveDiag);
    }

    private static bool IsOverlayReady()
    {
        lock (OverlayLifecycleLock)
        {
            return _overlayWindow != null &&
                   _overlayDispatcher != null &&
                   !_overlayDispatcher.HasShutdownStarted &&
                   !_overlayDispatcher.HasShutdownFinished;
        }
    }

    private static int ComputeNearMissFlushDelayMs(int maxGapMs) => Math.Max(220, maxGapMs + NearMissFlushExtraMs);

    private static void ArmNearMissFlushTimer(int delayMs)
    {
        lock (NearMissTimerLock)
        {
            if (!_isInitialized || !_isEnabled)
                return;

            _nearMissFlushTimer ??= new System.Threading.Timer(OnNearMissTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
            try
            {
                _nearMissFlushTimer.Change(delayMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static void DisarmNearMissFlushTimer()
    {
        lock (NearMissTimerLock)
        {
            if (_nearMissFlushTimer == null)
                return;

            try
            {
                _nearMissFlushTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static void DisposeNearMissFlushTimer()
    {
        System.Threading.Timer? timer;
        lock (NearMissTimerLock)
        {
            timer = _nearMissFlushTimer;
            _nearMissFlushTimer = null;
        }
        try
        {
            timer?.Dispose();
        }
        catch
        {
        }
    }

    private static void OnNearMissTimerCallback(object? _)
    {
        if (!_isInitialized || !_isEnabled || _isSessionLockedOrSuspended || _isPrivacyCurtainActive)
            return;

        long nowMs = CursorShakeClock.GetNowMs();
        CursorShakeDiagnostics peak;
        bool shouldLog;
        lock (StateLock)
        {
            if (Animator.IsVisible)
            {
                NearMissTracker.Clear();
                return;
            }

            int flushDelayMs = ComputeNearMissFlushDelayMs(Detector.Parameters.MaxGapMs);
            shouldLog = NearMissTracker.TryFlushIfIdle(nowMs, flushDelayMs, out peak);
        }

        if (shouldLog)
        {
            LogNearMissRateLimited(nowMs, peak);
        }
    }

    private static bool TryAcquireRateLimitSlot(ref long lastLogMsField, long nowMs, long intervalMs)
    {
        long lastLogMs = Interlocked.Read(ref lastLogMsField);
        if (lastLogMs != long.MinValue && nowMs - lastLogMs < intervalMs)
            return false;

        return Interlocked.CompareExchange(ref lastLogMsField, nowMs, lastLogMs) == lastLogMs;
    }

    private static string FormatGainSnapshot(double gain, bool hasCalibrated) =>
        hasCalibrated ? $"{gain:F2}(已校准)" : $"{gain:F2}(默认)";

    private static string FormatDiagnosticMetrics(in CursorShakeDiagnostics diag) =>
        $"轴={diag.AxisName}, 折返={diag.Reversals}/{diag.RequiredReversals}, 振荡={diag.OscillationDistance:F0}/{diag.MinOscillationDistance}, 总程={diag.TotalDistance:F0}/{diag.MinTotalDistance}, 速度={diag.SpeedPerSecond:F0}/{diag.MinOscillationSpeed}";

    private static void LogTriggerSuppressedRateLimited(long nowMs, string reason, in CursorShakeDiagnostics diag)
    {
        if (!TryAcquireRateLimitSlot(ref _lastSuppressLogMs, nowMs, SuppressLogIntervalMs))
            return;

        double gain = _watcher?.CurrentCalibrationGain ?? 1.0;
        bool hasCalibrated = _watcher?.HasCalibratedGain ?? false;
        CursorShakeSensitivity sens = _sensitivity;
        HWND fg = PInvoke.GetForegroundWindow();
        CursorShakeDiagnostics diagCopy = diag;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            string fgInfo = DescribeWindowDiagnosticSafe(fg);
            AppLogger.Info(
                $"[CursorShake] 晃动触发被避让拦截: {reason} ({FormatDiagnosticMetrics(in diagCopy)}, 灵敏度={sens}, 增益={FormatGainSnapshot(gain, hasCalibrated)}, 前台窗口={fgInfo})");
        });
    }

    private static void LogNearMissRateLimited(long nowMs, in CursorShakeDiagnostics diag)
    {
        if (!TryAcquireRateLimitSlot(ref _lastNearMissLogMs, nowMs, NearMissLogIntervalMs))
            return;

        double gain = _watcher?.CurrentCalibrationGain ?? 1.0;
        bool hasCalibrated = _watcher?.HasCalibratedGain ?? false;
        CursorShakeSensitivity sens = _sensitivity;
        HWND fg = PInvoke.GetForegroundWindow();
        CursorShakeDiagnostics diagCopy = diag;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            string fgInfo = DescribeWindowDiagnosticSafe(fg);
            AppLogger.Info(
                $"[CursorShake] 晃动未触发诊断: 原因={diagCopy.FormatFailureReasons()} ({FormatDiagnosticMetrics(in diagCopy)}, 灵敏度={sens}, 增益={FormatGainSnapshot(gain, hasCalibrated)}, 前台窗口={fgInfo})");
        });
    }

    private static void LogButtonDiscardRateLimited(long nowMs, string source, in CursorShakeDiagnostics diag)
    {
        if (!TryAcquireRateLimitSlot(ref _lastButtonDiscardLogMs, nowMs, ButtonDiscardLogIntervalMs))
            return;

        double gain = _watcher?.CurrentCalibrationGain ?? 1.0;
        bool hasCalibrated = _watcher?.HasCalibratedGain ?? false;
        CursorShakeSensitivity sens = _sensitivity;
        HWND fg = PInvoke.GetForegroundWindow();
        CursorShakeDiagnostics diagCopy = diag;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            string fgInfo = DescribeWindowDiagnosticSafe(fg);
            AppLogger.Info(
                $"[CursorShake] 按键清样丢弃晃动样本: 来源={source} ({FormatDiagnosticMetrics(in diagCopy)}, 灵敏度={sens}, 增益={FormatGainSnapshot(gain, hasCalibrated)}, 前台窗口={fgInfo})");
        });
    }

    private static void LogTriggerSuccessRateLimited(long nowMs, double intensity, in CursorShakeDiagnostics diag)
    {
        if (!TryAcquireRateLimitSlot(ref _lastTriggerSuccessLogMs, nowMs, TriggerSuccessLogIntervalMs))
            return;

        double gain = _watcher?.CurrentCalibrationGain ?? 1.0;
        bool hasCalibrated = _watcher?.HasCalibratedGain ?? false;
        CursorShakeSensitivity sens = _sensitivity;
        HWND fg = PInvoke.GetForegroundWindow();
        CursorShakeDiagnostics diagCopy = diag;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            string fgInfo = DescribeWindowDiagnosticSafe(fg);
            AppLogger.Info(
                $"[CursorShake] 晃动触发成功: {FormatDiagnosticMetrics(in diagCopy)}, 强度={intensity:F2}, 灵敏度={sens}, 增益={FormatGainSnapshot(gain, hasCalibrated)}, 前台窗口={fgInfo}");
        });
    }

    private static void ActivateOverlayOnRenderThread(IntPtr hCursor)
    {
        if (!_isInitialized || !_isEnabled || _isSessionLockedOrSuspended || _isPrivacyCurtainActive)
            return;

        CursorMagnifierFrame currentFrame;
        long uiNowMs = CursorShakeClock.GetNowMs();
        lock (StateLock)
        {
            if (!Animator.IsVisible)
                return;

            // 冷起会话重锚到渲染线程首帧时刻，保证从 1x 丝滑长出而非跨线程延迟后瞬移弹爆
            Animator.AnchorSessionStart(uiNowMs);
            currentFrame = Animator.Update(uiNowMs);
            if (currentFrame.Phase == CursorMagnifierPhase.Hidden)
            {
                if (!_shrinkCooldownArmed)
                {
                    Detector.NotifyShrinkCompleted(uiNowMs);
                    _shrinkCooldownArmed = true;
                }
                return;
            }
        }

        _overlayWindow?.BeginSession(OnRenderTick, currentFrame.Scale, currentFrame.Opacity, hCursor);
    }

    private static void OnRawMouseButtonDown(long nowMs)
    {
        bool hasButtonDiscardDiag = false;
        CursorShakeDiagnostics discardDiag = default;
        lock (StateLock)
        {
            if (Animator.IsVisible)
            {
                Animator.TriggerClickShrink(nowMs);
                Detector.NotifyShrinkCompleted(nowMs);
                NearMissTracker.Clear();
                _shrinkCooldownArmed = true;
            }
            else
            {
                hasButtonDiscardDiag = NearMissTracker.TryConsumeOnButtonDiscard(Detector.LastDiagnostics, out discardDiag);
                Detector.DiscardSamples();
            }
        }

        if (hasButtonDiscardDiag)
        {
            DisarmNearMissFlushTimer();
            LogButtonDiscardRateLimited(nowMs, "鼠标按键按下", discardDiag);
        }
    }

    private static void OnRenderTick(long nowMs)
    {
        if (!_isEnabled || _isSessionLockedOrSuspended || _isPrivacyCurtainActive)
        {
            HideOverlayImmediate(nowMs, applyCooldown: false);
            return;
        }

        bool cursorVisible = TryGetVisibleCursor(out IntPtr hCursor);
        bool shouldCheckFullscreen;
        lock (StateLock)
        {
            shouldCheckFullscreen = Animator.IsAcceptingKeepAlive && nowMs - _lastFullscreenCheckMs >= FullscreenRecheckIntervalMs;
            if (shouldCheckFullscreen)
            {
                _lastFullscreenCheckMs = nowMs;
            }
        }

        bool cursorOnFullscreenMonitor = shouldCheckFullscreen && IsCursorOnFullscreenMonitor();

        CursorMagnifierFrame frame;
        bool shouldEndSession = false;
        lock (StateLock)
        {
            bool wasAcceptingKeepAlive = Animator.IsAcceptingKeepAlive;
            if ((!cursorVisible || cursorOnFullscreenMonitor) && wasAcceptingKeepAlive)
            {
                Animator.TriggerNormalShrink(nowMs);
            }

            frame = Animator.Update(nowMs);
            if (frame.JustHidden || frame.Phase == CursorMagnifierPhase.Hidden)
            {
                // 正常缩回已在进入 Shrinking 时清空旧样本，且距停晃已过 Hold(300ms)+Shrink(220ms)=520ms：
                // 不再在正常缩回结束时清空样本或叠加 180ms 冷却黑洞，避免吞掉用户紧接着起手的新一轮晃动前 1~2 段；
                // 仅当跳帧直接从 Holding 落至 Hidden 时兜底清一次旧样本（点击快收的 180ms 冷却仍由 OnRawMouseButtonDown 保持）。
                if (wasAcceptingKeepAlive && !_shrinkCooldownArmed)
                {
                    Detector.DiscardSamples();
                }
                _shrinkCooldownArmed = false;
                shouldEndSession = true;
            }
            else if (wasAcceptingKeepAlive && frame.Phase == CursorMagnifierPhase.Shrinking)
            {
                Detector.DiscardSamples();
            }
        }

        if (shouldEndSession)
        {
            _overlayWindow?.EndSession();
            return;
        }

        _overlayWindow?.UpdateFrame(frame.Scale, frame.Opacity, hCursor, nowMs);
    }

    private static bool CanTriggerMagnifier(out IntPtr hCursor, out bool shouldDiscardSamples, out string suppressReason)
    {
        hCursor = IntPtr.Zero;
        shouldDiscardSamples = true;
        suppressReason = string.Empty;

        // 1. 鼠标按键按住避让（画图、拖拽窗口、框选绝不误触发）
        if (IsAnyMouseButtonPressed())
        {
            suppressReason = "鼠标按键按住";
            return false;
        }

        // 2. 系统光标不可见避让（FPS 视角锁定、打字自动隐藏指针；瞬时隐藏不丢弃已攒晃动样本）
        if (!TryGetVisibleCursor(out hCursor))
        {
            shouldDiscardSamples = false;
            suppressReason = "光标隐藏";
            return false;
        }

        // 3. 多屏感知全屏应用避让（仅当光标处于前台全屏应用所在同一物理显示器时避让）
        if (IsCursorOnFullscreenMonitor())
        {
            suppressReason = $"全屏避让 (前台窗口={GetForegroundWindowDiagnosticSafe()})";
            return false;
        }

        // 4. 隐私遮罩 / 锁屏 / 睡眠避让
        if (_isPrivacyCurtainActive)
        {
            suppressReason = "隐私毛玻璃遮罩开启";
            return false;
        }

        if (_isSessionLockedOrSuspended || IdleDetectionService.TryQueryIsSessionLocked() == true)
        {
            suppressReason = "系统锁屏或睡眠态";
            return false;
        }

        return true;
    }

    private static unsafe string GetForegroundWindowDiagnosticSafe() =>
        DescribeWindowDiagnosticSafe(PInvoke.GetForegroundWindow());

    private static unsafe string DescribeWindowDiagnosticSafe(HWND fg)
    {
        try
        {
            if (fg.IsNull) return "<null>/<none>";

            Span<char> buf = stackalloc char[128];
            int len = PInvoke.GetClassName(fg, buf);
            string className = len > 0 ? new string(buf[..len]) : "<empty>";

            string processName = "<unknown>";
            try
            {
                uint pid = 0;
                PInvoke.GetWindowThreadProcessId(fg, &pid);
                if (pid != 0)
                {
                    using var proc = Process.GetProcessById((int)pid);
                    processName = proc.ProcessName;
                }
                else
                {
                    processName = "<none>";
                }
            }
            catch
            {
                processName = "<unknown>";
            }

            return $"{className}/{processName}";
        }
        catch
        {
            return "<unknown>/<unknown>";
        }
    }

    private static bool IsCursorOnFullscreenMonitor()
    {
        if (PInvoke.GetCursorPos(out System.Drawing.Point pt))
        {
            return DesktopLayoutProfileManager.IsForegroundFullscreenAppAtPoint(pt.X, pt.Y);
        }
        return DesktopLayoutProfileManager.IsForegroundFullscreenApp();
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
        lock (StateLock)
        {
            Animator.HideImmediate();
            if (applyCooldown)
            {
                Detector.NotifyShrinkCompleted(nowMs);
            }
            else
            {
                Detector.Reset();
            }
            NearMissTracker.Clear();
            _shrinkCooldownArmed = false;
        }
        DisarmNearMissFlushTimer();
        RunOnOverlayThread(() => _overlayWindow?.EndSession());
    }

    private static void OnPrivacyCurtainActiveStateChanged(bool isActive)
    {
        _isPrivacyCurtainActive = isActive;
        if (!isActive)
            return;

        HideOverlayImmediate(CursorShakeClock.GetNowMs(), applyCooldown: false);
    }

    private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _isSessionLockedOrSuspended = true;
            HideOverlayImmediate(CursorShakeClock.GetNowMs(), applyCooldown: false);
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _isSessionLockedOrSuspended = false;
            lock (StateLock)
            {
                Detector.Reset();
                NearMissTracker.Clear();
                _shrinkCooldownArmed = false;
            }
            DisarmNearMissFlushTimer();
        }
    }

    private static void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _isSessionLockedOrSuspended = true;
            HideOverlayImmediate(CursorShakeClock.GetNowMs(), applyCooldown: false);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _isSessionLockedOrSuspended = IdleDetectionService.TryQueryIsSessionLocked() == true;
            lock (StateLock)
            {
                Detector.Reset();
                NearMissTracker.Clear();
                _shrinkCooldownArmed = false;
            }
            DisarmNearMissFlushTimer();
        }
    }

    private static void RunOnOverlayThread(Action action)
    {
        Dispatcher? dispatcher;
        lock (OverlayLifecycleLock)
        {
            dispatcher = _overlayDispatcher;
        }

        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(DispatcherPriority.Send, action);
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
