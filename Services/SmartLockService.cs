using System.IO;
using System.Runtime.Versioning;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Views;
using Windows.Win32;
using WpfApplication = System.Windows.Application;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 智能离席锁屏检测事件记录条目
/// </summary>
public sealed class SmartLockLogEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;

    [JsonIgnore]
    public string TimeText => Timestamp.Date == DateTime.Today
        ? Timestamp.ToString("HH:mm:ss")
        : Timestamp.ToString("MM-dd HH:mm:ss");

    public string Category { get; init; } = "巡检";
    public string CategoryBg { get; init; } = "#EFF6FF";
    public string CategoryFg { get; init; } = "#1D4ED8";
    public string Detail { get; init; } = string.Empty;
}

/// <summary>
/// 智能离席守护当前主阶段
/// </summary>
public enum SmartLockMonitorPhase
{
    IdleWaiting,
    InPresenceHolding,
    RetryBackoff
}

/// <summary>
/// 供配置窗口时间轴与主界面实时消费的只读运行态快照
/// </summary>
public sealed class SmartLockRuntimeSnapshot
{
    public bool IsEnabled { get; init; }
    public SmartLockProtectionState ProtectionState { get; init; }
    public DateTime? PauseUntilUtc { get; init; }
    public TimeSpan? PauseRemaining { get; init; }
    public bool IsSessionLocked { get; init; }
    public bool IsSuspended { get; init; }
    public bool OwnerVerifyEnabled { get; init; }
    public bool IsOwnerVerificationActive { get; init; }
    public bool VerifyOnInputAfterIdle { get; init; }
    public bool PrivacyCurtainEnabled { get; init; }
    public bool IsCheckingCamera { get; init; }
    public bool IsCountingDown { get; init; }
    public bool IsSilentCountdown { get; init; }
    public bool IsSilentVerifyShieldFlipActive { get; init; }
    public bool IsCountdownAutoPolling { get; init; }
    public bool CountdownRequiresOwner { get; init; }
    public bool CountdownIsWakePrompt { get; init; }
    public int RemainingCountdownSeconds { get; init; }
    public string CheckingDescription { get; init; } = string.Empty;
    public SmartLockMonitorPhase Phase { get; init; }
    public uint CurrentIdleSeconds { get; init; }
    public SmartLockTimingConfig TimingConfig { get; init; }
    public SmartLockTimingPreset ActivePreset { get; init; }
    public int InputAlertIdleSeconds { get; init; }
    public int DefaultIdleThresholdSeconds { get; init; }
    public int DefaultRecheckIntervalSeconds { get; init; }
    public int MaxRecheckBackoffSeconds { get; init; }
    public int BackoffTriggerConfirmations { get; init; }
    public int EffectiveRecheckIntervalSeconds { get; init; }
    public int NextBackoffStepSeconds { get; init; }
    public bool IsBackoffConfiguredActive { get; init; }
    public bool IsRecheckBackoffActive { get; init; }
    public bool IsAtBackoffCap { get; init; }
    public int ConsecutiveSoloOwnerConfirmations { get; init; }
    public bool LastPresenceHadMultiNearFaces { get; init; }
    public bool IsWakeInputAlertArmed { get; init; }
    public bool IsInPostCameraVerifyTrustWindow { get; init; }
    public int SecondsUntilWakeInputAlert { get; init; }
    public uint SecondsUntilNextScheduledCheck { get; init; }
    public DateTime? EstimatedNextScheduledCheckUtc { get; init; }
    public int CountdownSeconds { get; init; }
    public string? DegradedReason { get; init; }
    public IReadOnlyList<SmartLockTimingNotice> ValidationNotices { get; init; } = [];
}

/// <summary>
/// 运行时外部边界钩子（生产环境默认直连真实 Win32/WinRT/WPF/ONNX/磁盘组件；自动化测试可注入虚拟时钟、虚拟键鼠与脚本化摄像头，100% 驱动真实状态机代码路径）
/// </summary>
internal sealed class SmartLockRuntimeHooks
{
    public delegate bool TryGetLastInputTickDelegate(out uint tick);

    public delegate Task<FaceDetectionResult> DetectPresenceDelegate(
        string? preferredDeviceId,
        bool includePreviewImage,
        CancellationToken cancellationToken,
        bool verifyOwner,
        double ownerSimilarityThreshold,
        bool captureStrangerEvidence);

    public delegate Task<CountdownMonitorResult> MonitorPresenceUntilDeadlineDelegate(
        DateTime deadlineUtc,
        string? preferredDeviceId,
        bool verifyOwner,
        double ownerSimilarityThreshold,
        bool captureStrangerEvidence,
        double manualStrangerInstantLockMaxSimilarity,
        int pollIntervalMs,
        SemaphoreSlim? manualTriggerSignal,
        Action<CountdownPollUpdate>? onSampleEvaluated,
        CancellationToken cancellationToken);

    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
    public Func<uint> TickCount { get; init; } = () => (uint)Environment.TickCount;
    public Func<int, CancellationToken, Task> DelayAsync { get; init; } = Task.Delay;
    public TryGetLastInputTickDelegate TryGetLastInputTick { get; init; } = IdleDetectionService.TryGetLastInputTick;
    public Func<bool?> QueryIsSessionLocked { get; init; } = IdleDetectionService.TryQueryIsSessionLocked;
    public Func<bool> IsOwnerModelAvailable { get; init; } = () => FaceOwnerRecognitionService.IsModelAvailable;
    public Func<int> GetEnrolledSampleCount { get; init; } = () => FaceOwnerRecognitionService.EnrolledSampleCount;
    public DetectPresenceDelegate DetectPresenceAsync { get; init; } = CameraFaceDetectionService.DetectPresenceAsync;
    public MonitorPresenceUntilDeadlineDelegate MonitorPresenceUntilDeadlineAsync { get; init; } = CameraFaceDetectionService.MonitorPresenceUntilDeadlineAsync;
    public Func<bool> LockWorkStation { get; init; } = () => PInvoke.LockWorkStation();
    public Func<bool> IsCurtainActive { get; init; } = () => PrivacyCurtainService.IsActive;
    public Func<bool> IsCurtainHoldingForLock { get; init; } = () => PrivacyCurtainService.IsHoldingForLock;
    public Action<bool, bool, int, string?> ShowCurtainCountdown { get; init; } = PrivacyCurtainService.ShowCountdown;
    public Action<int, string?> UpdateCurtainCountdown { get; init; } = PrivacyCurtainService.UpdateCountdown;
    public Action<string, string, string> ShowCurtainVerifying { get; init; } = PrivacyCurtainService.ShowVerifying;
    public Action HoldCurtainUntilSystemLocked { get; init; } = () => PrivacyCurtainService.HoldUntilSystemLocked();
    public Action DismissCurtainWithFade { get; init; } = () => PrivacyCurtainService.DismissWithFade();
    public Action ForceCloseCurtainImmediate { get; init; } = PrivacyCurtainService.ForceCloseImmediate;
    public bool SuppressBannerWindow { get; init; }
    public Action<Action> DispatchToUi { get; init; } = action =>
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher == null) return;
        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.InvokeAsync(action);
        }
    };
    public bool PersistSettingsAndHistoryToDisk { get; init; } = true;
    public Action<StrangerEvidenceFrame, string, double, double>? CaptureIntruderEvidence { get; init; } =
        (ev, scene, sim, threshold) => IntruderEvidenceService.EnqueueCapture(ev.BgraPixels, ev.Width, ev.Height, ev.Faces, scene, sim, threshold);

    public static SmartLockRuntimeHooks Production { get; } = new();
}

/// <summary>
/// 智能离席自动锁屏与主人 1:1 认主核心调度服务：
/// 1. 250ms 级 GetLastInputInfo 键鼠时间戳监测 + 虚拟空闲基线（兼容指纹/Windows Hello 解锁与睡眠唤醒）；
/// 2. 支持“基础有人/无人模式”与“本地 ONNX 1:1 主人认主模式”无缝切换；
/// 3. 双触发防绕过状态机：
///    - 触发 A（空闲后动键鼠即时验主）：空闲达警戒阈值后突然有人动鼠标/键盘，立刻静默核验操作者是否为原主人，非主人直接瞬锁；
///    - 触发 B（定时空闲巡检与倒计时防绕过）：巡检发现非主人偷看直接瞬锁；倒计时期间动键鼠/点按钮必须验明为原主人才允许取消锁屏。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class SmartLockService
{
    private static SmartLockRuntimeHooks _hooks = SmartLockRuntimeHooks.Production;
    private static DispatcherTimer? _monitorTimer;
    private static DispatcherTimer? _unlockNotifyTimer;
    private static bool _isInitialized;
    private static bool _isShuttingDown;

    private static SmartLockProtectionState _protectionState = SmartLockProtectionState.Guarding;
    private static DateTime? _pauseUntilUtc;
    private static DateTime? _pauseStartedUtc;
    private static readonly object DegradedReasonLock = new();
    private static string? _degradedReason;
    private static DateTime _lastMonitorLoopTickUtc = DateTime.MinValue;
    private static long _guardStatusSequence;
    private static int _countdownSeconds = 5;
    private static string _cameraDeviceId = string.Empty;

    // 认主模式与进阶隐私防护配置
    private static bool _ownerVerifyEnabled;
    private static bool _verifyOnInputAfterIdle = true;
    private static double _ownerSimilarityThreshold = 0.45;
    private static bool _strictNoFaceOnInput;
    private static bool _privacyCurtainEnabled = true;
    private static bool _intruderCaptureEnabled;

    // 纯逻辑时间策略与状态转移内核（统一持有 4 项核心时间配置、退避连击、在岗阶段、信任窗口与空闲基线）
    private static readonly SmartLockTimingTracker _timing = new();
    private static SmartLockTimingConfig? _savedCustomTimingConfig;

    private const int WakeNoFaceBufferSeconds = 5;
    internal const int StrictWakeNoFaceReviewSeconds = 3;
    private const int CurrentSmartLockSafetySchemaVersion = 2;

    internal const int WakeInputCurtainMinDelayMs = 500;
    internal const int WakeInputCurtainDefaultDelayMs = 800;
    internal const int WakeInputCurtainMaxDelayMs = 1500;
    private const int WakeInputCurtainHeadroomMs = 200;

    private static double _typicalOwnerVerifyMs;

    private static void RecordOwnerVerifyElapsedMs(long elapsedMs)
    {
        if (elapsedMs < 100 || elapsedMs > 3000) return;
        _typicalOwnerVerifyMs = _typicalOwnerVerifyMs <= 0
            ? elapsedMs
            : (_typicalOwnerVerifyMs * 0.75 + elapsedMs * 0.25);
    }

    internal static int GetEffectiveWakeCurtainDelayMs()
    {
        if (_typicalOwnerVerifyMs <= 0) return WakeInputCurtainDefaultDelayMs;
        return Math.Clamp(
            (int)Math.Round(_typicalOwnerVerifyMs + WakeInputCurtainHeadroomMs),
            WakeInputCurtainMinDelayMs,
            WakeInputCurtainMaxDelayMs);
    }

    /// <summary>
    /// 多屏毛玻璃隐私罩倒计时期间的自动核验轮询间隔（1 秒）
    /// </summary>
    private const int CurtainCountdownAutoPollIntervalMs = 1000;

    /// <summary>
    /// 动键鼠验主时，若检出人脸相似度处于 [0.20, 阈值) 区间（常见于本人抬头看副屏/托腮/偏暗），在毛玻璃遮屏保护下给予 5 秒转头核验缓冲；
    /// 若相似度 &lt; 0.20（真陌生人典型分布为 -0.05~0.15），则跳过缓冲直接瞬锁。
    /// </summary>
    private const double AmbiguousOwnerPoseMinSimilarity = 0.20;

    /// <summary>
    /// 判定为高置信“非主人入侵”并触发红标【陌生人拦截】及托盘红色入侵报警的最高相似度上限（0.32）：
    /// MobileFaceNet 特征空间中真陌生人相似度通常在 -0.05~0.25；而 [0.32, 阈值)（如阈值 0.55 时的 0.35~0.54）
    /// 绝大多数为原主人看副屏、大角度侧脸或夜间光线变化未在缓冲期内转正。
    /// 对 [0.32, 阈值) 区间仍严格执行系统锁屏并保存抓拍图（场景标注为“姿态未确认 (相似度 &lt; 阈值)”供主人回看识别角度），但默认标为已读不弹出红色托盘入侵警告。
    /// </summary>
    private const double ConfirmedStrangerMaxSimilarity = 0.32;

    private static double GetConfirmedStrangerMaxSimilarity() =>
        Math.Min(ConfirmedStrangerMaxSimilarity, _ownerSimilarityThreshold - 0.05);

    private static bool IsConfirmedStrangerSimilarity(double similarity) =>
        similarity < GetConfirmedStrangerMaxSimilarity();

    private static string FormatPoseUnconfirmedScene(double similarity) =>
        $"姿态未确认 ({similarity:F2} < {_ownerSimilarityThreshold:F2})";

    private enum CameraCheckKind
    {
        None,
        ScheduledBasicCheck,
        ScheduledOwnerCheck,
        WakeInputOwnerVerify,
        CountdownCancelOwnerVerify,
        CountdownAutoPollVerify,
        FinalCountdownVerify
    }

    internal enum ProtectionTransitionTrigger
    {
        Startup,
        ManualPause,
        ManualResume,
        AutoExpired
    }

    private static bool _isSessionLocked;
    private static bool _isSuspended;
    private static DateTime _lastSessionLockedUtc = DateTime.MinValue;
    private static DateTime _lastLockInitiatedUtc = DateTime.MinValue;
    private static DateTime _lastSessionLockPollUtc = DateTime.MinValue;
    private static bool _isCheckingCamera;
    private static CameraCheckKind _currentCheckKind = CameraCheckKind.None;
    private static bool _isCurrentCheckPauseExpiry;
    private static DateTime _scheduledCheckStartedUtc = DateTime.MinValue;

    private static bool _isCountingDown;
    private static bool _isSilentScheduledCountdown;
    private static bool _isSilentVerifyShieldFlipActive;
    private static bool _countdownRequiresOwner;
    private static bool _countdownIsWakePrompt;
    private static bool _pendingCountdownInputVerify;
    private static bool _pendingCurtainAutoVerify;
    private static bool _countdownInputOccurredDuringAutoVerify;
    private static string? _countdownDynamicHint;
    private static SemaphoreSlim? _curtainAutoVerifyManualSignal;
    private static int _remainingCountdownSeconds;
    private static DateTime _countdownDeadlineUtc = DateTime.MinValue;
    private static DateTime _lastCountdownInputVerifyUtc = DateTime.MinValue;
    private static StrangerEvidenceFrame? _pendingCountdownStrangerEvidence;
    private static double _pendingCountdownStrangerSimilarity = -1.0;
    private static string _pendingCountdownStrangerScene = string.Empty;
    private static StrangerEvidenceFrame? _pendingCountdownPoseEvidence;
    private static double _pendingCountdownPoseSimilarity = -1.0;

    // 并发保护与陈旧结果丢弃代数
    private static long _operationGeneration;
    private static long _activeCheckId;
    private static CancellationTokenSource? _checkCts;
    private static int _interactiveCameraOpCount;

    private static string _liveStatusText = "守护启动中";
    private static string _lastCheckSummary = "尚未执行检测";

    private const int MaxHistoryLogCount = 200;
    private static readonly string HistoryLogFilePath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "smartlock_history.json");
    private static readonly object HistoryFileLock = new();
    private static readonly JsonSerializerOptions HistoryJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private static SmartLockCountdownBanner? _countdownBanner;
    private static SmartLockConfigWindow? _configWindow;
    private static readonly List<SmartLockLogEntry> _historyLogs = [];
    private static long _logVersion;

    /// <summary>
    /// 关键状态、配置或事件日志变化时触发（供主界面勾选态、托盘菜单与配置窗口订阅）
    /// </summary>
    public static event Action? StateChanged;

    /// <summary>
    /// 空闲读数变化时触发（仅在展示文本确实变化时触发，避免 250ms 轮询导致多余重绘）
    /// </summary>
    public static event Action? StatusTicked;

    /// <summary>
    /// 用户解锁返回桌面时，若离席期间产生了未读非主人入侵抓拍留证则触发（参数：未读条数）
    /// </summary>
    public static event Action<int>? UnreadIntruderDetectedOnUnlock;

    public static bool IsEnabled => IsProtectionActive;

    public static bool IsProtectionActive => _protectionState == SmartLockProtectionState.Guarding;

    public static SmartLockProtectionState ProtectionState => _protectionState;

    public static DateTime? PauseUntilUtc => _pauseUntilUtc;

    public static DateTime? PauseStartedUtc => _pauseStartedUtc;

    public static TimeSpan? PauseRemaining => GetPauseRemaining(_hooks.UtcNow());

    public static string? DegradedReason => GetDegradedReason();

    private static string? GetDegradedReason()
    {
        lock (DegradedReasonLock)
        {
            return _degradedReason;
        }
    }

    internal static void NotifyManualCameraCheckResult(FaceDetectionResult result)
    {
        if (result == null || result.IsCanceled) return;
        if (result.IsSuccess && result.IsOwnerMatched)
        {
            RecordOwnerVerifyElapsedMs(result.ElapsedMilliseconds);
        }
        UpdateDegradedReasonFromResult(result);
    }

    public static bool PauseProtection(TimeSpan duration) =>
        TransitionTo(SmartLockProtectionState.Paused, duration, ProtectionTransitionTrigger.ManualPause);

    public static bool ResumeProtection() =>
        TransitionTo(SmartLockProtectionState.Guarding, null, ProtectionTransitionTrigger.ManualResume);

    public static SmartLockGuardStatus GetGuardStatus()
    {
        DateTime nowUtc = _hooks.UtcNow();
        DateTime lastMonitorLoopTickUtc = _lastMonitorLoopTickUtc;
        bool selfCheckPassed = _isInitialized &&
            !_isShuttingDown &&
            lastMonitorLoopTickUtc != DateTime.MinValue &&
            nowUtc >= lastMonitorLoopTickUtc &&
            nowUtc - lastMonitorLoopTickUtc <= TimeSpan.FromSeconds(SmartLockGuardLimits.MonitorLoopTimeoutSeconds);

        return new SmartLockGuardStatus
        {
            Sequence = Interlocked.Increment(ref _guardStatusSequence),
            HeartbeatUtc = nowUtc,
            MonitorLoopLastTickUtc = lastMonitorLoopTickUtc,
            ProcessId = Environment.ProcessId,
            ProtectionState = _protectionState,
            PauseStartedUtc = _pauseStartedUtc,
            PauseUntilUtc = _pauseUntilUtc,
            SelfCheckPassed = selfCheckPassed,
            DegradedReason = GetDegradedReason(),
            ExplicitShutdown = _isShuttingDown,
            IsAttentionVerifying = _isCountingDown &&
                                   _isSilentScheduledCountdown &&
                                   _isSilentVerifyShieldFlipActive &&
                                   IsProtectionActive &&
                                   !_isSessionLocked &&
                                   !_isSuspended
        };
    }

    private static TimeSpan? GetPauseRemaining(DateTime nowUtc)
    {
        if (_protectionState != SmartLockProtectionState.Paused || !_pauseUntilUtc.HasValue)
        {
            return null;
        }

        TimeSpan remaining = _pauseUntilUtc.Value - nowUtc;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// 启动规范化（安全收敛）：无论旧配置为何值，运行态一律进入 Guarding，暂停不持久化；
    /// 原 SmartLockEnabled 语义保持不变，仅规范化为开启基线 true，并升级一次性安全架构版本号。
    /// </summary>
    internal static void NormalizeSafetySettingsOnStartup(AppSettingsModel settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.SmartLockEnabled = true;
        settings.SmartLockSafetySchemaVersion = CurrentSmartLockSafetySchemaVersion;
    }

    private static void SetDegradedReason(string? next)
    {
        string? normalizedNext = string.IsNullOrWhiteSpace(next) ? null : next;
        string? prev;
        lock (DegradedReasonLock)
        {
            prev = _degradedReason;
            if (string.Equals(prev, normalizedNext, StringComparison.Ordinal))
            {
                return;
            }
            _degradedReason = normalizedNext;
        }

        if (normalizedNext == null)
        {
            AppLogger.Info($"[SmartLock] 保护退化已恢复清除 (原原因: {prev})");
        }
        else
        {
            AppLogger.Warn($"[SmartLock] 进入保护退化: {normalizedNext}");
        }

        var handlers = StateChanged;
        if (handlers == null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[SmartLock] 保护退化状态变更通知订阅者异常（已隔离，不影响安全锁屏判定）", ex);
            }
        }
    }

    /// <summary>
    /// 依据最近一次摄像头检测结果更新“保护退化”原因；检测成功即清除退化标记，任何失败都只进入退化而非永久关闭。
    /// </summary>
    private static void UpdateDegradedReasonFromResult(FaceDetectionResult result)
    {
        if (result.IsCanceled) return;

        string? next;
        if (result.IsSuccess)
        {
            next = null;
        }
        else if (result.IsCameraHardwareMissing)
        {
            next = "摄像头硬件缺失或已断开，离席检测能力退化";
        }
        else if (result.IsCameraObstructed)
        {
            next = "摄像头画面全黑或被遮挡，离席检测能力退化";
        }
        else if (result.IsCameraBusy)
        {
            next = "摄像头被其他应用独占占用，离席检测暂时不可用";
        }
        else
        {
            string message = string.IsNullOrWhiteSpace(result.Message) ? "未知检测错误" : result.Message;
            next = $"摄像头检测失败，离席检测能力退化: {message}";
        }

        SetDegradedReason(next);
    }

    public static SmartLockTimingConfig TimingConfig => _timing.Config;
    public static SmartLockTimingPreset ActiveTimingPreset => _timing.Config.MatchPreset();
    public static SmartLockTimingConfig? SavedCustomTimingConfig => _savedCustomTimingConfig;
    public static bool HasSavedCustomTiming => _savedCustomTimingConfig.HasValue;

    private static void RecordCustomTimingIfCustom(SmartLockTimingConfig config)
    {
        if (config.MatchPreset() == SmartLockTimingPreset.Custom)
        {
            _savedCustomTimingConfig = config;
        }
    }

    /// <summary>
    /// 原子应用一键场景策略预设（办公均衡 / 高敏隐私 / 观影低打扰 / 已保存的自定义方案），受认主待验期防绕过保护
    /// </summary>
    public static bool ApplyTimingPreset(SmartLockTimingPreset preset)
    {
        if (BlockSensitiveActionIfPending("认主核验/倒计时/警戒待验进行中，已阻止切换守护策略预设"))
        {
            return false;
        }

        SmartLockTimingConfig targetConfig;
        if (preset == SmartLockTimingPreset.Custom)
        {
            if (!_savedCustomTimingConfig.HasValue)
            {
                return false;
            }
            targetConfig = _savedCustomTimingConfig.Value.WithBackoffTriggerConfirmations(_timing.Config.BackoffTriggerConfirmations);
        }
        else
        {
            targetConfig = SmartLockTimingConfig.FromPreset(preset, _timing.Config.BackoffTriggerConfirmations);
        }

        if (_timing.Config == targetConfig)
        {
            StateChanged?.Invoke();
            return true;
        }

        CancelPendingCameraCheck();
        CancelCountdown("切换场景策略预设", logCancel: false);
        _operationGeneration++;
        _timing.ApplyConfig(
            targetConfig,
            _hooks.TickCount(),
            TryPeekSystemInputTick(),
            currentIdleSeconds: 0,
            isOwnerVerificationActive: IsOwnerVerificationActive,
            resetBaseline: true);
        RecordCustomTimingIfCustom(targetConfig);
        SaveSettings();
        UpdateLiveStatusText(0);

        string presetName = SmartLockTimingConfig.GetPresetDisplayName(preset);
        string backoffDesc = targetConfig.MaxRecheckBackoffSeconds <= 0
            ? "退避关闭"
            : $"退避≤{targetConfig.MaxRecheckBackoffSeconds}s";
        AddHistoryLog(
            "策略预设",
            "#EFF6FF",
            "#1D4ED8",
            $"已切换为「{presetName}」策略（警戒 {targetConfig.InputAlertIdleSeconds}s · 首检 {targetConfig.IdleThresholdSeconds}s · 复检 {targetConfig.RecheckIntervalSeconds}s · {backoffDesc}）");
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// 原子应用并保存用户自定义的 4 项时间参数组合（单次持久化与日志记录，受认主待验期防绕过保护）
    /// </summary>
    public static bool ApplyCustomTiming(SmartLockTimingConfig customConfig)
    {
        if (BlockSensitiveActionIfPending("认主核验/倒计时/警戒待验进行中，已阻止应用自定义守护策略"))
        {
            return false;
        }

        var normalized = customConfig.WithBackoffTriggerConfirmations(_timing.Config.BackoffTriggerConfirmations);
        bool idleChanged = _timing.Config.IdleThresholdSeconds != normalized.IdleThresholdSeconds;
        bool anythingChanged = _timing.Config != normalized;

        RecordCustomTimingIfCustom(normalized);

        if (!anythingChanged)
        {
            SaveSettings();
            StateChanged?.Invoke();
            return true;
        }

        uint curIdle = PeekEffectiveIdleSeconds();
        if (idleChanged)
        {
            CancelPendingCameraCheck();
            CancelCountdown("应用自定义守护策略", logCancel: false);
            _operationGeneration++;
        }

        _timing.ApplyConfig(
            normalized,
            _hooks.TickCount(),
            TryPeekSystemInputTick(),
            currentIdleSeconds: idleChanged ? 0u : curIdle,
            isOwnerVerificationActive: IsOwnerVerificationActive,
            resetBaseline: idleChanged);
        SaveSettings();
        UpdateLiveStatusText(idleChanged ? 0u : curIdle);

        string matchedName = SmartLockTimingConfig.GetPresetDisplayName(normalized.MatchPreset());
        string backoffDesc = normalized.MaxRecheckBackoffSeconds <= 0
            ? "退避关闭"
            : $"退避≤{normalized.MaxRecheckBackoffSeconds}s";
        AddHistoryLog(
            "自定义策略",
            "#EFF6FF",
            "#1D4ED8",
            $"已保存并应用「{matchedName}」策略（警戒 {normalized.InputAlertIdleSeconds}s · 首检 {normalized.IdleThresholdSeconds}s · 复检 {normalized.RecheckIntervalSeconds}s · {backoffDesc}）");
        StateChanged?.Invoke();
        return true;
    }

    public static int IdleThresholdSeconds
    {
        get => _timing.Config.IdleThresholdSeconds;
        set
        {
            int clamped = SmartLockTimingConfig.ClampIdleThreshold(value);
            if (_timing.Config.IdleThresholdSeconds != clamped)
            {
                if (BlockSensitiveActionIfPending())
                {
                    return;
                }

                CancelPendingCameraCheck();
                CancelCountdown("修改空闲阈值", logCancel: false);
                _operationGeneration++;
                var updated = _timing.Config.WithIdleThreshold(clamped);
                _timing.ApplyConfig(
                    updated,
                    _hooks.TickCount(),
                    TryPeekSystemInputTick(),
                    currentIdleSeconds: 0,
                    isOwnerVerificationActive: IsOwnerVerificationActive,
                    resetBaseline: true);
                RecordCustomTimingIfCustom(updated);
                SaveSettings();
                UpdateLiveStatusText(0);
                StateChanged?.Invoke();
            }
        }
    }

    public static int RecheckIntervalSeconds
    {
        get => _timing.Config.RecheckIntervalSeconds;
        set
        {
            int clamped = SmartLockTimingConfig.ClampRecheckInterval(value);
            if (_timing.Config.RecheckIntervalSeconds != clamped)
            {
                if (BlockSensitiveActionIfPending())
                {
                    return;
                }
                uint curIdle = PeekEffectiveIdleSeconds();
                var updated = _timing.Config.WithRecheckInterval(clamped);
                _timing.ApplyConfig(
                    updated,
                    _hooks.TickCount(),
                    TryPeekSystemInputTick(),
                    currentIdleSeconds: curIdle,
                    isOwnerVerificationActive: IsOwnerVerificationActive,
                    resetBaseline: false);
                RecordCustomTimingIfCustom(updated);
                SaveSettings();
                UpdateLiveStatusText(curIdle);
                StateChanged?.Invoke();
            }
        }
    }

    /// <summary>
    /// 认主模式下在岗保持复检平滑退避上限（秒；0 表示关闭退避，非 0 范围 15~3600 秒）
    /// </summary>
    public static int MaxRecheckBackoffSeconds
    {
        get => _timing.Config.MaxRecheckBackoffSeconds;
        set
        {
            int clamped = SmartLockTimingConfig.ClampMaxRecheckBackoff(value);
            if (_timing.Config.MaxRecheckBackoffSeconds != clamped)
            {
                if (BlockSensitiveActionIfPending())
                {
                    return;
                }
                uint curIdle = PeekEffectiveIdleSeconds();
                var updated = _timing.Config.WithMaxRecheckBackoff(clamped);
                _timing.ApplyConfig(
                    updated,
                    _hooks.TickCount(),
                    TryPeekSystemInputTick(),
                    currentIdleSeconds: curIdle,
                    isOwnerVerificationActive: IsOwnerVerificationActive,
                    resetBaseline: false);
                RecordCustomTimingIfCustom(updated);
                SaveSettings();
                UpdateLiveStatusText(curIdle);
                StateChanged?.Invoke();
            }
        }
    }

    /// <summary>
    /// 触发在岗复检平滑退避所需的连续独处认主确认次数（默认 2 次，范围 1~10）
    /// </summary>
    public static int BackoffTriggerConfirmations
    {
        get => _timing.Config.BackoffTriggerConfirmations;
        set
        {
            int clamped = SmartLockTimingConfig.ClampBackoffTriggerConfirmations(value);
            if (_timing.Config.BackoffTriggerConfirmations != clamped)
            {
                if (BlockSensitiveActionIfPending())
                {
                    return;
                }
                uint curIdle = PeekEffectiveIdleSeconds();
                _timing.ApplyConfig(
                    _timing.Config.WithBackoffTriggerConfirmations(clamped),
                    _hooks.TickCount(),
                    TryPeekSystemInputTick(),
                    currentIdleSeconds: curIdle,
                    isOwnerVerificationActive: IsOwnerVerificationActive,
                    resetBaseline: false);
                SaveSettings();
                UpdateLiveStatusText(curIdle);
                StateChanged?.Invoke();
            }
        }
    }

    public static int CountdownSeconds
    {
        get => _countdownSeconds;
        set
        {
            int clamped = Math.Clamp(value, 0, 60);
            if (_countdownSeconds != clamped)
            {
                if (BlockSensitiveActionIfPending())
                {
                    return;
                }
                _countdownSeconds = clamped;
                SaveSettings();
                StateChanged?.Invoke();
            }
        }
    }

    public static string CameraDeviceId
    {
        get => _cameraDeviceId;
        set
        {
            string normalized = value ?? string.Empty;
            if (_cameraDeviceId != normalized)
            {
                if (BlockSensitiveActionIfPending("认主核验/倒计时/警戒待验进行中，已阻止切换摄像头设备"))
                {
                    return;
                }
                _cameraDeviceId = normalized;
                SaveSettings();
                StateChanged?.Invoke();
            }
        }
    }

    public static bool OwnerVerifyEnabled
    {
        get => _ownerVerifyEnabled;
        set
        {
            if (_ownerVerifyEnabled != value)
            {
                if (!value && BlockSensitiveActionIfPending("认主核验/倒计时/警戒待验进行中，已阻止直接关闭主人认主模式"))
                {
                    return;
                }

                _ownerVerifyEnabled = value;
                CancelPendingCameraCheck();
                CancelCountdown("切换认主模式", logCancel: false);
                ResetEffectiveIdleBaseline(clearOwnerVerifyTrust: true);
                if (value && IsProtectionActive && IsOwnerVerificationActive && _hooks.PersistSettingsAndHistoryToDisk)
                {
                    FaceOwnerRecognitionService.WarmupSessionsInBackground();
                }
                SaveSettings();
                UpdateLiveStatusText(0);
                AddHistoryLog(
                    value ? "认主开启" : "认主关闭",
                    value ? "#DCFCE7" : "#F1F5F9",
                    value ? "#15803D" : "#64748B",
                    value
                        ? (IsOwnerVerificationActive
                            ? $"已启用本地 ONNX 主人 1:1 认主模式（已录入 {FaceOwnerRecognitionService.EnrolledSampleCount} 个样本，相似度阈值 {_ownerSimilarityThreshold:F2}）"
                            : "已勾选主人认主模式（请先录入主人人脸样本后正式生效）")
                        : "已切换回基础人脸在岗检测模式");
                StateChanged?.Invoke();
            }
        }
    }

    public static bool VerifyOnInputAfterIdle
    {
        get => _verifyOnInputAfterIdle;
        set
        {
            if (_verifyOnInputAfterIdle != value)
            {
                if (BlockSensitiveActionIfPending())
                {
                    return;
                }
                _verifyOnInputAfterIdle = value;
                SaveSettings();
                UpdateLiveStatusText(PeekEffectiveIdleSeconds());
                StateChanged?.Invoke();
            }
        }
    }

    public static int InputAlertIdleSeconds
    {
        get => _timing.Config.InputAlertIdleSeconds;
        set
        {
            int clamped = SmartLockTimingConfig.ClampInputAlertIdle(value);
            if (_timing.Config.InputAlertIdleSeconds != clamped)
            {
                if (BlockSensitiveActionIfPending())
                {
                    return;
                }
                uint curIdle = PeekEffectiveIdleSeconds();
                var updated = _timing.Config.WithInputAlertIdle(clamped);
                _timing.ApplyConfig(
                    updated,
                    _hooks.TickCount(),
                    TryPeekSystemInputTick(),
                    currentIdleSeconds: curIdle,
                    isOwnerVerificationActive: IsOwnerVerificationActive,
                    resetBaseline: false);
                RecordCustomTimingIfCustom(updated);
                SaveSettings();
                UpdateLiveStatusText(curIdle);
                StateChanged?.Invoke();
            }
        }
    }

    public static double OwnerSimilarityThreshold
    {
        get => _ownerSimilarityThreshold;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 2), 0.25, 0.80);
            if (Math.Abs(_ownerSimilarityThreshold - clamped) > 0.001)
            {
                if (BlockSensitiveActionIfPending("认主核验/倒计时/警戒待验进行中，已阻止修改相似度阈值"))
                {
                    return;
                }
                _ownerSimilarityThreshold = clamped;
                SaveSettings();
                StateChanged?.Invoke();
            }
        }
    }

    public static bool StrictNoFaceOnInput
    {
        get => _strictNoFaceOnInput;
        set
        {
            if (_strictNoFaceOnInput != value)
            {
                if (BlockSensitiveActionIfPending())
                {
                    return;
                }
                _strictNoFaceOnInput = value;
                SaveSettings();
                StateChanged?.Invoke();
            }
        }
    }

    public static bool PrivacyCurtainEnabled
    {
        get => _privacyCurtainEnabled;
        set
        {
            if (_privacyCurtainEnabled != value)
            {
                if (BlockSensitiveActionIfPending("认主核验/倒计时/警戒待验进行中，已阻止修改隐私毛玻璃罩开关"))
                {
                    return;
                }
                _privacyCurtainEnabled = value;
                SaveSettings();
                AddHistoryLog(
                    value ? "遮罩开启" : "遮罩关闭",
                    value ? "#EFF6FF" : "#F1F5F9",
                    value ? "#1D4ED8" : "#64748B",
                    value
                        ? "已开启多屏隐私毛玻璃罩（动键鼠先静默认主，自适应 0.5~1.5s 延迟内认出主人零遮罩、超时立刻弹罩兜底；定时巡检暗光/侧脸/暂无人先静默复核并以盾牌翻转提示，发现明确非主人/动键鼠/锁屏前立即遮屏）"
                        : "已关闭隐私毛玻璃罩，倒计时将使用顶部悬浮提示条");
                StateChanged?.Invoke();
            }
        }
    }

    public static bool IntruderCaptureEnabled
    {
        get => _intruderCaptureEnabled;
        set
        {
            if (_intruderCaptureEnabled != value)
            {
                if (BlockSensitiveActionIfPending("认主核验/倒计时/警戒待验进行中，已阻止修改入侵抓拍留证开关"))
                {
                    return;
                }
                _intruderCaptureEnabled = value;
                SaveSettings();
                AddHistoryLog(
                    value ? "开启留证" : "关闭留证",
                    value ? "#EFF6FF" : "#F1F5F9",
                    value ? "#1D4ED8" : "#64748B",
                    value
                        ? $"已开启非主人入侵抓拍留证（仅拦截非主人时保存红框证据图，最多循环保留 {IntruderEvidenceService.MaxStoredRecords} 张）"
                        : "已关闭非主人入侵抓拍留证（拦截时不再落盘保存图片）");
                StateChanged?.Invoke();
            }
        }
    }

    /// <summary>
    /// 当前是否满足“主人 1:1 认主模式”正式生效条件（已开启开关 + ONNX 模型就绪 + 至少已录入 1 个主人样本）
    /// </summary>
    public static bool IsOwnerVerificationActive =>
        _ownerVerifyEnabled &&
        _hooks.IsOwnerModelAvailable() &&
        _hooks.GetEnrolledSampleCount() > 0;

    /// <summary>
    /// 当前是否处于“警戒已武装且尚未完成本次主人核验”状态：
    /// 统一委托 SmartLockTimingPolicy 判定，堵死空闲满警戒时长后到下一次 250ms 定时器 Tick 之间的极短抢点窗口。
    /// </summary>
    public static bool IsAlertArmedPendingVerification
    {
        get
        {
            if (!IsProtectionActive || _isSessionLocked || _isSuspended) return false;
            uint elapsedIdle = SmartLockTimingPolicy.ComputeSafeElapsedSeconds(_hooks.TickCount(), _timing.EffectiveIdleStartTick);
            return _timing.EvaluateAlertWindow(
                _hooks.UtcNow(),
                elapsedIdle,
                IsOwnerVerificationActive,
                _verifyOnInputAfterIdle).IsAlertArmed;
        }
    }

    /// <summary>
    /// 当前是否正处于不可被随意绕过/关闭的认主核验、认主倒计时或警戒武装待核验状态中
    /// </summary>
    public static bool IsOwnerVerificationPending =>
        IsOwnerVerificationActive &&
        ((_isCheckingCamera && _currentCheckKind != CameraCheckKind.ScheduledBasicCheck) ||
         (_isCountingDown && _countdownRequiresOwner) ||
         IsAlertArmedPendingVerification);

    /// <summary>
    /// 当敏感操作因“警戒武装待核验”被拦截时，不等 250ms 定时器立刻拉起一次静默即时验主（真主人 ~300ms 静默放行，非主人直接瞬锁）
    /// </summary>
    public static void TriggerImmediateVerificationIfAlertArmed()
    {
        if (_isShuttingDown || _isCheckingCamera || _isCountingDown || !IsAlertArmedPendingVerification)
        {
            return;
        }

        // 不提前在跨线程调度前改写输入 Tick，防止在回调排队期间被定时巡检抢占并误判为“无键鼠输入”；
        // 统一在 UI 线程回调内复核条件后原子消费输入时间戳并立刻拉起 RunWakeInputOwnerVerificationAsync。
        _hooks.DispatchToUi(() =>
        {
            if (_isShuttingDown || _isCheckingCamera || _isCountingDown || SyncRealSessionLockState(forceQuery: true) || !IsAlertArmedPendingVerification)
            {
                return;
            }

            uint elapsedIdle = SmartLockTimingPolicy.ComputeSafeElapsedSeconds(_hooks.TickCount(), _timing.EffectiveIdleStartTick);
            if (_hooks.TryGetLastInputTick(out uint curTick) && curTick != _timing.LastKnownInputTick)
            {
                _timing.ConsumeInputEdgeOnly(curTick);
            }

            _ = RunWakeInputOwnerVerificationAsync(elapsedIdle);
        });
    }

    private static bool BlockSensitiveActionIfPending(string? logMessage = null)
    {
        if (!IsOwnerVerificationPending) return false;
        if (!string.IsNullOrWhiteSpace(logMessage))
        {
            AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", logMessage);
        }
        TriggerImmediateVerificationIfAlertArmed();
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// 配置窗口执行交互式摄像头测试/录入期间暂缓后台定时巡检，避免争抢摄像头硬件锁（绝不影响正在进行的倒计时与认主核验）
    /// </summary>
    public static void BeginInteractiveCameraOperation()
    {
        Interlocked.Increment(ref _interactiveCameraOpCount);
    }

    public static void EndInteractiveCameraOperation()
    {
        int remaining = Interlocked.Decrement(ref _interactiveCameraOpCount);
        if (remaining < 0)
        {
            Interlocked.Exchange(ref _interactiveCameraOpCount, 0);
        }
    }

    public static bool IsCheckingCamera => _isCheckingCamera;
    public static bool IsCountingDown => _isCountingDown;
    public static uint CurrentIdleSeconds => PeekEffectiveIdleSeconds();
    public static string LiveStatusText => _liveStatusText;
    public static string LastCheckSummary => _lastCheckSummary;
    public static long LogVersion => Interlocked.Read(ref _logVersion);

    /// <summary>
    /// 当前实际生效的在岗保持复检间隔（未退避时等于默认 RecheckIntervalSeconds；连续独处认主后按平滑 ×1.5 步进退避至配置上限）
    /// </summary>
    public static int CurrentEffectiveRecheckIntervalSeconds =>
        _timing.EvaluateRecheckSchedule(IsOwnerVerificationActive).EffectiveIntervalSeconds;

    /// <summary>
    /// 当前是否正处于在岗复检退避生效态（退避后时长大于默认复检间隔）
    /// </summary>
    public static bool IsRecheckBackoffActive =>
        _timing.EvaluateRecheckSchedule(IsOwnerVerificationActive).IsBackoffActive;

    public static int ConsecutiveSoloOwnerConfirmations => _timing.ConsecutiveSoloOwnerConfirmations;
    public static bool LastPresenceHadMultiNearFaces => _timing.LastPresenceHadMultiNearFaces;

    /// <summary>
    /// 获取供配置界面动态守护时间轴、场景预设与倒计时胶囊渲染使用的实时运行态快照（所有时间计算均源于 SmartLockTimingPolicy）
    /// </summary>
    public static SmartLockRuntimeSnapshot GetRuntimeSnapshot()
    {
        uint idleMs = PeekEffectiveIdleMilliseconds();
        uint idleSeconds = idleMs / 1000u;
        bool ownerActive = IsOwnerVerificationActive;
        DateTime nowUtc = _hooks.UtcNow();

        var cfg = _timing.Config;
        var alertEval = _timing.EvaluateAlertWindow(nowUtc, idleSeconds, ownerActive, _verifyOnInputAfterIdle);
        var recheckEval = _timing.EvaluateRecheckSchedule(ownerActive);
        bool scheduleActive = IsProtectionActive && !_isSessionLocked && !_isSuspended && !_isCheckingCamera && !_isCountingDown;
        var etaEval = _timing.ComputeNextCheckEta(idleMs, nowUtc, scheduleActive);
        var notices = SmartLockTimingPolicy.ValidateRelations(cfg, _ownerVerifyEnabled, _verifyOnInputAfterIdle);

        string checkingDesc = _currentCheckKind switch
        {
            CameraCheckKind.WakeInputOwnerVerify => "警戒后动键鼠即时验主中",
            CameraCheckKind.CountdownCancelOwnerVerify => "倒计时手动认主核验中",
            CameraCheckKind.CountdownAutoPollVerify => _isSilentScheduledCountdown
                ? "静默复核每秒自动核验中"
                : "毛玻璃倒计时每秒自动核验中",
            CameraCheckKind.ScheduledOwnerCheck => _isCurrentCheckPauseExpiry ? "暂停到期立即认主巡检中" : "定时认主巡检中",
            CameraCheckKind.FinalCountdownVerify => "倒计时终检确认中",
            CameraCheckKind.ScheduledBasicCheck => _isCurrentCheckPauseExpiry ? "暂停到期立即在岗巡检中" : "定时在岗抽检中",
            _ => string.Empty
        };

        return new SmartLockRuntimeSnapshot
        {
            IsEnabled = IsProtectionActive,
            ProtectionState = _protectionState,
            PauseUntilUtc = _pauseUntilUtc,
            PauseRemaining = GetPauseRemaining(nowUtc),
            IsSessionLocked = _isSessionLocked,
            IsSuspended = _isSuspended,
            OwnerVerifyEnabled = _ownerVerifyEnabled,
            IsOwnerVerificationActive = ownerActive,
            VerifyOnInputAfterIdle = _verifyOnInputAfterIdle,
            PrivacyCurtainEnabled = _privacyCurtainEnabled,
            IsCheckingCamera = _isCheckingCamera,
            IsCountingDown = _isCountingDown,
            IsSilentCountdown = _isCountingDown && _isSilentScheduledCountdown,
            IsSilentVerifyShieldFlipActive = _isCountingDown && _isSilentScheduledCountdown && _isSilentVerifyShieldFlipActive,
            IsCountdownAutoPolling = _isCountingDown && _isCheckingCamera && _currentCheckKind == CameraCheckKind.CountdownAutoPollVerify,
            CountdownRequiresOwner = _countdownRequiresOwner,
            CountdownIsWakePrompt = _countdownIsWakePrompt,
            RemainingCountdownSeconds = _remainingCountdownSeconds,
            CheckingDescription = checkingDesc,
            Phase = _timing.Phase,
            CurrentIdleSeconds = idleSeconds,
            TimingConfig = cfg,
            ActivePreset = cfg.MatchPreset(),
            InputAlertIdleSeconds = cfg.InputAlertIdleSeconds,
            DefaultIdleThresholdSeconds = cfg.IdleThresholdSeconds,
            DefaultRecheckIntervalSeconds = cfg.RecheckIntervalSeconds,
            MaxRecheckBackoffSeconds = cfg.MaxRecheckBackoffSeconds,
            BackoffTriggerConfirmations = cfg.BackoffTriggerConfirmations,
            EffectiveRecheckIntervalSeconds = recheckEval.EffectiveIntervalSeconds,
            NextBackoffStepSeconds = recheckEval.NextStepIntervalSeconds,
            IsBackoffConfiguredActive = recheckEval.IsBackoffConfiguredActive,
            IsRecheckBackoffActive = recheckEval.IsBackoffActive,
            IsAtBackoffCap = recheckEval.IsAtBackoffCap,
            ConsecutiveSoloOwnerConfirmations = recheckEval.ConsecutiveSoloConfirmations,
            LastPresenceHadMultiNearFaces = _timing.LastPresenceHadMultiNearFaces,
            IsWakeInputAlertArmed = alertEval.IsAlertArmed,
            IsInPostCameraVerifyTrustWindow = alertEval.IsInPostCameraVerifyTrustWindow,
            SecondsUntilWakeInputAlert = alertEval.SecondsUntilAlert,
            SecondsUntilNextScheduledCheck = etaEval.RemainingSeconds,
            EstimatedNextScheduledCheckUtc = etaEval.EstimatedNextUtc,
            CountdownSeconds = _countdownSeconds,
            DegradedReason = GetDegradedReason(),
            ValidationNotices = notices
        };
    }

    private static SmartLockTimingConfig BuildTimingConfigFromSettings(AppSettingsModel settings) => new(
        idleThresholdSeconds: settings.SmartLockIdleSeconds >= SmartLockTimingConfig.MinIdleThresholdSeconds
            ? settings.SmartLockIdleSeconds
            : SmartLockTimingConfig.DefaultIdleThresholdSeconds,
        recheckIntervalSeconds: settings.SmartLockRecheckSeconds >= SmartLockTimingConfig.MinRecheckIntervalSeconds
            ? settings.SmartLockRecheckSeconds
            : SmartLockTimingConfig.DefaultRecheckIntervalSeconds,
        maxRecheckBackoffSeconds: settings.SmartLockMaxRecheckBackoffSeconds <= 0
            ? SmartLockTimingConfig.DisabledBackoffCapSeconds
            : settings.SmartLockMaxRecheckBackoffSeconds,
        inputAlertIdleSeconds: settings.SmartLockInputAlertIdleSeconds > 0
            ? settings.SmartLockInputAlertIdleSeconds
            : SmartLockTimingConfig.DefaultInputAlertIdleSeconds,
        backoffTriggerConfirmations: settings.SmartLockBackoffTriggerConfirmations > 0
            ? settings.SmartLockBackoffTriggerConfirmations
            : SmartLockTimingConfig.DefaultBackoffTriggerConfirmations);

    private static SmartLockTimingConfig? BuildSavedCustomTimingFromSettings(AppSettingsModel settings, SmartLockTimingConfig currentConfig)
    {
        if (settings.SmartLockHasCustomTiming)
        {
            var saved = new SmartLockTimingConfig(
                idleThresholdSeconds: settings.SmartLockCustomIdleSeconds >= SmartLockTimingConfig.MinIdleThresholdSeconds
                    ? settings.SmartLockCustomIdleSeconds
                    : SmartLockTimingConfig.DefaultIdleThresholdSeconds,
                recheckIntervalSeconds: settings.SmartLockCustomRecheckSeconds >= SmartLockTimingConfig.MinRecheckIntervalSeconds
                    ? settings.SmartLockCustomRecheckSeconds
                    : SmartLockTimingConfig.DefaultRecheckIntervalSeconds,
                maxRecheckBackoffSeconds: settings.SmartLockCustomMaxRecheckBackoffSeconds <= 0
                    ? SmartLockTimingConfig.DisabledBackoffCapSeconds
                    : settings.SmartLockCustomMaxRecheckBackoffSeconds,
                inputAlertIdleSeconds: settings.SmartLockCustomInputAlertIdleSeconds > 0
                    ? settings.SmartLockCustomInputAlertIdleSeconds
                    : SmartLockTimingConfig.DefaultInputAlertIdleSeconds,
                backoffTriggerConfirmations: currentConfig.BackoffTriggerConfirmations);
            if (saved.MatchPreset() == SmartLockTimingPreset.Custom)
            {
                return saved;
            }
        }

        return currentConfig.MatchPreset() == SmartLockTimingPreset.Custom
            ? currentConfig
            : null;
    }

    /// <summary>
    /// 仅供自动化测试安装虚拟时钟/虚拟键鼠/脚本化摄像头钩子并干净重置内存态（绝不触碰真实磁盘设置、历史文件与真实锁屏）
    /// </summary>
    internal static void InstallTestHooksAndReset(SmartLockRuntimeHooks hooks, AppSettingsModel settings)
    {
        CancelPendingCameraCheck();
        _monitorTimer?.Stop();
        StopUnlockNotifyTimer();
        CloseCountdownBanner();

        _hooks = hooks;
        lock (DegradedReasonLock)
        {
            _degradedReason = null;
        }
        NormalizeSafetySettingsOnStartup(settings);
        _isInitialized = true;
        _isShuttingDown = false;
        _isSessionLocked = _hooks.QueryIsSessionLocked() == true;
        _isSuspended = false;
        _lastSessionLockedUtc = DateTime.MinValue;
        _lastLockInitiatedUtc = DateTime.MinValue;
        _lastSessionLockPollUtc = _hooks.UtcNow();
        _isCheckingCamera = false;
        _currentCheckKind = CameraCheckKind.None;
        _isCurrentCheckPauseExpiry = false;
        _scheduledCheckStartedUtc = DateTime.MinValue;
        _typicalOwnerVerifyMs = 0;
        _isCountingDown = false;
        _isSilentScheduledCountdown = false;
        _isSilentVerifyShieldFlipActive = false;
        _countdownRequiresOwner = false;
        _countdownIsWakePrompt = false;
        _pendingCountdownInputVerify = false;
        _pendingCurtainAutoVerify = false;
        _countdownInputOccurredDuringAutoVerify = false;
        _countdownDynamicHint = null;
        _remainingCountdownSeconds = 0;
        _countdownDeadlineUtc = DateTime.MinValue;
        _lastCountdownInputVerifyUtc = DateTime.MinValue;
        ClearPendingStrangerEvidence();
        Interlocked.Exchange(ref _interactiveCameraOpCount, 0);

        lock (_historyLogs)
        {
            _historyLogs.Clear();
            Interlocked.Increment(ref _logVersion);
        }

        _countdownSeconds = Math.Clamp(settings.SmartLockCountdownSeconds, 0, 60);
        _cameraDeviceId = settings.SmartLockCameraDeviceId ?? string.Empty;
        _ownerVerifyEnabled = settings.SmartLockOwnerVerifyEnabled;
        _verifyOnInputAfterIdle = settings.SmartLockVerifyOnInputAfterIdle;
        _ownerSimilarityThreshold = settings.SmartLockOwnerSimilarityThreshold > 0.1
            ? Math.Clamp(settings.SmartLockOwnerSimilarityThreshold, 0.25, 0.80)
            : 0.45;
        _strictNoFaceOnInput = settings.SmartLockStrictNoFaceOnInput;
        _privacyCurtainEnabled = settings.SmartLockPrivacyCurtainEnabled;
        _intruderCaptureEnabled = settings.SmartLockIntruderCaptureEnabled;

        _operationGeneration++;
        var loadedCfg = BuildTimingConfigFromSettings(settings);
        _timing.ResetAll(loadedCfg, _hooks.TickCount(), TryPeekSystemInputTick());
        _savedCustomTimingConfig = BuildSavedCustomTimingFromSettings(settings, loadedCfg);
        TransitionTo(SmartLockProtectionState.Guarding, null, ProtectionTransitionTrigger.Startup);
    }

    internal static void RestoreProductionHooks()
    {
        CancelPendingCameraCheck();
        _hooks = SmartLockRuntimeHooks.Production;
    }

    /// <summary>
    /// 主人样本录入或清空后通知服务刷新生效状态与界面文案
    /// </summary>
    public static void NotifyOwnerProfileChanged()
    {
        if (!IsOwnerVerificationActive)
        {
            _timing.ClearOwnerTrustAndBackoff();
        }
        else if (IsProtectionActive && _hooks.PersistSettingsAndHistoryToDisk)
        {
            FaceOwnerRecognitionService.WarmupSessionsInBackground();
        }
        UpdateLiveStatusText(PeekEffectiveIdleSeconds());
        StateChanged?.Invoke();
    }

    public static IReadOnlyList<SmartLockLogEntry> GetHistoryLogs()
    {
        lock (_historyLogs)
        {
            return _historyLogs.ToList();
        }
    }

    public static bool ClearHistoryLogs()
    {
        if (IsOwnerVerificationPending)
        {
            AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止清空巡检日志记录");
            TriggerImmediateVerificationIfAlertArmed();
            StateChanged?.Invoke();
            return false;
        }

        lock (_historyLogs)
        {
            _historyLogs.Clear();
            Interlocked.Increment(ref _logVersion);
        }
        SaveHistoryLogsToDisk([]);
        StateChanged?.Invoke();
        return true;
    }

    public static void Initialize(AppSettingsModel settings)
    {
        if (_isInitialized) return;
        _isInitialized = true;
        _isShuttingDown = false;
        NormalizeSafetySettingsOnStartup(settings);

        _countdownSeconds = Math.Clamp(settings.SmartLockCountdownSeconds, 0, 60);
        _cameraDeviceId = settings.SmartLockCameraDeviceId ?? string.Empty;

        _ownerVerifyEnabled = settings.SmartLockOwnerVerifyEnabled;
        _verifyOnInputAfterIdle = settings.SmartLockVerifyOnInputAfterIdle;
        _ownerSimilarityThreshold = settings.SmartLockOwnerSimilarityThreshold > 0.1
            ? Math.Clamp(settings.SmartLockOwnerSimilarityThreshold, 0.25, 0.80)
            : 0.45;
        _strictNoFaceOnInput = settings.SmartLockStrictNoFaceOnInput;
        _privacyCurtainEnabled = settings.SmartLockPrivacyCurtainEnabled;
        _intruderCaptureEnabled = settings.SmartLockIntruderCaptureEnabled;

        // 启动时立即探测当前 Windows 交互会话是否已处于锁屏态（修复静默/计划任务在锁屏期间拉起进程时 _isSessionLocked 恒为 false 导致后台循环巡检的问题）
        _isSessionLocked = _hooks.QueryIsSessionLocked() == true;
        _lastLockInitiatedUtc = DateTime.MinValue;
        _lastSessionLockPollUtc = _hooks.UtcNow();

        var initCfg = BuildTimingConfigFromSettings(settings);
        _timing.ResetAll(initCfg, _hooks.TickCount(), TryPeekSystemInputTick());
        _savedCustomTimingConfig = BuildSavedCustomTimingFromSettings(settings, initCfg);
        LoadHistoryLogsFromDisk();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        PrivacyCurtainService.ActionButtonClicked += OnPrivacyCurtainActionClicked;
        PrivacyCurtainService.WatchdogExpired += OnPrivacyCurtainWatchdogExpired;

        // 250ms 轻量轮询 Win32 GetLastInputInfo，保证空闲后“突然动键鼠”能在 ~125ms 内立刻触发静默认主
        _monitorTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _monitorTimer.Tick += OnMonitorTimerTick;

        TransitionTo(SmartLockProtectionState.Guarding, null, ProtectionTransitionTrigger.Startup);
        SaveSettings();
    }

    public static void Shutdown()
    {
        if (!_isInitialized) return;
        _isShuttingDown = true;
        _isInitialized = false;

        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        PrivacyCurtainService.ActionButtonClicked -= OnPrivacyCurtainActionClicked;
        PrivacyCurtainService.WatchdogExpired -= OnPrivacyCurtainWatchdogExpired;

        CancelPendingCameraCheck();
        _monitorTimer?.Stop();
        _monitorTimer = null;
        StopUnlockNotifyTimer();

        CloseCountdownBanner();
        PrivacyCurtainService.ForceCloseImmediate();
        if (_configWindow != null)
        {
            try { _configWindow.Close(); } catch { }
            _configWindow = null;
        }

        FaceOwnerRecognitionService.Shutdown();
    }

    public static void OpenConfigWindow(bool openIntruderTab = false)
    {
        WpfApplication.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown) return;

            if (_configWindow == null || !_configWindow.IsLoaded)
            {
                _configWindow = new SmartLockConfigWindow(openIntruderTab);
                _configWindow.Closed += (_, _) => _configWindow = null;
                _configWindow.Show();
            }
            else
            {
                if (_configWindow.WindowState == System.Windows.WindowState.Minimized)
                {
                    _configWindow.WindowState = System.Windows.WindowState.Normal;
                }
                _configWindow.Show();
                _configWindow.Activate();
                if (openIntruderTab)
                {
                    _configWindow.SwitchToIntruderTab();
                }
            }
        });
    }

    /// <summary>
    /// 立即调用 Win32 LockWorkStation 锁定 Windows 会话
    /// </summary>
    public static bool LockWorkStationNow(string reason)
    {
        CancelPendingCameraCheck();
        _isCountingDown = false;
        _isSilentScheduledCountdown = false;
        _isSilentVerifyShieldFlipActive = false;
        _countdownRequiresOwner = false;
        _countdownIsWakePrompt = false;
        _pendingCountdownInputVerify = false;
        _pendingCurtainAutoVerify = false;
        _countdownInputOccurredDuringAutoVerify = false;
        _countdownDynamicHint = null;
        _remainingCountdownSeconds = 0;
        ClearPendingStrangerEvidence();
        CloseCountdownBanner();

        // 防锁屏前原桌面一闪而过：若毛玻璃罩已展开，保持遮罩直到系统进入 SessionLock（或 1.8s 保底超时）
        if (_hooks.IsCurtainActive())
        {
            _hooks.HoldCurtainUntilSystemLocked();
        }

        // 锁屏同时立即重置虚拟空闲基线、退避状态与上次认主信任时间戳
        ResetEffectiveIdleBaseline(clearOwnerVerifyTrust: true);

        AppLogger.Info($"[SmartLock] 执行 Windows 锁屏 (LockWorkStation)，触发原因: {reason}");
        AddHistoryLog("已锁屏", "#FEE2E2", "#B91C1C", $"已调用系统锁屏 ({reason})");

        bool locked = _hooks.LockWorkStation();
        if (!locked)
        {
            AppLogger.Warn("[SmartLock] 调用 LockWorkStation 返回 false");
            _hooks.DismissCurtainWithFade();
            _timing.OnRetryBackoff(0);
        }
        else
        {
            // LockWorkStation 异步发起系统锁屏：立即进入锁屏保护态暂停后续定时器巡检与锁屏界面键鼠抢镜头，
            // 防止系统原本已锁屏时 Windows 不再补发 SessionLock 导致每轮空闲到期无限循环开摄像头调锁屏；
            // 毛玻璃罩保持 HoldUntilSystemLocked，待收到真实 SessionLock 或 1.8s 保底超时后再关闭，杜绝桌面闪现。
            _isSessionLocked = true;
            _lastLockInitiatedUtc = _hooks.UtcNow();
            _lastSessionLockPollUtc = _hooks.UtcNow();
        }
        UpdateLiveStatusText(0);
        StateChanged?.Invoke();
        return locked;
    }

    private static void CancelPendingCameraCheck()
    {
        _operationGeneration++;
        try
        {
            _checkCts?.Cancel();
        }
        catch { }
    }

    private static uint? TryPeekSystemInputTick() =>
        _hooks.TryGetLastInputTick(out uint tick) ? tick : null;

    private static void ResetEffectiveIdleBaseline(bool clearOwnerVerifyTrust = false)
    {
        _operationGeneration++;
        _timing.ResetBaseline(_hooks.TickCount(), TryPeekSystemInputTick(), clearOwnerVerifyTrust);
    }

    /// <summary>
    /// 键鼠唤醒或倒计时干预期间确认为原主人：仅在独处 (FaceCount &lt;= 1) 时授予摄像头认主信任时间戳；
    /// 若同框存在多张近距人脸，放行当前本人操作但清空摄像头信任期，与定时巡检的多脸安全规则严格对齐。
    /// </summary>
    private static void AcceptOwnerVerifiedInput(FaceDetectionResult result)
    {
        bool soloOwner = result.FaceCount <= 1;
        if (soloOwner)
        {
            _timing.RecordOwnerVerifiedNow(_hooks.UtcNow());
        }
        ResetEffectiveIdleBaseline(clearOwnerVerifyTrust: !soloOwner);
    }

    private static uint PeekEffectiveIdleMilliseconds() =>
        _timing.PeekEffectiveIdleMilliseconds(_hooks.TickCount(), TryPeekSystemInputTick(), IsOwnerVerificationPending);

    private static uint PeekEffectiveIdleSeconds() =>
        PeekEffectiveIdleMilliseconds() / 1000u;

    /// <summary>
    /// 仅探测并记录新键鼠输入边沿，绝不修改 EffectiveIdleStartTick（用于认主倒计时期间防陌生人晃鼠标清零空闲计时）
    /// </summary>
    private static bool TryDetectNewInputWithoutResettingIdle(out uint latestTick)
    {
        if (!_hooks.TryGetLastInputTick(out latestTick))
        {
            return false;
        }

        if (latestTick != _timing.LastKnownInputTick)
        {
            _timing.ConsumeInputEdgeOnly(latestTick);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 仅用于基础模式（非认主保护态）：探测并原子提交新键鼠输入基线、归零在岗退避
    /// </summary>
    private static bool TryConsumeAndCommitBasicInput(out uint idleSeconds)
    {
        if (!_hooks.TryGetLastInputTick(out uint currentInputTick))
        {
            idleSeconds = 0;
            return false;
        }

        uint currentTick = _hooks.TickCount();
        if (currentInputTick != _timing.LastKnownInputTick)
        {
            (idleSeconds, _) = _timing.CommitUserInput(currentInputTick, currentTick, IsOwnerVerificationActive);
            return true;
        }

        idleSeconds = SmartLockTimingPolicy.ComputeSafeElapsedSeconds(currentTick, _timing.EffectiveIdleStartTick);
        return false;
    }

    private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        var reason = e.Reason;
        _hooks.DispatchToUi(() => HandleSessionSwitchCore(reason));
    }

    internal static void HandleSessionSwitchCore(SessionSwitchReason reason)
    {
        if (_isShuttingDown) return;

        if (reason == SessionSwitchReason.SessionLock)
        {
            _isSessionLocked = true;
            _lastSessionLockedUtc = _hooks.UtcNow();
            _lastSessionLockPollUtc = _lastSessionLockedUtc;
            StopUnlockNotifyTimer();
            CancelPendingCameraCheck();
            _hooks.ForceCloseCurtainImmediate();
            CancelCountdown("系统已进入锁屏状态", logCancel: false);
            _timing.ClearOwnerTrustAndBackoff();
            _liveStatusText = "系统已锁屏 · 暂停巡检";
            StateChanged?.Invoke();
        }
        else if (reason == SessionSwitchReason.SessionUnlock)
        {
            bool wasSuspended = _isSuspended;
            DateTime unlockNowUtc = _hooks.UtcNow();
            bool longLocked = _lastSessionLockedUtc == DateTime.MinValue ||
                              (unlockNowUtc - _lastSessionLockedUtc).TotalSeconds >= 60.0;
            _isSessionLocked = false;
            _isSuspended = false;
            _lastSessionLockedUtc = DateTime.MinValue;
            _lastLockInitiatedUtc = DateTime.MinValue;
            _lastSessionLockPollUtc = unlockNowUtc;
            if (_hooks.PersistSettingsAndHistoryToDisk && (wasSuspended || longLocked))
            {
                CameraFaceDetectionService.NotifySystemWakeOrUnlock(invalidateDeviceCache: wasSuspended);
            }
            CancelPendingCameraCheck();
            _hooks.ForceCloseCurtainImmediate();
            ResetEffectiveIdleBaseline(clearOwnerVerifyTrust: true);
            if (IsProtectionActive)
            {
                AddHistoryLog("解锁恢复", "#EFF6FF", "#1D4ED8", "检测到用户解锁屏幕，空闲计时与复检退避已归零重新开始");
            }
            UpdateLiveStatusText(0);
            StateChanged?.Invoke();

            // 若开启了入侵留证或已有未读留证，延迟 900ms 待后台落盘与系统托盘就绪后再统一检查弹出提醒
            if (_hooks.PersistSettingsAndHistoryToDisk)
            {
                ScheduleUnreadIntruderNotifyAfterUnlock();
            }
        }
    }

    /// <summary>
    /// 实时同步真实系统会话锁屏状态（兜底补偿 SystemEvents.SessionSwitch 漏发、进程在锁屏期间静默启动、或用户在锁屏界面输入密码尚未完成解锁的场景）
    /// </summary>
    private static bool SyncRealSessionLockState(bool forceQuery)
    {
        DateTime nowUtc = _hooks.UtcNow();
        if (_isSessionLocked)
        {
            // LockWorkStation 刚发起后的 3 秒异步过渡窗内维持锁屏保护态，避免 winlogon 完成切换前被误判为已解锁
            if ((nowUtc - _lastLockInitiatedUtc).TotalSeconds < 3.0)
            {
                return true;
            }

            if (!forceQuery && (nowUtc - _lastSessionLockPollUtc).TotalSeconds < 2.0)
            {
                return true;
            }

            _lastSessionLockPollUtc = nowUtc;
            if (_hooks.QueryIsSessionLocked() == false)
            {
                HandleSessionSwitchCore(SessionSwitchReason.SessionUnlock);
                return false;
            }

            return true;
        }

        if (!forceQuery && (nowUtc - _lastSessionLockPollUtc).TotalSeconds < 1.0)
        {
            return false;
        }

        _lastSessionLockPollUtc = nowUtc;
        if (_hooks.QueryIsSessionLocked() == true)
        {
            HandleSessionSwitchCore(SessionSwitchReason.SessionLock);
            return true;
        }

        return false;
    }

    private static void StopUnlockNotifyTimer()
    {
        if (_unlockNotifyTimer != null)
        {
            _unlockNotifyTimer.Stop();
            _unlockNotifyTimer = null;
        }
    }

    private static void ScheduleUnreadIntruderNotifyAfterUnlock()
    {
        StopUnlockNotifyTimer();
        if (!_intruderCaptureEnabled && IntruderEvidenceService.GetUnreadCount() <= 0) return;

        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(900)
        };
        timer.Tick += (_, _) =>
        {
            if (ReferenceEquals(_unlockNotifyTimer, timer))
            {
                _unlockNotifyTimer = null;
            }
            timer.Stop();

            if (_isShuttingDown || _isSessionLocked) return;
            int unread = IntruderEvidenceService.GetUnreadCount();
            if (unread > 0)
            {
                UnreadIntruderDetectedOnUnlock?.Invoke(unread);
            }
        };
        _unlockNotifyTimer = timer;
        timer.Start();
    }

    private static void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        var mode = e.Mode;
        _hooks.DispatchToUi(() => HandlePowerModeChangedCore(mode));
    }

    internal static void HandlePowerModeChangedCore(PowerModes mode)
    {
        if (_isShuttingDown) return;

        if (mode == PowerModes.Suspend)
        {
            _isSuspended = true;
            CancelPendingCameraCheck();
            _hooks.ForceCloseCurtainImmediate();
            CancelCountdown("系统即将进入睡眠/休眠状态", logCancel: false);
            _timing.ClearOwnerTrustAndBackoff();
            _liveStatusText = "系统睡眠中 · 暂停巡检";
            StateChanged?.Invoke();
        }
        else if (mode == PowerModes.Resume)
        {
            _isSuspended = false;
            if (_hooks.PersistSettingsAndHistoryToDisk)
            {
                CameraFaceDetectionService.NotifySystemWakeOrUnlock(invalidateDeviceCache: true);
            }
            CancelPendingCameraCheck();
            ResetEffectiveIdleBaseline(clearOwnerVerifyTrust: true);
            if (!_isSessionLocked && IsProtectionActive)
            {
                AddHistoryLog("唤醒恢复", "#EFF6FF", "#1D4ED8", "检测到电脑从睡眠唤醒，已重置空闲计时与复检退避等待硬件就绪");
            }
            UpdateLiveStatusText(0);
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// 两态状态机唯一迁移合法性判定（纯函数，便于对全部非法迁移组合做矩阵回归）：
    /// 关闭中拒绝一切；启动只进入 Guarding；暂停只能是带时长的手动命令且认主待验时拒绝；
    /// 手动恢复恒合法（幂等由调用方处理）；到期恢复仅允许从已到期的 Paused 迁移。
    /// </summary>
    internal static bool ValidateProtectionTransition(
        SmartLockProtectionState currentState,
        SmartLockProtectionState targetState,
        TimeSpan? pauseDuration,
        ProtectionTransitionTrigger trigger,
        DateTime nowUtc,
        DateTime? pauseUntilUtc,
        bool isShuttingDown,
        bool isSensitiveActionPending)
    {
        if (isShuttingDown) return false;
        if (targetState != SmartLockProtectionState.Guarding && targetState != SmartLockProtectionState.Paused)
        {
            return false;
        }

        if (trigger == ProtectionTransitionTrigger.Startup)
        {
            return targetState == SmartLockProtectionState.Guarding;
        }

        if (targetState == SmartLockProtectionState.Paused)
        {
            if (trigger != ProtectionTransitionTrigger.ManualPause || !pauseDuration.HasValue)
            {
                return false;
            }

            return !isSensitiveActionPending;
        }

        if (trigger == ProtectionTransitionTrigger.ManualResume) return true;
        if (trigger != ProtectionTransitionTrigger.AutoExpired) return false;

        return currentState == SmartLockProtectionState.Paused &&
               (!pauseUntilUtc.HasValue || nowUtc >= pauseUntilUtc.Value);
    }

    private static bool TransitionTo(
        SmartLockProtectionState targetState,
        TimeSpan? pauseDuration,
        ProtectionTransitionTrigger trigger)
    {
        if (!_isShuttingDown &&
            targetState == SmartLockProtectionState.Guarding &&
            trigger == ProtectionTransitionTrigger.ManualResume &&
            IsProtectionActive)
        {
            // 已处于守护时的重复手动恢复：幂等成功，不产生副作用与审计噪声
            return true;
        }

        DateTime nowUtc = _hooks.UtcNow();
        bool sensitiveActionPending = IsOwnerVerificationPending;
        if (!ValidateProtectionTransition(
                _protectionState,
                targetState,
                pauseDuration,
                trigger,
                nowUtc,
                _pauseUntilUtc,
                _isShuttingDown,
                sensitiveActionPending))
        {
            // 认主待验期间的暂停必须保留防绕过副作用：写审计日志并立即拉起静默验主
            if (!_isShuttingDown &&
                targetState == SmartLockProtectionState.Paused &&
                trigger == ProtectionTransitionTrigger.ManualPause &&
                pauseDuration.HasValue &&
                sensitiveActionPending)
            {
                BlockSensitiveActionIfPending("认主核验/倒计时/警戒待验进行中，已阻止暂停自动锁屏守护");
            }
            return false;
        }

        CancelPendingCameraCheck();
        CancelCountdown("保护状态迁移", logCancel: false);
        ResetEffectiveIdleBaseline(clearOwnerVerifyTrust: true);

        TimeSpan clampedPause = TimeSpan.Zero;
        if (targetState == SmartLockProtectionState.Paused)
        {
            double clampedMinutes = Math.Clamp(
                pauseDuration.GetValueOrDefault().TotalMinutes,
                SmartLockGuardLimits.MinPauseMinutes,
                SmartLockGuardLimits.MaxPauseMinutes);
            clampedPause = TimeSpan.FromMinutes(clampedMinutes);
        }

        _protectionState = targetState;
        _pauseUntilUtc = targetState == SmartLockProtectionState.Paused
            ? nowUtc.Add(clampedPause)
            : null;
        _pauseStartedUtc = targetState == SmartLockProtectionState.Paused ? nowUtc : null;
        if (trigger == ProtectionTransitionTrigger.Startup)
        {
            _lastMonitorLoopTickUtc = nowUtc;
            lock (DegradedReasonLock)
            {
                _degradedReason = null;
            }
        }

        ApplyState();

        string category = trigger == ProtectionTransitionTrigger.ManualPause
            ? "暂停守护"
            : trigger == ProtectionTransitionTrigger.Startup ? "启动守护" : "恢复守护";
        string detail = trigger switch
        {
            ProtectionTransitionTrigger.ManualPause =>
                $"已暂停智能离席自动锁屏 {clampedPause.TotalMinutes:0.##} 分钟，将于 {_pauseUntilUtc.GetValueOrDefault().ToLocalTime():yyyy-MM-dd HH:mm:ss} 自动恢复",
            ProtectionTransitionTrigger.ManualResume => "已手动恢复智能离席自动锁屏守护",
            ProtectionTransitionTrigger.AutoExpired => "暂停时限已到期，已自动恢复智能离席自动锁屏守护",
            _ => "已启动智能离席自动锁屏守护"
        };
        AddHistoryLog(
            category,
            trigger == ProtectionTransitionTrigger.ManualPause ? "#FEF3C7" : "#DCFCE7",
            trigger == ProtectionTransitionTrigger.ManualPause ? "#B45309" : "#15803D",
            detail);
        AppLogger.Info($"[SmartLock] {detail}");
        string? currentDegraded = GetDegradedReason();
        if (targetState == SmartLockProtectionState.Guarding &&
            trigger != ProtectionTransitionTrigger.Startup &&
            !string.IsNullOrWhiteSpace(currentDegraded))
        {
            AppLogger.Warn($"[SmartLock] 恢复守护时仍处于保护退化态（将在下次摄像头成功检测后自动清除）: {currentDegraded}");
        }
        StateChanged?.Invoke();
        return true;
    }

    private static void ApplyState()
    {
        _monitorTimer?.Start();
        if (IsProtectionActive)
        {
            if (IsOwnerVerificationActive && _hooks.PersistSettingsAndHistoryToDisk)
            {
                FaceOwnerRecognitionService.WarmupSessionsInBackground();
            }
            UpdateLiveStatusText(0);
            AppLogger.Info($"[SmartLock] 智能离席锁屏已启用 (认主={IsOwnerVerificationActive}, 警戒={InputAlertIdleSeconds}s, 首检={IdleThresholdSeconds}s, 复检={RecheckIntervalSeconds}s, 退避上限={MaxRecheckBackoffSeconds}s, 倒计时={_countdownSeconds}s)");
        }
        else
        {
            UpdateLiveStatusText(0);
            AppLogger.Info($"[SmartLock] 智能离席锁屏已限时暂停至 {_pauseUntilUtc.GetValueOrDefault().ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        }
    }

    private static async void OnMonitorTimerTick(object? sender, EventArgs e)
    {
        await ProcessMonitorTickAsync();
    }

    internal static async Task ProcessMonitorTickAsync()
    {
        try
        {
            DateTime prevMonitorTickUtc = _lastMonitorLoopTickUtc;
            DateTime nowUtc = _hooks.UtcNow();
            _lastMonitorLoopTickUtc = nowUtc;
            if (_hooks.PersistSettingsAndHistoryToDisk &&
                prevMonitorTickUtc != DateTime.MinValue &&
                (nowUtc - prevMonitorTickUtc).TotalSeconds >= 15.0)
            {
                double gapSeconds = (nowUtc - prevMonitorTickUtc).TotalSeconds;
                CameraFaceDetectionService.NotifySystemWakeOrUnlock(invalidateDeviceCache: true);
                AppLogger.Info($"[SmartLock] 检测到守护定时器中断 {gapSeconds:F0}s（疑似 Modern Standby 睡眠唤醒），已重置摄像头设备缓存并启用首次冷启动加固");
            }
            if (_isShuttingDown || _isSuspended) return;
            bool resumedByPauseExpiry = false;
            if (_protectionState == SmartLockProtectionState.Paused)
            {
                if (_pauseUntilUtc.HasValue && nowUtc < _pauseUntilUtc.Value)
                {
                    UpdateStatusAndNotifyIfChanged(0);
                    return;
                }

                if (!TransitionTo(SmartLockProtectionState.Guarding, null, ProtectionTransitionTrigger.AutoExpired))
                {
                    return;
                }

                resumedByPauseExpiry = true;
            }
            if (!IsProtectionActive) return;
            if (SyncRealSessionLockState(forceQuery: resumedByPauseExpiry)) return;

            if (resumedByPauseExpiry)
            {
                if (!_isCheckingCamera && !_isCountingDown && Volatile.Read(ref _interactiveCameraOpCount) == 0)
                {
                    await RunScheduledCameraCheckAsync(triggeredByPauseExpiry: true);
                }
                return;
            }

            bool ownerMode = IsOwnerVerificationActive;
            // 1. 若摄像头正在抽检或认主核验中：
            //    - 仅在“基础模式定时抽检”下允许键鼠输入取消抽检；
            //    - 认主核验/认主倒计时期间绝不重置 _effectiveIdleStartTick，防止陌生人疯狂晃鼠标清零空闲基线或绕过！
            if (_isCheckingCamera)
            {
                if (_isCountingDown)
                {
                    int checkingRemain = Math.Max(0, (int)Math.Ceiling((_countdownDeadlineUtc - _hooks.UtcNow()).TotalSeconds));
                    if (checkingRemain != _remainingCountdownSeconds)
                    {
                        _remainingCountdownSeconds = checkingRemain;
                        bool shieldFlipActivated = false;
                        if (_isSilentScheduledCountdown && !_isSilentVerifyShieldFlipActive && checkingRemain > 0 && checkingRemain <= 3)
                        {
                            _isSilentVerifyShieldFlipActive = true;
                            shieldFlipActivated = true;
                        }

                        if (_currentCheckKind == CameraCheckKind.CountdownAutoPollVerify)
                        {
                            if (checkingRemain > 0)
                            {
                                UpdateCountdownUi(_remainingCountdownSeconds, _countdownDynamicHint);
                            }
                            else
                            {
                                ShowCountdownVerifyingUi(_countdownRequiresOwner && ownerMode);
                            }
                            UpdateStatusAndNotifyIfChanged(PeekEffectiveIdleSeconds());
                        }

                        if (shieldFlipActivated)
                        {
                            StateChanged?.Invoke();
                        }
                    }

                    if (_currentCheckKind == CameraCheckKind.CountdownAutoPollVerify)
                    {
                        if (!(_countdownRequiresOwner && ownerMode))
                        {
                            if (TryConsumeAndCommitBasicInput(out uint pollInputIdle))
                            {
                                CancelPendingCameraCheck();
                                CancelCountdown("检测到键鼠操作，已自动取消锁屏倒计时", logCancel: true);
                                UpdateStatusAndNotifyIfChanged(pollInputIdle);
                                StateChanged?.Invoke();
                                return;
                            }
                        }
                        else
                        {
                            // 认主模式每秒自动核验期间：仅记录边沿不归零空闲基线；静默复核期有人动键鼠立即停翻盾牌并升级遮罩
                            if (TryDetectNewInputWithoutResettingIdle(out _))
                            {
                                _pendingCountdownInputVerify = true;
                                if (_isSilentScheduledCountdown)
                                {
                                    EnsureCountdownCurtainShown("检测到键鼠操作，正在核验原主人身份...");
                                }
                            }

                            if (_pendingCountdownInputVerify &&
                                (_hooks.UtcNow() - _lastCountdownInputVerifyUtc).TotalSeconds >= 1.0)
                            {
                                _pendingCountdownInputVerify = false;
                                _countdownInputOccurredDuringAutoVerify = true;
                                _lastCountdownInputVerifyUtc = _hooks.UtcNow();
                                TrySignalCurtainManualVerify();
                            }
                        }
                    }
                    return;
                }

                // 非倒计时核验进行中：
                // - 基础模式允许键鼠打断并重置空闲；
                // - 轨道二定时/暂停到期认主巡检耗时达自适应阈值（[500ms, 1500ms] 硬封顶）且中途有人动键鼠：跨轨即时升级弹出遮罩（只读探测 Tick，绝不改写 LastKnownInputTick）。
                if (_currentCheckKind == CameraCheckKind.ScheduledBasicCheck)
                {
                    if (TryConsumeAndCommitBasicInput(out uint checkingIdle))
                    {
                        CancelPendingCameraCheck();
                        UpdateStatusAndNotifyIfChanged(checkingIdle);
                    }
                }
                else if (_currentCheckKind == CameraCheckKind.ScheduledOwnerCheck &&
                         _privacyCurtainEnabled &&
                         !_hooks.IsCurtainActive() &&
                         _scheduledCheckStartedUtc != DateTime.MinValue)
                {
                    double elapsedMs = (_hooks.UtcNow() - _scheduledCheckStartedUtc).TotalMilliseconds;
                    int crossTrackDelayMs = Math.Min(GetEffectiveWakeCurtainDelayMs(), WakeInputCurtainMaxDelayMs);
                    if (elapsedMs >= crossTrackDelayMs &&
                        _hooks.TryGetLastInputTick(out uint curTick) &&
                        curTick != _timing.LastKnownInputTick)
                    {
                        string triggerLabel = _isCurrentCheckPauseExpiry ? "暂停到期立即巡检" : "定时巡检";
                        AppLogger.Info($"[SmartLock] 轨道二跨轨升级弹罩 ({triggerLabel}途中检测到键鼠操作, 已耗时={elapsedMs:F0}ms, 自适应阈值={crossTrackDelayMs}ms, 上限={WakeInputCurtainMaxDelayMs}ms)");
                        _hooks.ShowCurtainVerifying(
                            "正在核验原主人身份...",
                            $"{triggerLabel}期间检测到键鼠操作，核验通过后立即恢复桌面",
                            "🛡️");
                    }
                }
                return;
            }

            // 2. 若当前正处于锁屏前倒计时缓冲（且当前无正在进行的摄像头核验）：
            //    认主模式下绝不因陌生人晃鼠标提前改写 EffectiveIdleStartTick！
            if (_isCountingDown)
            {
                bool requireOwnerCountdown = _countdownRequiresOwner && ownerMode;
                bool hasCountdownInput;
                uint countdownIdle;
                if (requireOwnerCountdown)
                {
                    hasCountdownInput = TryDetectNewInputWithoutResettingIdle(out _);
                    countdownIdle = PeekEffectiveIdleSeconds();
                }
                else
                {
                    hasCountdownInput = TryConsumeAndCommitBasicInput(out countdownIdle);
                }

                if (hasCountdownInput && !requireOwnerCountdown)
                {
                    // 基础模式：动键鼠直接取消倒计时（TryConsumeAndCommitBasicInput 已原子重置基线与退避）
                    CancelCountdown("检测到键鼠操作，已自动取消锁屏倒计时", logCancel: true);
                    UpdateStatusAndNotifyIfChanged(countdownIdle);
                    StateChanged?.Invoke();
                    return;
                }

                int remain = (int)Math.Ceiling((_countdownDeadlineUtc - _hooks.UtcNow()).TotalSeconds);
                if (remain <= 0)
                {
                    _remainingCountdownSeconds = 0;
                    await FinalVerifyAndLockAsync(countdownIdle);
                    return;
                }

                if (remain != _remainingCountdownSeconds)
                {
                    _remainingCountdownSeconds = remain;
                    bool shieldFlipActivated = false;
                    if (_isSilentScheduledCountdown && !_isSilentVerifyShieldFlipActive && remain > 0 && remain <= 3)
                    {
                        _isSilentVerifyShieldFlipActive = true;
                        shieldFlipActivated = true;
                    }
                    UpdateCountdownUi(_remainingCountdownSeconds, _countdownDynamicHint);
                    UpdateStatusAndNotifyIfChanged(countdownIdle);
                    if (shieldFlipActivated)
                    {
                        StateChanged?.Invoke();
                    }
                }

                // 静默复核期间有人动键鼠（认主模式）：立即停翻盾牌并升级弹出全屏遮罩
                if (hasCountdownInput && requireOwnerCountdown && _isSilentScheduledCountdown)
                {
                    EnsureCountdownCurtainShown("检测到键鼠操作，正在核验原主人身份...");
                    _pendingCountdownInputVerify = true;
                }

                // 开启多屏毛玻璃隐私罩时（含无遮罩静默复核态）：在倒计时内启动每秒自动核验，识别到主人后立刻放行，无需等到倒计时归零
                if (_pendingCurtainAutoVerify && _privacyCurtainEnabled)
                {
                    _pendingCurtainAutoVerify = false;
                    await RunCurtainCountdownAutoVerifyAsync(countdownIdle);
                    return;
                }

                // 认主模式（无毛玻璃或连续流不可用回退）：倒计时期间动键鼠改为记录待核验请求并在 1.2 秒节流到达后自动触发主人核验
                if (hasCountdownInput && requireOwnerCountdown)
                {
                    _pendingCountdownInputVerify = true;
                }

                if (_pendingCountdownInputVerify && requireOwnerCountdown &&
                    (_hooks.UtcNow() - _lastCountdownInputVerifyUtc).TotalSeconds >= 1.2)
                {
                    _pendingCountdownInputVerify = false;
                    _lastCountdownInputVerifyUtc = _hooks.UtcNow();
                    await VerifyOwnerDuringCountdownAsync("倒计时期间检测到键鼠操作");
                }
                return;
            }

            // 3. 非倒计时状态下探测键鼠输入：
            //    先只读窥探不急于改写 EffectiveIdleStartTick，确保触发警戒验主时若遇陌生人/遮罩倒计时/异常，空闲基线绝不被提前归零！
            uint idleSeconds;
            bool hasNewUserInput = false;
            uint idleSecondsBeforeInput = 0;
            uint detectedInputTick = 0;
            uint nowTick = _hooks.TickCount();

            if (_hooks.TryGetLastInputTick(out uint currentInputTick))
            {
                if (currentInputTick != _timing.LastKnownInputTick)
                {
                    hasNewUserInput = true;
                    detectedInputTick = currentInputTick;
                    idleSecondsBeforeInput = SmartLockTimingPolicy.ComputeSafeElapsedSeconds(currentInputTick, _timing.EffectiveIdleStartTick);
                }
                idleSeconds = SmartLockTimingPolicy.ComputeSafeElapsedSeconds(nowTick, _timing.EffectiveIdleStartTick);
            }
            else
            {
                idleSeconds = 0;
            }

            if (hasNewUserInput)
            {
                // 3A. 警戒后动键鼠即时验主（核心硬不变量，绝不退避，统一由 SmartLockTimingPolicy 判定）：
                var wakeAlertEval = _timing.EvaluateAlertWindow(_hooks.UtcNow(), idleSecondsBeforeInput, ownerMode, _verifyOnInputAfterIdle);
                if (wakeAlertEval.IsAlertArmed && Volatile.Read(ref _interactiveCameraOpCount) == 0)
                {
                    if (SyncRealSessionLockState(forceQuery: true))
                    {
                        return;
                    }
                    _timing.ConsumeInputEdgeOnly(detectedInputTick);
                    await RunWakeInputOwnerVerificationAsync(idleSecondsBeforeInput);
                    return;
                }

                // 3B. 正常活跃期 / 刚通过摄像头独处认主信任期（未满警戒时长）或基础模式：安全提交新输入基线，0 摄像头开销，并归零在岗退避
                (idleSeconds, bool wasHoldingOrBackedOff) = _timing.CommitUserInput(detectedInputTick, nowTick, ownerMode);
                UpdateStatusAndNotifyIfChanged(idleSeconds);
                if (wasHoldingOrBackedOff)
                {
                    StateChanged?.Invoke();
                }
                return;
            }

            // 4. 达到定时抽检阈值，唤醒摄像头检测一次（配置窗口正在手动测试/录入时暂缓后台定时巡检，避免硬件锁争抢）
            if (idleSeconds >= _timing.NextCameraCheckAtIdleSeconds &&
                Volatile.Read(ref _interactiveCameraOpCount) == 0)
            {
                if (SyncRealSessionLockState(forceQuery: true))
                {
                    return;
                }
                await RunScheduledCameraCheckAsync();
                return;
            }

            UpdateStatusAndNotifyIfChanged(idleSeconds);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 守护定时器 Tick 处理异常", ex);
        }
    }

    private static async Task ShowWakeCurtainAfterDelayAsync(long expectedGen, long expectedCheckId, int delayMs, CancellationToken delayToken)
    {
        try
        {
            await _hooks.DelayAsync(delayMs, delayToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (delayToken.IsCancellationRequested) return;

        _hooks.DispatchToUi(() =>
        {
            // 严格防止验主已完成后延迟回调才到达引发“幽灵遮罩卡死”
            if (delayToken.IsCancellationRequested ||
                _isShuttingDown ||
                expectedGen != _operationGeneration ||
                expectedCheckId != _activeCheckId ||
                !_isCheckingCamera ||
                _currentCheckKind != CameraCheckKind.WakeInputOwnerVerify ||
                !IsProtectionActive ||
                _isSessionLocked ||
                _isSuspended ||
                _isCountingDown ||
                !_privacyCurtainEnabled ||
                _hooks.IsCurtainActive())
            {
                return;
            }

            _hooks.ShowCurtainVerifying(
                "正在核验原主人身份...",
                "核验尚未完成，为保障隐私已临时遮屏，确认本人后立即恢复",
                "🛡️");
        });
    }

    private static void EnsureCountdownCurtainShown(string? hint = null)
    {
        if (!_isCountingDown || !_privacyCurtainEnabled || !_isSilentScheduledCountdown) return;
        _isSilentScheduledCountdown = false;
        _isSilentVerifyShieldFlipActive = false;
        if (!string.IsNullOrWhiteSpace(hint))
        {
            _countdownDynamicHint = hint;
        }
        _hooks.ShowCurtainCountdown(
            _countdownRequiresOwner,
            _countdownIsWakePrompt,
            Math.Max(1, _remainingCountdownSeconds),
            _countdownDynamicHint);
        UpdateLiveStatusText(PeekEffectiveIdleSeconds());
        StateChanged?.Invoke();
    }

    private static void EnsureCurtainShownBeforeAutoLock(
        string title = "已触发安全锁屏保护...",
        string subtitle = "正在进入 Windows 锁屏界面，请稍候",
        string icon = "🔒")
    {
        if (_privacyCurtainEnabled && !_hooks.IsCurtainActive())
        {
            _hooks.ShowCurtainVerifying(title, subtitle, icon);
        }
    }

    /// <summary>
    /// 触发点 A：空闲超过警戒阈值后突然检测到键鼠操作，立刻静默核验操作者是否为原主人
    /// </summary>
    private static async Task RunWakeInputOwnerVerificationAsync(uint idleSecondsBeforeInput)
    {
        if (_isShuttingDown || _isCheckingCamera || !IsProtectionActive || _isSessionLocked || _isSuspended) return;

        long myGen = _operationGeneration;
        long checkId = ++_activeCheckId;
        var cts = new CancellationTokenSource();
        _checkCts = cts;

        _isCheckingCamera = true;
        _currentCheckKind = CameraCheckKind.WakeInputOwnerVerify;
        _liveStatusText = "🛡️ 检测到空闲后操作键鼠，正在后台静默核验主人身份...";
        StateChanged?.Invoke();

        // 轨道一：绝不在动键鼠瞬间 15ms 内立刻加遮罩！先静默调用本地摄像头+ONNX 认主，
        // 同时启动自适应延迟保底遮罩定时器（[500ms, 1500ms] 硬封顶）：延迟内认出主人全程 0 遮罩放行，超时未确认立刻弹罩兜底。
        int curtainDelayMs = GetEffectiveWakeCurtainDelayMs();
        CancellationTokenSource? curtainDelayCts = null;
        Task? curtainDelayTask = null;
        if (_privacyCurtainEnabled)
        {
            curtainDelayCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            curtainDelayTask = ShowWakeCurtainAfterDelayAsync(myGen, checkId, curtainDelayMs, curtainDelayCts.Token);
        }

        try
        {
            var result = await _hooks.DetectPresenceAsync(
                preferredDeviceId: _cameraDeviceId,
                includePreviewImage: false,
                cancellationToken: cts.Token,
                verifyOwner: true,
                ownerSimilarityThreshold: _ownerSimilarityThreshold,
                captureStrangerEvidence: _intruderCaptureEnabled);

            try { curtainDelayCts?.Cancel(); } catch { }

            if (_isShuttingDown || myGen != _operationGeneration || !IsProtectionActive || _isSessionLocked || _isSuspended)
            {
                return;
            }

            if (result.IsCanceled)
            {
                return;
            }

            UpdateDegradedReasonFromResult(result);

            if (!result.IsSuccess)
            {
                // 防“捂住/遮挡摄像头或拔出 USB 摄像头再动鼠标”绕过：绝不静默放行！（视频通话独占占用仍兼容放行，不误锁开会）
                if (result.IsCameraObstructed || result.IsCameraHardwareMissing)
                {
                    bool missingHw = result.IsCameraHardwareMissing && !result.IsCameraObstructed;
                    string tag = missingHw ? "设备缺失" : "镜头遮挡";
                    string strictTag = missingHw ? "拔出拦截" : "遮挡拦截";
                    string desc = missingHw ? "摄像头硬件已断开/未检测到" : "摄像头画面全黑/疑似被遮挡";

                    if (_strictNoFaceOnInput)
                    {
                        EnsureCurtainShownBeforeAutoLock("检测到摄像头异常，正在执行安全锁屏...", "已触发隐私保护遮罩", "🚨");
                        _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 动键鼠时{desc} (严格模式瞬锁)";
                        AddHistoryLog(strictTag, "#FEE2E2", "#B91C1C", $"空闲 {idleSecondsBeforeInput}s 后动键鼠且{desc} (严格模式)，立即锁屏！");
                        LockWorkStationNow($"空闲 {idleSecondsBeforeInput} 秒后动键鼠且{desc} (严格模式)");
                    }
                    else
                    {
                        _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 动键鼠时{desc} (启动 {WakeNoFaceBufferSeconds}s 核验提示)";
                        AddHistoryLog(tag, "#FEF3C7", "#B45309", $"空闲 {idleSecondsBeforeInput}s 后动键鼠但{desc}，已弹出 {WakeNoFaceBufferSeconds} 秒核验提示，超时未恢复核验将自动锁屏");
                        StartCountdown(
                            WakeNoFaceBufferSeconds,
                            requireOwnerVerification: true,
                            isWakeInputPrompt: true,
                            initialHint: missingHw
                                ? "未检测到摄像头硬件（可能已拔出/断开）：请重新连接并正对镜头核验主人，否则将自动锁屏"
                                : "摄像头画面全黑/被遮挡：请移开遮挡并正对镜头核验主人，否则将自动锁屏",
                            showCurtainImmediately: true);
                    }
                    return;
                }

                ResetEffectiveIdleBaseline();
                _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 动键鼠验主跳过: {result.Message}";
                AddHistoryLog("验主跳过", "#FEF3C7", "#B45309", $"空闲 {idleSecondsBeforeInput}s 后动键鼠 · {result.Message}，本次暂不锁屏");
                return;
            }

            if (result.IsOwnerMatched)
            {
                // 确认为原主人 -> 记录本机真实耗时供自适应学习；若未弹罩则全程 0 遮罩放行，若已弹罩则立即平滑撤罩
                RecordOwnerVerifyElapsedMs(result.ElapsedMilliseconds);
                if (_hooks.IsCurtainActive())
                {
                    _hooks.DismissCurtainWithFade();
                }
                AcceptOwnerVerifiedInput(result);
                string multiNote = result.FaceCount > 1 ? $"，同框 {result.FaceCount} 张近距人脸(未授予免验信任期)" : string.Empty;
                _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 动键鼠验主通过 (相似度 {result.BestOwnerSimilarity:F2}, {result.ElapsedMilliseconds}ms)";
                AddHistoryLog(
                    "验主通过",
                    "#DCFCE7",
                    "#15803D",
                    $"空闲 {idleSecondsBeforeInput}s 后键鼠恢复，确认为原主人 (相似度 {result.BestOwnerSimilarity:F2} ≥ {_ownerSimilarityThreshold:F2}{multiNote}，耗时 {result.ElapsedMilliseconds}ms)，已放行");
                return;
            }

            if (result.IsStrangerDetected)
            {
                // 若已开启毛玻璃遮罩，且相似度处于 [0.20, 阈值) 的疑似本人仰头看副屏/托腮区间，保持/弹出毛玻璃遮屏并给 5 秒转头复核缓冲，避免差几分误锁本人
                if (_privacyCurtainEnabled && result.BestOwnerSimilarity >= AmbiguousOwnerPoseMinSimilarity)
                {
                    RememberPendingStrangerEvidence(result, $"空闲 {idleSecondsBeforeInput}s 后动键鼠");
                    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 动键鼠疑似侧脸/仰角 (相似度 {result.BestOwnerSimilarity:F2}, 启动 {WakeNoFaceBufferSeconds}s 复核)";
                    AddHistoryLog(
                        "待核验主人",
                        "#FEF3C7",
                        "#B45309",
                        $"空闲 {idleSecondsBeforeInput}s 后动键鼠，人脸相似度 {result.BestOwnerSimilarity:F2} 接近但低于阈值 {_ownerSimilarityThreshold:F2}（疑似看副屏/侧脸），已遮屏启动 {WakeNoFaceBufferSeconds} 秒正脸复核");
                    StartCountdown(
                        WakeNoFaceBufferSeconds,
                        requireOwnerVerification: true,
                        isWakeInputPrompt: true,
                        initialHint: $"检测到侧脸或仰角 (相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})：请正对主屏摄像头完成核验",
                        showCurtainImmediately: true);
                    return;
                }

                // 真陌生人特征 (相似度 < 0.20) 或未启用毛玻璃罩 -> 锁屏前补弹防闪屏遮罩并立即瞬锁
                if (IsConfirmedStrangerSimilarity(result.BestOwnerSimilarity))
                {
                    EnsureCurtainShownBeforeAutoLock("检测到非主人，正在执行安全锁屏...", "已触发隐私保护遮罩", "🚨");
                    EnqueueStrangerEvidenceIfEnabled(result, $"空闲 {idleSecondsBeforeInput}s 后动键鼠");
                    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 拦截非主人操作 (相似度 {result.BestOwnerSimilarity:F2}, {result.ElapsedMilliseconds}ms)";
                    AddHistoryLog(
                        "陌生人拦截",
                        "#FEE2E2",
                        "#B91C1C",
                        $"空闲 {idleSecondsBeforeInput}s 后键鼠被操作，检测到非主人人脸 (最高相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2}，耗时 {result.ElapsedMilliseconds}ms)，立即锁屏！");
                    LockWorkStationNow($"空闲 {idleSecondsBeforeInput} 秒后检测到非主人操作电脑 (相似度 {result.BestOwnerSimilarity:F2})");
                }
                else
                {
                    EnsureCurtainShownBeforeAutoLock();
                    EnqueuePoseUnconfirmedEvidenceIfEnabled(result);
                    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 动键鼠姿态未确认锁屏 (相似度 {result.BestOwnerSimilarity:F2}, {result.ElapsedMilliseconds}ms)";
                    AddHistoryLog(
                        "姿态未确认",
                        "#FEF3C7",
                        "#B45309",
                        $"空闲 {idleSecondsBeforeInput}s 后键鼠被操作，人脸相似度 {result.BestOwnerSimilarity:F2} 低于阈值 {_ownerSimilarityThreshold:F2}（疑似侧脸/未转正，未启用毛玻璃缓冲），已安全锁屏");
                    LockWorkStationNow($"空闲 {idleSecondsBeforeInput} 秒后动键鼠未确认主人正脸姿态 (相似度 {result.BestOwnerSimilarity:F2})");
                }
                return;
            }

            // 动键鼠时镜头前未拍到人脸（例如冷启动未收敛、侧身伸手点鼠标、背光太暗或刻意避开镜头）
            string lightNote = result.IsLowLight ? $"，环境偏暗(亮度 {result.AverageLuminance}/255)" : string.Empty;
            if (_strictNoFaceOnInput)
            {
                if (_privacyCurtainEnabled)
                {
                    // 严格安全模式 + 已开启毛玻璃隐私罩：绝不豁免且不暴露桌面内容，
                    // 立即全屏遮屏并启动 3 秒连续认主复核（仅确认原主人才撤罩，超时/异常/非主人一律锁屏）
                    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 动键鼠未见正脸 (严格遮屏复核 {StrictWakeNoFaceReviewSeconds}s, {result.ElapsedMilliseconds}ms)";
                    AddHistoryLog(
                        "严格遮屏复核",
                        "#FEF3C7",
                        "#B45309",
                        $"空闲 {idleSecondsBeforeInput}s 后键鼠被操作但初检未识别到主人人脸{lightNote} (严格模式，耗时 {result.ElapsedMilliseconds}ms)，已立即全屏遮屏并启动 {StrictWakeNoFaceReviewSeconds} 秒连续认主复核，超时未认出主人即锁屏");
                    StartCountdown(
                        StrictWakeNoFaceReviewSeconds,
                        requireOwnerVerification: true,
                        isWakeInputPrompt: true,
                        initialHint: $"严格模式遮屏复核中（{StrictWakeNoFaceReviewSeconds} 秒）：请正对镜头确认原主人身份，超时未认出将立即锁屏",
                        showCurtainImmediately: true);
                }
                else
                {
                    EnsureCurtainShownBeforeAutoLock();
                    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 动键鼠未见主人人脸 (严格模式瞬锁, {result.ElapsedMilliseconds}ms)";
                    AddHistoryLog(
                        "严格拦截",
                        "#FEE2E2",
                        "#B91C1C",
                        $"空闲 {idleSecondsBeforeInput}s 后键鼠被操作但镜头前未识别到主人人脸{lightNote} (严格模式·未开遮罩，耗时 {result.ElapsedMilliseconds}ms)，立即锁屏");
                    LockWorkStationNow($"空闲 {idleSecondsBeforeInput} 秒后动键鼠且未识别到主人人脸 (严格模式)");
                }
            }
            else
            {
                _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 动键鼠未见正脸 (启动 {WakeNoFaceBufferSeconds}s 核验缓冲)";
                AddHistoryLog(
                    "待核验主人",
                    "#FEF3C7",
                    "#B45309",
                    $"空闲 {idleSecondsBeforeInput}s 后键鼠被操作，暂未识别到主人正脸{lightNote} (耗时 {result.ElapsedMilliseconds}ms)，已弹出 {WakeNoFaceBufferSeconds} 秒核验提示");
                StartCountdown(WakeNoFaceBufferSeconds, requireOwnerVerification: true, isWakeInputPrompt: true, showCurtainImmediately: true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 空闲后动键鼠即时验主异常", ex);
            if (!_isShuttingDown && myGen == _operationGeneration && IsProtectionActive && !_isSessionLocked && !_isSuspended)
            {
                ResetEffectiveIdleBaseline();
            }
        }
        finally
        {
            if (curtainDelayCts != null)
            {
                try { curtainDelayCts.Cancel(); } catch { }
                if (curtainDelayTask == null || curtainDelayTask.IsCompleted)
                {
                    curtainDelayCts.Dispose();
                }
                else
                {
                    CancellationTokenSource ctsToDispose = curtainDelayCts;
                    _ = curtainDelayTask.ContinueWith(
                        _ => ctsToDispose.Dispose(),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }

            if (checkId == _activeCheckId)
            {
                _isCheckingCamera = false;
                _currentCheckKind = CameraCheckKind.None;
                if (ReferenceEquals(_checkCts, cts))
                {
                    _checkCts = null;
                }
                if (!_isCountingDown && !_hooks.IsCurtainHoldingForLock() && _hooks.IsCurtainActive())
                {
                    _hooks.DismissCurtainWithFade();
                }
                UpdateLiveStatusText(PeekEffectiveIdleSeconds());
            }
            cts.Dispose();
            StateChanged?.Invoke();
        }
    }

    private static void HandleScheduledCameraFailureSafety(
        uint currentIdleSeconds,
        bool ownerMode,
        string message,
        bool updateDegradedReason = true,
        bool showCurtainImmediately = false,
        bool triggeredByPauseExpiry = false)
    {
        if (updateDegradedReason)
        {
            SetDegradedReason($"摄像头不可用，离席检测能力退化: {message}");
        }
        string checkPrefix = triggeredByPauseExpiry ? "暂停到期立即巡检" : $"空闲 {currentIdleSeconds}s";
        _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 摄像头未就绪，进入安全核验: {message}";
        if (_countdownSeconds <= 0)
        {
            EnsureCurtainShownBeforeAutoLock();
            AddHistoryLog("设备异常锁屏", "#FEE2E2", "#B91C1C", $"{checkPrefix} · {message}，零倒计时配置下按安全策略锁屏");
            LockWorkStationNow(triggeredByPauseExpiry
                ? $"暂停到期立即巡检摄像头不可用 ({message})"
                : $"空闲 {currentIdleSeconds} 秒且摄像头不可用 ({message})");
            return;
        }

        AddHistoryLog("设备异常复核", "#FEF3C7", "#B45309", $"{checkPrefix} · {message}，启动 {_countdownSeconds}s 安全核验，截止仍不可用将锁屏");
        StartCountdown(
            _countdownSeconds,
            requireOwnerVerification: ownerMode,
            isWakeInputPrompt: false,
            initialHint: "摄像头暂时不可用：系统将继续尝试核验，截止时间仍无法确认在岗将自动锁屏",
            showCurtainImmediately: showCurtainImmediately);
    }

    /// <summary>
    /// 触发点 B：定时空闲巡检（基础模式检测有人/无人；认主模式核验是否为原主人，发现真陌生人直接遮屏瞬锁，暗光/侧脸/暂无人进入无遮罩静默复核）
    /// </summary>
    private static async Task RunScheduledCameraCheckAsync(bool triggeredByPauseExpiry = false)
    {
        if (_isShuttingDown || _isCheckingCamera || !IsProtectionActive || _isSessionLocked || _isSuspended) return;

        bool ownerMode = IsOwnerVerificationActive;
        long myGen = _operationGeneration;
        long checkId = ++_activeCheckId;
        var cts = new CancellationTokenSource();
        _checkCts = cts;

        _isCheckingCamera = true;
        _currentCheckKind = ownerMode ? CameraCheckKind.ScheduledOwnerCheck : CameraCheckKind.ScheduledBasicCheck;
        _isCurrentCheckPauseExpiry = triggeredByPauseExpiry;
        _scheduledCheckStartedUtc = _hooks.UtcNow();
        uint inputTickAtStart = _timing.LastKnownInputTick;
        _liveStatusText = triggeredByPauseExpiry
            ? (ownerMode
                ? "📸 暂停已到期恢复，正在立即核验屏幕前是否为原主人..."
                : "📸 暂停已到期恢复，正在立即检测屏幕前是否有人...")
            : (ownerMode
                ? "📸 空闲达标，正在静默核验屏幕前是否为原主人..."
                : "📸 空闲达标，正在静默检测屏幕前是否有人...");
        StateChanged?.Invoke();

        try
        {
            var result = await _hooks.DetectPresenceAsync(
                preferredDeviceId: _cameraDeviceId,
                includePreviewImage: false,
                cancellationToken: cts.Token,
                verifyOwner: ownerMode,
                ownerSimilarityThreshold: _ownerSimilarityThreshold,
                captureStrangerEvidence: ownerMode && _intruderCaptureEnabled);

            if (_isShuttingDown || myGen != _operationGeneration || !IsProtectionActive || _isSessionLocked || _isSuspended)
            {
                return;
            }

            bool inputOccurredDuringCheck =
                _hooks.TryGetLastInputTick(out uint latestTick) && latestTick != inputTickAtStart;

            // 基础模式下：抽检期间只要动过键鼠就直接信任并重置；认主模式下必须先看摄像头身份判定结果！
            if (!ownerMode && inputOccurredDuringCheck)
            {
                _ = TryConsumeAndCommitBasicInput(out _);
                _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 抽检期间检测到键鼠活动 (在岗)";
                AddHistoryLog("键鼠活跃", "#DCFCE7", "#15803D", "摄像头抽检期间检测到键鼠操作，重置空闲计时");
                return;
            }

            uint currentIdleAfterCheck = PeekEffectiveIdleSeconds();
            string checkPrefix = triggeredByPauseExpiry ? "暂停到期立即巡检" : $"空闲 {currentIdleAfterCheck}s";

            if (result.IsCanceled)
            {
                return;
            }

            UpdateDegradedReasonFromResult(result);

            if (!result.IsSuccess)
            {
                // 防“定时巡检瞬间遮挡/拔出摄像头 + 动键鼠”组合绕过：绝不静默退避！
                if (ownerMode && inputOccurredDuringCheck && (result.IsCameraObstructed || result.IsCameraHardwareMissing))
                {
                    bool missingHw = result.IsCameraHardwareMissing && !result.IsCameraObstructed;
                    string desc = missingHw ? "摄像头硬件断开/未检测到" : "摄像头被遮挡";
                    if (_strictNoFaceOnInput)
                    {
                        EnsureCurtainShownBeforeAutoLock("检测到摄像头异常，正在执行安全锁屏...", "已触发隐私保护遮罩", "🚨");
                        AddHistoryLog(missingHw ? "拔出拦截" : "遮挡拦截", "#FEE2E2", "#B91C1C", $"巡检期间检测到键鼠操作且{desc} (严格模式)，立即锁屏！");
                        LockWorkStationNow($"巡检期间动键鼠且{desc} (严格模式)");
                    }
                    else
                    {
                        AddHistoryLog(missingHw ? "设备缺失" : "镜头遮挡", "#FEF3C7", "#B45309", $"巡检期间检测到键鼠操作但{desc}，已弹出 {WakeNoFaceBufferSeconds} 秒核验提示");
                        StartCountdown(
                            WakeNoFaceBufferSeconds,
                            requireOwnerVerification: true,
                            isWakeInputPrompt: true,
                            initialHint: missingHw
                                ? "未检测到摄像头硬件（可能已拔出/断开）：请重新连接并正对镜头核验主人，否则将自动锁屏"
                                : "摄像头画面全黑/被遮挡：请移开遮挡并正对镜头核验主人，否则将自动锁屏",
                            showCurtainImmediately: true);
                    }
                    return;
                }

                if (result.IsCameraBusy)
                {
                    _timing.OnRetryBackoff(currentIdleAfterCheck);
                    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 摄像头被外部应用占用: {result.Message}";
                    AddHistoryLog("设备占用", "#FEF3C7", "#B45309", $"{checkPrefix} · {result.Message}（将在默认 {RecheckIntervalSeconds}s 后重试）");
                    return;
                }

                HandleScheduledCameraFailureSafety(
                    currentIdleAfterCheck,
                    ownerMode,
                    result.Message,
                    updateDegradedReason: false,
                    showCurtainImmediately: inputOccurredDuringCheck,
                    triggeredByPauseExpiry: triggeredByPauseExpiry);
                return;
            }

            if (ownerMode)
            {
                if (result.IsOwnerMatched)
                {
                    RecordOwnerVerifyElapsedMs(result.ElapsedMilliseconds);
                    if (inputOccurredDuringCheck)
                    {
                        AcceptOwnerVerifiedInput(result);
                        string multiNote = result.FaceCount > 1 ? $"，同框 {result.FaceCount} 张近距人脸(未授予免验信任期)" : string.Empty;
                        string inputVerifyPrefix = triggeredByPauseExpiry ? "暂停到期立即巡检期间键鼠恢复" : "抽检期间键鼠恢复";
                        _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 主人恢复操作 (相似度 {result.BestOwnerSimilarity:F2}, {result.ElapsedMilliseconds}ms)";
                        AddHistoryLog("验主通过", "#DCFCE7", "#15803D", $"{inputVerifyPrefix}，确认为原主人 (相似度 {result.BestOwnerSimilarity:F2}{multiNote}，耗时 {result.ElapsedMilliseconds}ms)，已重置空闲计时与复检退避");
                    }
                    else
                    {
                        string farNote = result.IgnoredFarFaceCount > 0 ? $"，已忽略 {result.IgnoredFarFaceCount} 张远景人脸" : string.Empty;

                        // 同框检测到多张近距人脸：哪怕其中一张匹配主人，立刻暂停退避并重置回默认基础间隔，且绝不授予信任免验期
                        if (result.FaceCount > 1)
                        {
                            _timing.OnMultiFaceOwnerPresenceConfirmed(currentIdleAfterCheck);
                            _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 主人在岗·同框多脸暂停退避 (相似度 {result.BestOwnerSimilarity:F2}, {result.ElapsedMilliseconds}ms)";
                            AddHistoryLog(
                                "多脸重置",
                                "#FEF3C7",
                                "#B45309",
                                $"{checkPrefix} · 确认为原主人但同框检测到 {result.FaceCount} 张近距人脸 (相似度 {result.BestOwnerSimilarity:F2} ≥ {_ownerSimilarityThreshold:F2}{farNote}，耗时 {result.ElapsedMilliseconds}ms)，已暂停退避并重置为默认 {RecheckIntervalSeconds}s 后复检（保持警戒武装，不授予免验信任期）");
                        }
                        else
                        {
                            var schedule = _timing.OnSoloOwnerPresenceConfirmed(_hooks.UtcNow(), currentIdleAfterCheck, ownerMode);
                            int nextRecheckSec = schedule.EffectiveIntervalSeconds;
                            bool isBackedOff = schedule.IsBackoffActive;
                            string backoffNote = isBackedOff
                                ? $"复检已平滑退避至 {nextRecheckSec}s{(schedule.IsAtBackoffCap ? "(上限)" : string.Empty)}（默认 {schedule.DefaultIntervalSeconds}s / 上限 {schedule.MaxBackoffCapSeconds}s，连续第 {schedule.ConsecutiveSoloConfirmations} 次独处认主）"
                                : (schedule.IsBackoffConfiguredActive
                                    ? $"按默认 {nextRecheckSec}s 后复检（连续 {schedule.ConsecutiveSoloConfirmations}/{BackoffTriggerConfirmations} 次独处认主）"
                                    : $"按默认 {nextRecheckSec}s 固定复检");

                            _lastCheckSummary = isBackedOff
                                ? $"{DateTime.Now:HH:mm:ss} 主人在岗·退避{nextRecheckSec}s (相似度 {result.BestOwnerSimilarity:F2}, {result.ElapsedMilliseconds}ms)"
                                : $"{DateTime.Now:HH:mm:ss} 主人在岗 (相似度 {result.BestOwnerSimilarity:F2}, {result.ElapsedMilliseconds}ms)";
                            AddHistoryLog(
                                isBackedOff ? "退避岗保" : "主人岗保",
                                isBackedOff ? "#EFF6FF" : "#DCFCE7",
                                isBackedOff ? "#1D4ED8" : "#15803D",
                                $"{checkPrefix} · 确认为原主人独处屏前 (相似度 {result.BestOwnerSimilarity:F2} ≥ {_ownerSimilarityThreshold:F2}{farNote}，耗时 {result.ElapsedMilliseconds}ms)，{backoffNote}");
                        }
                    }
                    return;
                }

                if (result.IsStrangerDetected)
                {
                    if (!inputOccurredDuringCheck)
                    {
                        if (IsConfirmedStrangerSimilarity(result.BestOwnerSimilarity))
                        {
                            // < 0.20 真陌生人：第一时间遮罩 + 留证 + 瞬锁
                            if (result.BestOwnerSimilarity < AmbiguousOwnerPoseMinSimilarity)
                            {
                                EnsureCurtainShownBeforeAutoLock("检测到非主人，正在执行安全锁屏...", "已触发隐私保护遮罩", "🚨");
                                EnqueueStrangerEvidenceIfEnabled(result, "定时巡检(屏前停留)");
                                _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 发现非主人 (相似度 {result.BestOwnerSimilarity:F2}, 立即锁屏)";
                                AddHistoryLog(
                                    "陌生人拦截",
                                    "#FEE2E2",
                                    "#B91C1C",
                                    $"{checkPrefix} · 检测到非主人人脸正在屏幕前停留/查看 (最高相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2}，耗时 {result.ElapsedMilliseconds}ms)，立即锁屏！");
                                LockWorkStationNow($"定时巡检检测到非主人人脸正在屏幕前停留/查看 (相似度 {result.BestOwnerSimilarity:F2})");
                                return;
                            }

                            // [0.20, ConfirmedStrangerMaxSimilarity)：立即弹出全屏遮罩 + 5 秒每秒自动复核
                            if (_privacyCurtainEnabled)
                            {
                                RememberPendingStrangerEvidence(result, "定时巡检(屏前停留)");
                                _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 巡检疑似非主人 (相似度 {result.BestOwnerSimilarity:F2}, 启动 {WakeNoFaceBufferSeconds}s 遮屏复核)";
                                AddHistoryLog(
                                    "待核验主人",
                                    "#FEF3C7",
                                    "#B45309",
                                    $"{checkPrefix} · 定时巡检人脸相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2}（疑似非主人停留），已立即弹出毛玻璃罩并启动 {WakeNoFaceBufferSeconds} 秒每秒自动复核（退避已归零）");
                                StartCountdown(
                                    WakeNoFaceBufferSeconds,
                                    requireOwnerVerification: true,
                                    isWakeInputPrompt: true,
                                    initialHint: $"定时巡检未确认原主人 (相似度 {result.BestOwnerSimilarity:F2})：请正对主屏摄像头，系统每秒自动核验",
                                    throttleInitialMouseInput: false,
                                    showCurtainImmediately: true);
                                return;
                            }
                        }
                        else if (_privacyCurtainEnabled)
                        {
                            // [ConfirmedStrangerMaxSimilarity, 阈值) 暗光/侧脸：进入无遮罩静默连续复核，不打断看电影/阅读
                            RememberPendingStrangerEvidence(result, "定时巡检(屏前停留)");
                            _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 巡检疑似侧脸/暗光 (相似度 {result.BestOwnerSimilarity:F2}, 启动 {WakeNoFaceBufferSeconds}s 静默复核)";
                            AddHistoryLog(
                                "待核验主人",
                                "#FEF3C7",
                                "#B45309",
                                $"{checkPrefix} · 定时巡检人脸相似度 {result.BestOwnerSimilarity:F2} 接近但低于阈值 {_ownerSimilarityThreshold:F2}（疑似侧脸/暗光），已启动 {WakeNoFaceBufferSeconds} 秒无遮罩静默连续复核（退避已归零）");
                            StartCountdown(
                                WakeNoFaceBufferSeconds,
                                requireOwnerVerification: true,
                                isWakeInputPrompt: true,
                                initialHint: $"定时巡检未确认正脸 (相似度 {result.BestOwnerSimilarity:F2})：正在静默每秒自动核验，面向镜头即可保持不锁屏",
                                throttleInitialMouseInput: false,
                                showCurtainImmediately: false);
                            return;
                        }
                    }

                    // 巡检期间伴随键鼠操作或未启用毛玻璃罩 -> 锁屏前补弹防闪屏遮罩并立即锁屏（仅高置信非主人保存入侵留证）
                    string actionNote = inputOccurredDuringCheck ? "且正在操作键鼠" : "正在屏幕前停留/查看";
                    if (IsConfirmedStrangerSimilarity(result.BestOwnerSimilarity))
                    {
                        EnsureCurtainShownBeforeAutoLock("检测到非主人，正在执行安全锁屏...", "已触发隐私保护遮罩", "🚨");
                        EnqueueStrangerEvidenceIfEnabled(result, inputOccurredDuringCheck ? "定时巡检(操作键鼠)" : "定时巡检(屏前停留)");
                        _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 发现非主人 (相似度 {result.BestOwnerSimilarity:F2}, 立即锁屏)";
                        AddHistoryLog(
                            "陌生人拦截",
                            "#FEE2E2",
                            "#B91C1C",
                            $"{checkPrefix} · 检测到非主人人脸{actionNote} (最高相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2}，耗时 {result.ElapsedMilliseconds}ms)，立即锁屏！");
                        LockWorkStationNow($"定时巡检检测到非主人人脸{actionNote} (相似度 {result.BestOwnerSimilarity:F2})");
                    }
                    else
                    {
                        EnsureCurtainShownBeforeAutoLock();
                        EnqueuePoseUnconfirmedEvidenceIfEnabled(result);
                        _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 巡检姿态未确认锁屏 (相似度 {result.BestOwnerSimilarity:F2})";
                        AddHistoryLog(
                            "姿态未确认",
                            "#FEF3C7",
                            "#B45309",
                            $"{checkPrefix} · 巡检人脸相似度 {result.BestOwnerSimilarity:F2} 低于阈值 {_ownerSimilarityThreshold:F2}（{actionNote}，疑似侧脸/未转正），已执行安全锁屏");
                        LockWorkStationNow($"定时巡检未确认主人正脸姿态 (相似度 {result.BestOwnerSimilarity:F2})");
                    }
                    return;
                }

                // 认主模式下画面无人脸
                if (inputOccurredDuringCheck)
                {
                    if (_strictNoFaceOnInput)
                    {
                        if (_privacyCurtainEnabled)
                        {
                            _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 巡检动键鼠未见正脸 (严格遮屏复核 {StrictWakeNoFaceReviewSeconds}s)";
                            AddHistoryLog(
                                "严格遮屏复核",
                                "#FEF3C7",
                                "#B45309",
                                $"巡检期间检测到键鼠操作但初检未识别到主人人脸 (严格模式)，已立即全屏遮屏并启动 {StrictWakeNoFaceReviewSeconds} 秒连续认主复核，超时未认出主人即锁屏");
                            StartCountdown(
                                StrictWakeNoFaceReviewSeconds,
                                requireOwnerVerification: true,
                                isWakeInputPrompt: true,
                                initialHint: $"严格模式遮屏复核中（{StrictWakeNoFaceReviewSeconds} 秒）：请正对镜头确认原主人身份，超时未认出将立即锁屏",
                                showCurtainImmediately: true);
                        }
                        else
                        {
                            EnsureCurtainShownBeforeAutoLock();
                            AddHistoryLog("严格拦截", "#FEE2E2", "#B91C1C", "巡检期间检测到键鼠操作但未识别到主人人脸 (严格模式·未开遮罩)，立即锁屏");
                            LockWorkStationNow("巡检期间动键鼠但未识别到主人人脸 (严格模式)");
                        }
                    }
                    else
                    {
                        AddHistoryLog("待核验主人", "#FEF3C7", "#B45309", $"巡检期间检测到键鼠操作，暂未识别到主人正脸，启动 {WakeNoFaceBufferSeconds} 秒核验提示");
                        StartCountdown(WakeNoFaceBufferSeconds, requireOwnerVerification: true, isWakeInputPrompt: true, showCurtainImmediately: true);
                    }
                    return;
                }
            }
            else if (result.HasFace)
            {
                // 基础模式：检测到近距人脸即保持不锁屏（基础模式不做退避，保持固定复检间隔）
                _timing.OnBasicFacePresenceConfirmed(currentIdleAfterCheck);
                string farNote = result.IgnoredFarFaceCount > 0 ? $"，已忽略 {result.IgnoredFarFaceCount} 张远景人脸" : string.Empty;
                _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 在岗 ({result.FaceCount} 张人脸, {result.ElapsedMilliseconds}ms)";
                AddHistoryLog(
                    "在岗保持",
                    "#DCFCE7",
                    "#15803D",
                    $"{checkPrefix} · 检测到屏幕前有人 ({result.FaceCount} 张近距人脸{farNote}，耗时 {result.ElapsedMilliseconds}ms)，保持不锁屏，{RecheckIntervalSeconds}s 后复检");
                return;
            }

            // 画面中无近距离人脸 -> 触发离席锁屏或进入无遮罩静默连续复核倒计时
            string lowLightNote = result.IsLowLight ? $"，环境偏暗(亮度 {result.AverageLuminance}/255)" : string.Empty;
            string farNoteNoFace = result.IgnoredFarFaceCount > 0 ? $"，已忽略 {result.IgnoredFarFaceCount} 张远景路人" : string.Empty;
            _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 离席 (未检测到在岗人脸{farNoteNoFace}{lowLightNote}, {result.ElapsedMilliseconds}ms)";
            if (_countdownSeconds <= 0)
            {
                EnsureCurtainShownBeforeAutoLock();
                AddHistoryLog(
                    "离席锁屏",
                    "#FEE2E2",
                    "#B91C1C",
                    $"{checkPrefix} · 屏幕前未检测到人脸{farNoteNoFace}{lowLightNote} (耗时 {result.ElapsedMilliseconds}ms)，立即锁屏");
                LockWorkStationNow(triggeredByPauseExpiry
                    ? "暂停到期立即巡检未检测到人脸"
                    : $"空闲 {currentIdleAfterCheck} 秒且未检测到人脸");
            }
            else
            {
                AddHistoryLog(
                    "离席倒计时",
                    "#FEF3C7",
                    "#B45309",
                    $"{checkPrefix} · 屏幕前未检测到人脸{farNoteNoFace}{lowLightNote} (耗时 {result.ElapsedMilliseconds}ms)，启动 {_countdownSeconds} 秒锁屏缓冲倒计时");
                StartCountdown(_countdownSeconds, requireOwnerVerification: ownerMode, isWakeInputPrompt: false, showCurtainImmediately: false);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 定时摄像头在岗抽检异常", ex);
            if (!_isShuttingDown && myGen == _operationGeneration && IsProtectionActive && !_isSessionLocked && !_isSuspended)
            {
                bool inputDuringException =
                    _hooks.TryGetLastInputTick(out uint latestTick) && latestTick != inputTickAtStart;
                HandleScheduledCameraFailureSafety(
                    PeekEffectiveIdleSeconds(),
                    ownerMode,
                    $"摄像头巡检未预期异常: {ex.Message}",
                    showCurtainImmediately: ownerMode && inputDuringException,
                    triggeredByPauseExpiry: triggeredByPauseExpiry);
            }
        }
        finally
        {
            if (checkId == _activeCheckId)
            {
                _isCheckingCamera = false;
                _currentCheckKind = CameraCheckKind.None;
                _isCurrentCheckPauseExpiry = false;
                _scheduledCheckStartedUtc = DateTime.MinValue;
                if (ReferenceEquals(_checkCts, cts))
                {
                    _checkCts = null;
                }
                if (!_isCountingDown && !_hooks.IsCurtainHoldingForLock() && _hooks.IsCurtainActive())
                {
                    _hooks.DismissCurtainWithFade();
                }
                UpdateLiveStatusText(PeekEffectiveIdleSeconds());
            }
            cts.Dispose();
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// 认主模式防绕过核心：倒计时期间有人动鼠标/按键盘或点击取消按钮时，必须核验确认为原主人才允许取消倒计时；若为非主人立即瞬锁！
    /// </summary>
    private static async Task VerifyOwnerDuringCountdownAsync(string triggerSource)
    {
        if (_isShuttingDown || _isCheckingCamera || !_isCountingDown || !IsProtectionActive || _isSessionLocked || _isSuspended) return;

        long myGen = _operationGeneration;
        long checkId = ++_activeCheckId;
        var cts = new CancellationTokenSource();
        _checkCts = cts;

        _isCheckingCamera = true;
        _pendingCountdownInputVerify = false;
        _currentCheckKind = CameraCheckKind.CountdownCancelOwnerVerify;
        _liveStatusText = "🛡️ 正在核验操作者是否为原主人...";
        ShowCountdownVerifyingUi(verifyingOwner: true);
        StateChanged?.Invoke();

        try
        {
            var result = await _hooks.DetectPresenceAsync(
                preferredDeviceId: _cameraDeviceId,
                includePreviewImage: false,
                cancellationToken: cts.Token,
                verifyOwner: true,
                ownerSimilarityThreshold: _ownerSimilarityThreshold,
                captureStrangerEvidence: _intruderCaptureEnabled);

            if (_isShuttingDown || myGen != _operationGeneration || !_isCountingDown || !IsProtectionActive || _isSessionLocked || _isSuspended)
            {
                return;
            }

            if (result.IsCanceled) return;

            UpdateDegradedReasonFromResult(result);

            if (result.IsSuccess && result.IsOwnerMatched)
            {
                AcceptOwnerVerifiedInput(result);
                CancelCountdown($"{triggerSource}，核验确认为原主人 (相似度 {result.BestOwnerSimilarity:F2})，已取消锁屏", logCancel: true);
                return;
            }

            if (result.IsSuccess && result.IsStrangerDetected)
            {
                // 若毛玻璃罩已全屏遮蔽，且相似度处于 [0.20, 阈值) 的疑似本人转头中区间，不提前打断缓冲，暂存留证并继续等待剩余秒数
                if (_hooks.IsCurtainActive() && result.BestOwnerSimilarity >= AmbiguousOwnerPoseMinSimilarity)
                {
                    RememberPendingStrangerEvidence(result, "倒计时期间试图取消");
                }
                else if (IsConfirmedStrangerSimilarity(result.BestOwnerSimilarity))
                {
                    EnsureCurtainShownBeforeAutoLock("检测到非主人，正在执行安全锁屏...", "已触发隐私保护遮罩", "🚨");
                    EnqueueStrangerEvidenceIfEnabled(result, "倒计时期间试图取消");
                    AddHistoryLog(
                        "陌生人拦截",
                        "#FEE2E2",
                        "#B91C1C",
                        $"{triggerSource}，识别到非主人人脸试图取消倒计时 (相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})，立即锁屏！");
                    LockWorkStationNow($"{triggerSource}且识别到非主人人脸 (相似度 {result.BestOwnerSimilarity:F2})");
                    return;
                }
                else
                {
                    EnsureCurtainShownBeforeAutoLock();
                    EnqueuePoseUnconfirmedEvidenceIfEnabled(result);
                    AddHistoryLog(
                        "姿态未确认",
                        "#FEF3C7",
                        "#B45309",
                        $"{triggerSource}，人脸相似度 {result.BestOwnerSimilarity:F2} 低于阈值 {_ownerSimilarityThreshold:F2}（疑似侧脸/未转正，未启用毛玻璃缓冲），已安全锁屏");
                    LockWorkStationNow($"{triggerSource}但未确认主人正脸姿态 (相似度 {result.BestOwnerSimilarity:F2})");
                    return;
                }
            }

            // 未识别到主人人脸、处于转头过渡态或设备暂不可用：不取消倒计时，继续按原截止时间推进
            int remain = (int)Math.Ceiling((_countdownDeadlineUtc - _hooks.UtcNow()).TotalSeconds);
            if (remain > 0)
            {
                _remainingCountdownSeconds = remain;
                string hint = result.IsSuccess
                    ? (result.IsStrangerDetected
                        ? $"暂未认出原主人正脸 (相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})，请正对摄像头（倒计时继续）"
                        : "暂未拍到主人正脸，请正对摄像头（倒计时继续进行）")
                    : $"核验暂未就绪: {result.Message}";
                if (_hooks.IsCurtainActive())
                {
                    _hooks.ShowCurtainCountdown(_countdownRequiresOwner, _countdownIsWakePrompt, _remainingCountdownSeconds, hint);
                }
                _countdownBanner?.UpdateRemainingSeconds(_remainingCountdownSeconds, hint);
            }
            else
            {
                // 已过截止时间且仍未验明主人 -> 落盘暂存留证并立即锁屏
                var flushed = FlushPendingStrangerEvidenceAndLogIfAny();
                if (!flushed.HadPending)
                {
                    FlushPendingPoseUnconfirmedEvidenceIfAny(result);
                }
                string reason = flushed.HadPending
                    ? $"{flushed.PendingScene}复核超时，未确认为原主人 (初检相似度 {flushed.PendingSimilarity:F2})"
                    : $"{triggerSource}但倒计时结束仍未核验到原主人身份";
                EnsureCurtainShownBeforeAutoLock();
                LockWorkStationNow(reason);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 倒计时期间认主核验异常", ex);
            if (_isCountingDown && !_isShuttingDown && myGen == _operationGeneration && IsProtectionActive && !_isSessionLocked && !_isSuspended)
            {
                int remain = (int)Math.Ceiling((_countdownDeadlineUtc - _hooks.UtcNow()).TotalSeconds);
                if (remain > 0)
                {
                    _remainingCountdownSeconds = remain;
                    const string errHint = "核验异常，请正对摄像头重试（倒计时继续进行）";
                    if (_hooks.IsCurtainActive())
                    {
                        _hooks.ShowCurtainCountdown(_countdownRequiresOwner, _countdownIsWakePrompt, remain, errHint);
                    }
                    _countdownBanner?.UpdateRemainingSeconds(remain, errHint);
                }
                else
                {
                    var flushed = FlushPendingStrangerEvidenceAndLogIfAny();
                    if (!flushed.HadPending)
                    {
                        FlushPendingPoseUnconfirmedEvidenceIfAny();
                    }
                    string reason = flushed.HadPending
                        ? $"{flushed.PendingScene}复核超时，未确认为原主人 (初检相似度 {flushed.PendingSimilarity:F2})"
                        : $"{triggerSource}期间核验异常且倒计时已超时";
                    EnsureCurtainShownBeforeAutoLock();
                    LockWorkStationNow(reason);
                }
            }
        }
        finally
        {
            if (checkId == _activeCheckId)
            {
                _isCheckingCamera = false;
                _currentCheckKind = CameraCheckKind.None;
                if (ReferenceEquals(_checkCts, cts))
                {
                    _checkCts = null;
                }
                if (!_isCountingDown && !_hooks.IsCurtainHoldingForLock() && _hooks.IsCurtainActive())
                {
                    _hooks.DismissCurtainWithFade();
                }
                UpdateLiveStatusText(PeekEffectiveIdleSeconds());
            }
            cts.Dispose();
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// 倒计时结束时的最终回座复检：
    /// - 基础模式：检出任意近距人脸或期间有键鼠活动则取消；
    /// - 认主模式：必须确认为原主人才允许取消锁屏；否则立即执行系统锁屏！
    /// </summary>
    private static async Task FinalVerifyAndLockAsync(uint idleSeconds)
    {
        if (_isShuttingDown || _isCheckingCamera || !IsProtectionActive || _isSessionLocked || _isSuspended) return;

        bool requireOwner = _countdownRequiresOwner && IsOwnerVerificationActive;
        long myGen = _operationGeneration;
        long checkId = ++_activeCheckId;
        var cts = new CancellationTokenSource();
        _checkCts = cts;

        _isCheckingCamera = true;
        _currentCheckKind = CameraCheckKind.FinalCountdownVerify;
        uint inputTickAtStart = _timing.LastKnownInputTick;
        _liveStatusText = requireOwner
            ? "📸 倒计时结束，正在最终核验原主人身份..."
            : "📸 倒计时结束，正在最终确认是否回座...";
        ShowCountdownVerifyingUi(verifyingOwner: requireOwner);
        StateChanged?.Invoke();

        try
        {
            var result = await _hooks.DetectPresenceAsync(
                preferredDeviceId: _cameraDeviceId,
                includePreviewImage: false,
                cancellationToken: cts.Token,
                verifyOwner: requireOwner,
                ownerSimilarityThreshold: _ownerSimilarityThreshold,
                captureStrangerEvidence: requireOwner && _intruderCaptureEnabled);

            if (_isShuttingDown || myGen != _operationGeneration || !_isCountingDown || !IsProtectionActive || _isSessionLocked || _isSuspended)
            {
                return;
            }

            bool inputOccurredDuringFinalCheck =
                _hooks.TryGetLastInputTick(out uint latestTick) && latestTick != inputTickAtStart;

            if (!requireOwner && inputOccurredDuringFinalCheck)
            {
                _ = TryConsumeAndCommitBasicInput(out _);
                CancelCountdown("终检期间检测到键鼠操作，已取消锁屏", logCancel: true);
                return;
            }

            uint currentIdle = PeekEffectiveIdleSeconds();

            if (result.IsCanceled)
            {
                CancelCountdown("终检被取消，退出本次倒计时", logCancel: false);
                return;
            }

            UpdateDegradedReasonFromResult(result);

            if (requireOwner)
            {
                if (result.IsSuccess && result.IsOwnerMatched)
                {
                    if (_countdownIsWakePrompt || inputOccurredDuringFinalCheck)
                    {
                        // 终检期间主人已动键鼠或属于唤醒核验：重置基线与退避，避免下一 250ms 周期再次重复触发动键鼠验主（多脸时不留免验时间戳）
                        AcceptOwnerVerifiedInput(result);
                    }
                    else
                    {
                        _timing.OnCountdownPresenceRecovered(_hooks.UtcNow(), currentIdle, multiFace: result.FaceCount > 1);
                    }
                    CancelCountdown($"倒计时终检核验确认为原主人 (相似度 {result.BestOwnerSimilarity:F2})，已自动取消锁屏", logCancel: true);
                    return;
                }

                bool hadPendingStranger = false;
                double pendingSim = -1.0;
                string pendingScene = string.Empty;

                if (result.IsSuccess && result.IsStrangerDetected)
                {
                    if (IsConfirmedStrangerSimilarity(result.BestOwnerSimilarity))
                    {
                        EnqueueStrangerEvidenceIfEnabled(result, "倒计时终检发现非主人");
                        AddHistoryLog(
                            "陌生人拦截",
                            "#FEE2E2",
                            "#B91C1C",
                            $"倒计时终检检测到非主人人脸 (相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})，立即锁屏！");
                    }
                    else
                    {
                        (hadPendingStranger, pendingSim, pendingScene) = FlushPendingStrangerEvidenceAndLogIfAny();
                        if (!hadPendingStranger)
                        {
                            EnqueuePoseUnconfirmedEvidenceIfEnabled(result);
                            AddHistoryLog(
                                "姿态未确认",
                                "#FEF3C7",
                                "#B45309",
                                $"倒计时终检人脸相似度 {result.BestOwnerSimilarity:F2} 仍低于阈值 {_ownerSimilarityThreshold:F2}（疑似侧脸/看副屏未转正），已执行安全锁屏");
                        }
                    }
                }
                else
                {
                    // 若初检抓到了非主人人脸而在毛玻璃缓冲期内对方躲开镜头，确保仍将初检留证落盘并记录拦截日志
                    (hadPendingStranger, pendingSim, pendingScene) = FlushPendingStrangerEvidenceAndLogIfAny();
                    if (!hadPendingStranger)
                    {
                        FlushPendingPoseUnconfirmedEvidenceIfAny();
                    }
                }

                _isCountingDown = false;
                CloseCountdownBanner();
                string ownerLockReason = result.IsSuccess
                    ? (result.IsStrangerDetected
                        ? (IsConfirmedStrangerSimilarity(result.BestOwnerSimilarity)
                            ? $"倒计时终检检测到非主人人脸 (相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})"
                            : (hadPendingStranger
                                ? $"{pendingScene}复核超时，未确认为原主人 (初检相似度 {pendingSim:F2})"
                                : $"倒计时终检未确认主人正脸姿态 (相似度 {result.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})"))
                        : (hadPendingStranger
                            ? $"{pendingScene}复核超时，未确认为原主人 (初检相似度 {pendingSim:F2})"
                            : (_countdownIsWakePrompt
                                ? "空闲后动键鼠核验超时，未识别到原主人人脸"
                                : $"空闲 {currentIdle} 秒且倒计时终检未识别到原主人人脸")))
                    : $"倒计时结束且终检摄像头不可用 ({result.Message})，按安全策略锁屏";
                EnsureCurtainShownBeforeAutoLock();
                LockWorkStationNow(ownerLockReason);
                return;
            }

            if (result.IsSuccess && result.HasFace)
            {
                _timing.OnBasicFacePresenceConfirmed(currentIdle);
                CancelCountdown($"倒计时终检识别到用户已回到屏幕前 ({result.FaceCount} 张近距人脸)，自动取消锁屏", logCancel: true);
                return;
            }

            _isCountingDown = false;
            CloseCountdownBanner();
            string lockReason = result.IsSuccess
                ? $"空闲 {currentIdle} 秒且倒计时终检确认屏幕前无人"
                : $"空闲 {currentIdle} 秒且倒计时结束（终检摄像头暂不可用: {result.Message}，按初检离席结果锁屏）";
            EnsureCurtainShownBeforeAutoLock();
            LockWorkStationNow(lockReason);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 倒计时终检异常，按既定流程执行锁屏", ex);
            if (!_isShuttingDown && myGen == _operationGeneration && IsProtectionActive && !_isSessionLocked && !_isSuspended)
            {
                var flushed = FlushPendingStrangerEvidenceAndLogIfAny();
                if (!flushed.HadPending)
                {
                    FlushPendingPoseUnconfirmedEvidenceIfAny();
                }
                _isCountingDown = false;
                CloseCountdownBanner();
                EnsureCurtainShownBeforeAutoLock();
                LockWorkStationNow($"空闲 {idleSeconds} 秒且未通过离席终检");
            }
        }
        finally
        {
            if (checkId == _activeCheckId)
            {
                _isCheckingCamera = false;
                _currentCheckKind = CameraCheckKind.None;
                if (ReferenceEquals(_checkCts, cts))
                {
                    _checkCts = null;
                }
                if (!_isCountingDown && !_hooks.IsCurtainHoldingForLock() && _hooks.IsCurtainActive())
                {
                    _hooks.DismissCurtainWithFade();
                }
                UpdateLiveStatusText(PeekEffectiveIdleSeconds());
            }
            cts.Dispose();
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// 多屏毛玻璃隐私罩倒计时期间的每秒自动核验循环：
    /// 无需等到倒计时归零，每秒复用已预热镜头自动核验一次，识别到原主人（或基础模式有人脸）立刻撤罩放行；
    /// 期间用户点击按钮或动键鼠将通过信号量即时插队核验，绝不阻塞也不闪烁遮罩界面。
    /// </summary>
    private static async Task RunCurtainCountdownAutoVerifyAsync(uint initialIdleSeconds)
    {
        if (_isShuttingDown || _isCheckingCamera || !_isCountingDown || !IsProtectionActive || _isSessionLocked || _isSuspended) return;

        bool requireOwner = _countdownRequiresOwner && IsOwnerVerificationActive;
        long myGen = _operationGeneration;
        long checkId = ++_activeCheckId;
        var cts = new CancellationTokenSource();
        var manualSignal = new SemaphoreSlim(0, 1);
        _checkCts = cts;
        _curtainAutoVerifyManualSignal = manualSignal;

        _isCheckingCamera = true;
        _currentCheckKind = CameraCheckKind.CountdownAutoPollVerify;
        UpdateLiveStatusText(PeekEffectiveIdleSeconds());
        StateChanged?.Invoke();

        try
        {
            var monitorRes = await _hooks.MonitorPresenceUntilDeadlineAsync(
                deadlineUtc: _countdownDeadlineUtc,
                preferredDeviceId: _cameraDeviceId,
                verifyOwner: requireOwner,
                ownerSimilarityThreshold: _ownerSimilarityThreshold,
                captureStrangerEvidence: requireOwner && _intruderCaptureEnabled,
                manualStrangerInstantLockMaxSimilarity: AmbiguousOwnerPoseMinSimilarity,
                pollIntervalMs: CurtainCountdownAutoPollIntervalMs,
                manualTriggerSignal: manualSignal,
                onSampleEvaluated: update => HandleCurtainAutoPollUpdate(myGen, requireOwner, update),
                cancellationToken: cts.Token);

            if (_isShuttingDown || myGen != _operationGeneration || !_isCountingDown || !IsProtectionActive || _isSessionLocked || _isSuspended)
            {
                return;
            }

            if (monitorRes.IsCanceled)
            {
                return;
            }

            if (monitorRes.FinalResult != null)
            {
                UpdateDegradedReasonFromResult(monitorRes.FinalResult);
            }
            else if (monitorRes.CameraStreamUnavailable)
            {
                string reasonMsg = string.IsNullOrWhiteSpace(monitorRes.Message)
                    ? "倒计时连续流不可用"
                    : monitorRes.Message;
                SetDegradedReason($"摄像头不可用，离席检测能力退化: {reasonMsg}");
            }

            uint currentIdle = PeekEffectiveIdleSeconds();

            if (monitorRes.CameraStreamUnavailable)
            {
                // 若此时已达倒计时截止时间，直接按安全策略锁屏，避免再额外等待一次失败的终检冷启动
                if (_hooks.UtcNow() >= _countdownDeadlineUtc)
                {
                    var flushed = FlushPendingStrangerEvidenceAndLogIfAny();
                    if (!flushed.HadPending)
                    {
                        FlushPendingPoseUnconfirmedEvidenceIfAny();
                    }
                    _isCountingDown = false;
                    CloseCountdownBanner();
                    string fallbackLockReason = flushed.HadPending
                        ? $"{flushed.PendingScene}复核超时且摄像头流不可用 (初检相似度 {flushed.PendingSimilarity:F2})"
                        : $"空闲 {currentIdle} 秒且倒计时结束（摄像头流不可用: {monitorRes.Message}，按安全策略锁屏）";
                    EnsureCurtainShownBeforeAutoLock();
                    LockWorkStationNow(fallbackLockReason);
                    return;
                }

                // 若距离截止仍有剩余秒数，保持倒计时继续运行，由归零时的 FinalVerifyAndLockAsync 兜底，并更新文案避免继续误提示“每秒自动核验中”
                _countdownDynamicHint = requireOwner
                    ? "摄像头连续流暂不可用，已切换标准倒计时：请正对镜头并点击下方按钮，或等待倒计时结束自动核验"
                    : "摄像头连续流暂不可用，已切换标准倒计时：移动键鼠、点击按钮或等待倒计时结束自动确认";
                int remainFallback = Math.Max(0, (int)Math.Ceiling((_countdownDeadlineUtc - _hooks.UtcNow()).TotalSeconds));
                if (remainFallback > 0)
                {
                    _remainingCountdownSeconds = remainFallback;
                    UpdateCountdownUi(_remainingCountdownSeconds, _countdownDynamicHint);
                }
                AppLogger.Debug($"[SmartLock] 倒计时每秒自动核验回退标准倒计时: {monitorRes.Message}");
                return;
            }

            var finalResult = monitorRes.FinalResult;

            if (monitorRes.CompletedByMatch && finalResult != null)
            {
                if (requireOwner)
                {
                    if (_countdownIsWakePrompt || _countdownInputOccurredDuringAutoVerify)
                    {
                        AcceptOwnerVerifiedInput(finalResult);
                    }
                    else
                    {
                        _timing.OnCountdownPresenceRecovered(_hooks.UtcNow(), currentIdle, multiFace: finalResult.FaceCount > 1);
                    }
                    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 隐私罩自动核验通过 (相似度 {finalResult.BestOwnerSimilarity:F2}, {finalResult.ElapsedMilliseconds}ms)";
                    CancelCountdown($"隐私罩每秒自动核验确认为原主人 (相似度 {finalResult.BestOwnerSimilarity:F2}，耗时 {finalResult.ElapsedMilliseconds}ms)，已立即取消锁屏", logCancel: true);
                }
                else
                {
                    _timing.OnBasicFacePresenceConfirmed(currentIdle);
                    _lastCheckSummary = $"{DateTime.Now:HH:mm:ss} 隐私罩自动检测回座 ({finalResult.FaceCount} 张人脸)";
                    CancelCountdown($"隐私罩每秒自动检测识别到用户已回到屏幕前 ({finalResult.FaceCount} 张近距人脸)，已立即取消锁屏", logCancel: true);
                }
                return;
            }

            if (monitorRes.CompletedByManualStrangerLock && finalResult != null)
            {
                EnsureCurtainShownBeforeAutoLock("检测到非主人，正在执行安全锁屏...", "已触发隐私保护遮罩", "🚨");
                EnqueueStrangerEvidenceIfEnabled(finalResult, "倒计时期间试图取消");
                AddHistoryLog(
                    "陌生人拦截",
                    "#FEE2E2",
                    "#B91C1C",
                    $"倒计时期间键鼠/按钮触发复核，识别到非主人人脸 (相似度 {finalResult.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})，立即锁屏！");
                LockWorkStationNow($"倒计时期间识别到非主人人脸试图取消 (相似度 {finalResult.BestOwnerSimilarity:F2})");
                return;
            }

            if (monitorRes.CompletedByDeadline)
            {
                if (requireOwner)
                {
                    bool hadPendingStranger = false;
                    double pendingSim = -1.0;
                    string pendingScene = string.Empty;

                    if (finalResult != null && finalResult.IsSuccess && finalResult.IsStrangerDetected)
                    {
                        if (IsConfirmedStrangerSimilarity(finalResult.BestOwnerSimilarity))
                        {
                            EnqueueStrangerEvidenceIfEnabled(finalResult, "倒计时终检发现非主人");
                            AddHistoryLog(
                                "陌生人拦截",
                                "#FEE2E2",
                                "#B91C1C",
                                $"倒计时自动核验结束，检测到非主人人脸 (相似度 {finalResult.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})，立即锁屏！");
                        }
                        else
                        {
                            (hadPendingStranger, pendingSim, pendingScene) = FlushPendingStrangerEvidenceAndLogIfAny();
                            if (!hadPendingStranger)
                            {
                                EnqueuePoseUnconfirmedEvidenceIfEnabled(finalResult);
                                AddHistoryLog(
                                    "姿态未确认",
                                    "#FEF3C7",
                                    "#B45309",
                                    $"倒计时自动核验结束，人脸相似度 {finalResult.BestOwnerSimilarity:F2} 仍低于阈值 {_ownerSimilarityThreshold:F2}（疑似侧脸/看副屏未转正），已执行安全锁屏");
                            }
                        }
                    }
                    else
                    {
                        (hadPendingStranger, pendingSim, pendingScene) = FlushPendingStrangerEvidenceAndLogIfAny();
                        if (!hadPendingStranger)
                        {
                            FlushPendingPoseUnconfirmedEvidenceIfAny();
                        }
                    }

                    _isCountingDown = false;
                    CloseCountdownBanner();
                    string ownerLockReason = finalResult != null && finalResult.IsSuccess
                        ? (finalResult.IsStrangerDetected
                            ? (IsConfirmedStrangerSimilarity(finalResult.BestOwnerSimilarity)
                                ? $"倒计时自动核验检测到非主人人脸 (相似度 {finalResult.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})"
                                : (hadPendingStranger
                                    ? $"{pendingScene}复核超时，未确认为原主人 (初检相似度 {pendingSim:F2})"
                                    : $"倒计时自动核验未确认主人正脸姿态 (相似度 {finalResult.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2})"))
                            : (hadPendingStranger
                                ? $"{pendingScene}复核超时，未确认为原主人 (初检相似度 {pendingSim:F2})"
                                : (_countdownIsWakePrompt
                                    ? "空闲后动键鼠核验超时，未识别到原主人人脸"
                                    : $"空闲 {currentIdle} 秒且倒计时内未识别到原主人人脸")))
                        : $"倒计时结束且未通过主人身份核验 ({monitorRes.Message})";
                    EnsureCurtainShownBeforeAutoLock();
                    LockWorkStationNow(ownerLockReason);
                }
                else
                {
                    _isCountingDown = false;
                    CloseCountdownBanner();
                    string lockReason = finalResult != null && finalResult.IsSuccess
                        ? $"空闲 {currentIdle} 秒且倒计时自动核验确认屏幕前无人"
                        : $"空闲 {currentIdle} 秒且倒计时结束（按初检离席结果锁屏）";
                    EnsureCurtainShownBeforeAutoLock();
                    LockWorkStationNow(lockReason);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 隐私罩每秒自动核验异常，回退标准倒计时", ex);
            if (!_isShuttingDown && myGen == _operationGeneration && _isCountingDown && IsProtectionActive && !_isSessionLocked && !_isSuspended &&
                _hooks.UtcNow() >= _countdownDeadlineUtc)
            {
                var flushed = FlushPendingStrangerEvidenceAndLogIfAny();
                if (!flushed.HadPending)
                {
                    FlushPendingPoseUnconfirmedEvidenceIfAny();
                }
                _isCountingDown = false;
                CloseCountdownBanner();
                EnsureCurtainShownBeforeAutoLock();
                LockWorkStationNow($"空闲 {initialIdleSeconds} 秒且倒计时核验超时");
            }
        }
        finally
        {
            if (ReferenceEquals(_curtainAutoVerifyManualSignal, manualSignal))
            {
                _curtainAutoVerifyManualSignal = null;
            }
            manualSignal.Dispose();

            if (checkId == _activeCheckId)
            {
                _isCheckingCamera = false;
                _currentCheckKind = CameraCheckKind.None;
                if (ReferenceEquals(_checkCts, cts))
                {
                    _checkCts = null;
                }
                if (!_isCountingDown && !_hooks.IsCurtainHoldingForLock() && _hooks.IsCurtainActive())
                {
                    _hooks.DismissCurtainWithFade();
                }
                UpdateLiveStatusText(PeekEffectiveIdleSeconds());
            }
            cts.Dispose();
            StateChanged?.Invoke();
        }
    }

    private static void HandleCurtainAutoPollUpdate(long expectedGen, bool requireOwner, CountdownPollUpdate update)
    {
        _hooks.DispatchToUi(() =>
        {
            if (_isShuttingDown || expectedGen != _operationGeneration || !_isCountingDown || !IsProtectionActive || _isSessionLocked || _isSuspended)
            {
                return;
            }

            var sample = update.SampleResult;
            bool escalatedToCurtain = false;
            if (requireOwner)
            {
                if (sample.IsSuccess && sample.IsStrangerDetected)
                {
                    RememberPendingStrangerEvidence(sample, _countdownIsWakePrompt ? "倒计时自动核验" : "离席倒计时自动核验");
                    _countdownDynamicHint = $"第 {update.PollAttempt} 次核验未确认正脸 (相似度 {sample.BestOwnerSimilarity:F2} < {_ownerSimilarityThreshold:F2}) · 请正对主屏镜头（每秒自动核验中）";
                    if (_isSilentScheduledCountdown && IsConfirmedStrangerSimilarity(sample.BestOwnerSimilarity))
                    {
                        EnsureCountdownCurtainShown(_countdownDynamicHint);
                        escalatedToCurtain = true;
                    }
                }
                else if (!sample.IsSuccess && sample.IsCameraObstructed)
                {
                    _countdownDynamicHint = "摄像头画面全黑/被遮挡 · 请移开挡板并正对镜头（每秒自动核验中）";
                }
                else if (!sample.IsSuccess)
                {
                    _countdownDynamicHint = $"第 {update.PollAttempt} 次核验未采集到新视频帧 · 正在等待摄像头画面恢复（每秒自动核验中）";
                }
                else
                {
                    _countdownDynamicHint = $"第 {update.PollAttempt} 次核验暂未拍到主人正脸 · 请正对镜头即可瞬间恢复（每秒自动核验中）";
                }
            }
            else
            {
                _countdownDynamicHint = !sample.IsSuccess
                    ? $"第 {update.PollAttempt} 次检测暂未采集到新画面 · 动键鼠或等待镜头恢复即可取消（每秒自动检测中）"
                    : $"第 {update.PollAttempt} 次检测暂未见在岗人脸 · 回到镜头前或动键鼠即可取消（每秒自动核验中）";
            }

            bool shieldFlipActivated = false;
            if (!escalatedToCurtain &&
                _isSilentScheduledCountdown &&
                !_isSilentVerifyShieldFlipActive &&
                update.PollAttempt >= 1)
            {
                _isSilentVerifyShieldFlipActive = true;
                shieldFlipActivated = true;
                UpdateLiveStatusText(PeekEffectiveIdleSeconds());
            }

            int remain = Math.Max(0, (int)Math.Ceiling((_countdownDeadlineUtc - _hooks.UtcNow()).TotalSeconds));
            if (remain > 0)
            {
                _remainingCountdownSeconds = remain;
                UpdateCountdownUi(_remainingCountdownSeconds, _countdownDynamicHint);
            }

            if (shieldFlipActivated)
            {
                StateChanged?.Invoke();
            }
        });
    }

    private static void TrySignalCurtainManualVerify()
    {
        var sig = _curtainAutoVerifyManualSignal;
        if (sig == null) return;
        try
        {
            if (sig.CurrentCount == 0)
            {
                sig.Release();
            }
        }
        catch { }
    }

    private static void StartCountdown(
        int seconds,
        bool requireOwnerVerification,
        bool isWakeInputPrompt,
        string? initialHint = null,
        bool? throttleInitialMouseInput = null,
        bool showCurtainImmediately = true)
    {
        // 任何进入遮罩缓冲 / 离席倒计时的异常态必须立即归零在岗退避，并同步倒计时起点的键鼠输入时间戳
        _timing.OnCountdownEntered(TryPeekSystemInputTick());

        _isCountingDown = true;
        _countdownRequiresOwner = requireOwnerVerification;
        _countdownIsWakePrompt = isWakeInputPrompt;
        _pendingCountdownInputVerify = false;
        _countdownInputOccurredDuringAutoVerify = false;
        _pendingCurtainAutoVerify = _privacyCurtainEnabled;
        _remainingCountdownSeconds = Math.Max(1, seconds);
        _countdownDeadlineUtc = _hooks.UtcNow().AddSeconds(_remainingCountdownSeconds);
        bool throttleInput = throttleInitialMouseInput ?? isWakeInputPrompt;
        // 仅过滤遮罩刚弹出前 450ms 的手部惯性余动（且惯性期内若发生新输入也会记录并在节流后立即响应）
        _lastCountdownInputVerifyUtc = throttleInput ? _hooks.UtcNow().AddMilliseconds(-550) : DateTime.MinValue;

        if (_privacyCurtainEnabled && !showCurtainImmediately)
        {
            _isSilentScheduledCountdown = true;
            _isSilentVerifyShieldFlipActive = _remainingCountdownSeconds <= 3;
            _countdownDynamicHint = !string.IsNullOrWhiteSpace(initialHint)
                ? initialHint
                : (requireOwnerVerification
                    ? "正在静默每秒自动核验中：面向镜头即可保持不锁屏"
                    : "正在静默每秒自动检测中：回到镜头前或移动键鼠即可取消");
            UpdateLiveStatusText(PeekEffectiveIdleSeconds());
            CloseCountdownBanner();
            StateChanged?.Invoke();
            return;
        }

        _isSilentScheduledCountdown = false;
        _isSilentVerifyShieldFlipActive = false;

        if (_privacyCurtainEnabled)
        {
            _countdownDynamicHint = !string.IsNullOrWhiteSpace(initialHint)
                ? initialHint
                : (requireOwnerVerification
                    ? "正在每秒自动核验中：请正对镜头即可瞬间恢复，无需等到倒计时结束"
                    : "正在每秒自动检测中：回到镜头前或移动键鼠即可立即取消");
        }
        else
        {
            _countdownDynamicHint = initialHint;
        }

        UpdateLiveStatusText(PeekEffectiveIdleSeconds());
        CloseCountdownBanner();

        if (_privacyCurtainEnabled)
        {
            // 启用毛玻璃罩时，将倒计时直接无缝集成在主屏毛玻璃中央，不再叠一层小横幅
            _hooks.ShowCurtainCountdown(
                requireOwnerVerification,
                isWakeInputPrompt,
                _remainingCountdownSeconds,
                _countdownDynamicHint);
            return;
        }

        if (_hooks.SuppressBannerWindow)
        {
            return;
        }

        var banner = new SmartLockCountdownBanner();
        banner.ConfigureMode(requireOwnerVerification, isWakeInputPrompt);
        banner.UpdateRemainingSeconds(_remainingCountdownSeconds, initialHint);
        banner.CancelRequested += OnCountdownActionClicked;
        banner.Closed += (_, _) =>
        {
            if (ReferenceEquals(_countdownBanner, banner))
            {
                _countdownBanner = null;
                if (_isCountingDown && !_countdownRequiresOwner)
                {
                    CancelPendingCameraCheck();
                    ResetEffectiveIdleBaseline();
                    _isCountingDown = false;
                    _remainingCountdownSeconds = 0;
                    UpdateLiveStatusText(0);
                    StateChanged?.Invoke();
                }
            }
        };
        _countdownBanner = banner;
        banner.Show();
    }

    private static void OnPrivacyCurtainActionClicked()
    {
        OnCountdownActionClicked();
    }

    private static async void OnCountdownActionClicked()
    {
        await OnCountdownActionClickedCoreAsync();
    }

    internal static async Task OnCountdownActionClickedCoreAsync()
    {
        try
        {
            if (!_isCountingDown) return;

            if (_countdownRequiresOwner && IsOwnerVerificationActive)
            {
                if (_isCheckingCamera && _currentCheckKind == CameraCheckKind.CountdownAutoPollVerify)
                {
                    _countdownInputOccurredDuringAutoVerify = true;
                    _lastCountdownInputVerifyUtc = _hooks.UtcNow();
                    _countdownDynamicHint = "正在立即核验原主人身份，请正对摄像头...";
                    if (_remainingCountdownSeconds > 0)
                    {
                        UpdateCountdownUi(_remainingCountdownSeconds, _countdownDynamicHint);
                    }
                    TrySignalCurtainManualVerify();
                    return;
                }

                await VerifyOwnerDuringCountdownAsync("用户点击了【立即核验主人】按钮");
            }
            else
            {
                CancelPendingCameraCheck();
                ResetEffectiveIdleBaseline();
                CancelCountdown("用户点击了【我在电脑前 (取消)】，空闲计时已重置", logCancel: true);
                UpdateLiveStatusText(0);
                StateChanged?.Invoke();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 倒计时核验/取消按钮点击处理异常", ex);
        }
    }

    private static void OnPrivacyCurtainWatchdogExpired()
    {
        if (_isShuttingDown || _isSessionLocked)
        {
            _hooks.ForceCloseCurtainImmediate();
            return;
        }

        if (IsOwnerVerificationPending)
        {
            AddHistoryLog("遮罩兜底", "#FEF3C7", "#B45309", "隐私毛玻璃罩触发安全看门狗超时，已执行应急锁屏保护");
            bool locked = LockWorkStationNow("隐私毛玻璃罩看门狗超时应急保护");
            if (!locked || !_hooks.IsCurtainHoldingForLock())
            {
                _hooks.ForceCloseCurtainImmediate();
            }
        }
        else
        {
            CancelPendingCameraCheck();
            CancelCountdown("隐私毛玻璃罩看门狗超时自动回收", logCancel: false);
            _hooks.ForceCloseCurtainImmediate();
        }
    }

    private static void UpdateCountdownUi(int remainingSeconds, string? extraHint = null)
    {
        if (_hooks.IsCurtainActive())
        {
            _hooks.UpdateCurtainCountdown(remainingSeconds, extraHint);
        }
        _countdownBanner?.UpdateRemainingSeconds(remainingSeconds, extraHint);
    }

    private static void ShowCountdownVerifyingUi(bool verifyingOwner)
    {
        if (_hooks.IsCurtainActive())
        {
            _hooks.ShowCurtainVerifying(
                verifyingOwner ? "正在核验操作者是否为原主人..." : "正在最终确认屏幕前是否有人...",
                verifyingOwner ? "请保持面向摄像头，确认原主人身份后将自动恢复桌面" : "正在静默抽检摄像头，请稍候...",
                "🛡️");
        }
        _countdownBanner?.ShowVerifyingState(verifyingOwner);
    }

    private static void EnqueueStrangerEvidenceIfEnabled(FaceDetectionResult result, string triggerScene)
    {
        ClearPendingStrangerEvidence();
        var ev = result.StrangerEvidence;
        if (!_intruderCaptureEnabled ||
            ev == null ||
            ev.BgraPixels.Length < ev.Width * ev.Height * 4 ||
            ev.Width <= 0 ||
            ev.Height <= 0)
        {
            return;
        }

        _hooks.CaptureIntruderEvidence?.Invoke(
            ev,
            triggerScene,
            result.BestOwnerSimilarity,
            _ownerSimilarityThreshold);
    }

    private static void EnqueuePoseUnconfirmedEvidenceIfEnabled(FaceDetectionResult result)
    {
        var ev = result.StrangerEvidence ?? _pendingCountdownPoseEvidence;
        double sim = result.StrangerEvidence != null || _pendingCountdownPoseSimilarity < 0
            ? result.BestOwnerSimilarity
            : _pendingCountdownPoseSimilarity;
        ClearPendingStrangerEvidence();

        if (!_intruderCaptureEnabled ||
            ev == null ||
            ev.BgraPixels.Length < ev.Width * ev.Height * 4 ||
            ev.Width <= 0 ||
            ev.Height <= 0)
        {
            return;
        }

        _hooks.CaptureIntruderEvidence?.Invoke(
            ev,
            FormatPoseUnconfirmedScene(sim),
            sim,
            _ownerSimilarityThreshold);
    }

    private static void FlushPendingPoseUnconfirmedEvidenceIfAny(FaceDetectionResult? fallbackResult = null)
    {
        if (fallbackResult is { IsSuccess: true, IsStrangerDetected: true })
        {
            EnqueuePoseUnconfirmedEvidenceIfEnabled(fallbackResult);
            return;
        }

        var ev = _pendingCountdownPoseEvidence;
        double sim = _pendingCountdownPoseSimilarity;
        ClearPendingStrangerEvidence();

        if (!_intruderCaptureEnabled ||
            ev == null ||
            sim < 0 ||
            ev.BgraPixels.Length < ev.Width * ev.Height * 4 ||
            ev.Width <= 0 ||
            ev.Height <= 0)
        {
            return;
        }

        _hooks.CaptureIntruderEvidence?.Invoke(
            ev,
            FormatPoseUnconfirmedScene(sim),
            sim,
            _ownerSimilarityThreshold);
    }

    private static void RememberPendingStrangerEvidence(FaceDetectionResult result, string triggerScene)
    {
        // [0.32, 阈值) 疑似侧脸/姿态未确认区间：单独暂存抓拍帧，超时锁屏时标注为“姿态未确认 (相似度 < 阈值)”且不覆写已有的高置信陌生人证据
        if (!IsConfirmedStrangerSimilarity(result.BestOwnerSimilarity))
        {
            if (_intruderCaptureEnabled && result.StrangerEvidence != null)
            {
                _pendingCountdownPoseEvidence = result.StrangerEvidence;
                _pendingCountdownPoseSimilarity = result.BestOwnerSimilarity;
            }
            else if (_pendingCountdownPoseEvidence == null)
            {
                _pendingCountdownPoseSimilarity = result.BestOwnerSimilarity;
            }
            return;
        }

        bool hasNewPhoto = _intruderCaptureEnabled && result.StrangerEvidence != null;
        if (hasNewPhoto)
        {
            _pendingCountdownStrangerEvidence = result.StrangerEvidence;
            _pendingCountdownStrangerSimilarity = result.BestOwnerSimilarity;
            _pendingCountdownStrangerScene = triggerScene;
            return;
        }

        // 若此前已暂存带照片的证据帧，而本轮仅命中分数但无新照片，避免覆盖元数据导致照片与相似度/场景错配
        if (_pendingCountdownStrangerEvidence == null)
        {
            _pendingCountdownStrangerSimilarity = result.BestOwnerSimilarity;
            _pendingCountdownStrangerScene = triggerScene;
        }
    }

    private static (bool HadPending, double PendingSimilarity, string PendingScene) FlushPendingStrangerEvidenceAndLogIfAny()
    {
        var ev = _pendingCountdownStrangerEvidence;
        double sim = _pendingCountdownStrangerSimilarity;
        string scene = string.IsNullOrWhiteSpace(_pendingCountdownStrangerScene) ? "核验缓冲超时拦截" : _pendingCountdownStrangerScene;
        bool hadPending = sim >= 0 || ev != null;
        if (hadPending)
        {
            ClearPendingStrangerEvidence();
        }

        if (hadPending)
        {
            AddHistoryLog(
                "陌生人拦截",
                "#FEE2E2",
                "#B91C1C",
                $"{scene}未通过正脸复核 (初检相似度 {sim:F2} < {_ownerSimilarityThreshold:F2})，缓冲结束立即锁屏！");
        }

        if (_intruderCaptureEnabled &&
            ev != null &&
            ev.BgraPixels.Length >= ev.Width * ev.Height * 4 &&
            ev.Width > 0 &&
            ev.Height > 0)
        {
            _hooks.CaptureIntruderEvidence?.Invoke(
                ev,
                scene,
                sim,
                _ownerSimilarityThreshold);
        }

        return (hadPending, sim, scene);
    }

    private static void ClearPendingStrangerEvidence()
    {
        _pendingCountdownStrangerEvidence = null;
        _pendingCountdownStrangerSimilarity = -1.0;
        _pendingCountdownStrangerScene = string.Empty;
        _pendingCountdownPoseEvidence = null;
        _pendingCountdownPoseSimilarity = -1.0;
    }

    private static void CancelCountdown(string reason, bool logCancel)
    {
        if (!_isCountingDown && _countdownBanner == null && !_hooks.IsCurtainActive()) return;

        _isCountingDown = false;
        _isSilentScheduledCountdown = false;
        _isSilentVerifyShieldFlipActive = false;
        _countdownRequiresOwner = false;
        _countdownIsWakePrompt = false;
        _pendingCountdownInputVerify = false;
        _pendingCurtainAutoVerify = false;
        _countdownInputOccurredDuringAutoVerify = false;
        _countdownDynamicHint = null;
        _remainingCountdownSeconds = 0;
        ClearPendingStrangerEvidence();
        CloseCountdownBanner();
        if (!_hooks.IsCurtainHoldingForLock())
        {
            _hooks.DismissCurtainWithFade();
        }

        if (logCancel)
        {
            AppLogger.Info($"[SmartLock] {reason}");
            AddHistoryLog("取消锁屏", "#EFF6FF", "#1D4ED8", reason);
        }
    }

    private static void CloseCountdownBanner()
    {
        var banner = _countdownBanner;
        _countdownBanner = null;
        if (banner != null)
        {
            try
            {
                banner.ForceClose();
            }
            catch { }
        }
    }

    private static void UpdateStatusAndNotifyIfChanged(uint idleSeconds)
    {
        string prev = _liveStatusText;
        UpdateLiveStatusText(idleSeconds);
        if (!string.Equals(prev, _liveStatusText, StringComparison.Ordinal))
        {
            StatusTicked?.Invoke();
        }
    }

    private static void UpdateLiveStatusText(uint idleSeconds)
    {
        if (_protectionState == SmartLockProtectionState.Paused)
        {
            TimeSpan remaining = GetPauseRemaining(_hooks.UtcNow()) ?? TimeSpan.Zero;
            string remainingText = $"{(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00}";
            string resumeAtLocal = _pauseUntilUtc.HasValue
                ? _pauseUntilUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : "未知";
            _liveStatusText = $"⏸️ 守护已暂停 · 剩余 {remainingText} · 将于 {resumeAtLocal}（本地时间）自动恢复";
            return;
        }

        if (_isSessionLocked)
        {
            _liveStatusText = "系统已锁屏 · 暂停巡检";
            return;
        }

        if (_isSuspended)
        {
            _liveStatusText = "系统睡眠中 · 暂停巡检";
            return;
        }

        if (_isCheckingCamera)
        {
            _liveStatusText = _currentCheckKind switch
            {
                CameraCheckKind.WakeInputOwnerVerify => "🛡️ 检测到空闲后操作键鼠，正在即时核验主人身份...",
                CameraCheckKind.CountdownCancelOwnerVerify => "🛡️ 正在核验操作者是否为原主人...",
                CameraCheckKind.CountdownAutoPollVerify => _isSilentScheduledCountdown
                    ? (_countdownRequiresOwner
                        ? $"🛡️ 静默复核中（未遮屏{(_isSilentVerifyShieldFlipActive ? "·右下角盾牌翻转提示" : string.Empty)}，剩余 {_remainingCountdownSeconds}s）..."
                        : $"📸 静默回座复核中（未遮屏{(_isSilentVerifyShieldFlipActive ? "·右下角盾牌翻转提示" : string.Empty)}，剩余 {_remainingCountdownSeconds}s）...")
                    : (_countdownRequiresOwner
                        ? $"🛡️ 隐私罩每秒自动核验主人中（剩余 {_remainingCountdownSeconds}s）..."
                        : $"📸 隐私罩每秒自动检测回座中（剩余 {_remainingCountdownSeconds}s）..."),
                CameraCheckKind.ScheduledOwnerCheck => _isCurrentCheckPauseExpiry
                    ? "📸 暂停已到期恢复，正在立即核验屏幕前是否为原主人..."
                    : "📸 空闲达标，正在静默核验屏幕前是否为原主人...",
                CameraCheckKind.FinalCountdownVerify => "📸 正在执行锁屏前最终确认...",
                _ => _isCurrentCheckPauseExpiry
                    ? "📸 暂停已到期恢复，正在立即检测屏幕前是否有人..."
                    : "📸 正在静默抽检屏幕前人脸..."
            };
            return;
        }

        if (_isCountingDown)
        {
            if (_isSilentScheduledCountdown)
            {
                string flipNote = _isSilentVerifyShieldFlipActive ? "，右下角盾牌翻转提示" : string.Empty;
                _liveStatusText = _countdownIsWakePrompt
                    ? $"🛡️ 静默复核中（未遮屏{flipNote}），将在 {_remainingCountdownSeconds} 秒内面向镜头保持不锁屏..."
                    : $"🛡️ 静默离席复核中（未遮屏{flipNote}），将在 {_remainingCountdownSeconds} 秒后自动锁屏...";
                return;
            }

            _liveStatusText = _countdownIsWakePrompt
                ? $"⚠️ 未识别到主人正脸，请在 {_remainingCountdownSeconds} 秒内正对镜头核验..."
                : $"⚠️ 检测到离席，将在 {_remainingCountdownSeconds} 秒后自动锁屏...";
            return;
        }

        bool ownerMode = IsOwnerVerificationActive;
        var cfg = _timing.Config;
        var alertEval = _timing.EvaluateAlertWindow(_hooks.UtcNow(), idleSeconds, ownerMode, _verifyOnInputAfterIdle);
        var recheckEval = _timing.EvaluateRecheckSchedule(ownerMode);
        uint remainNext = _timing.NextCameraCheckAtIdleSeconds > idleSeconds
            ? _timing.NextCameraCheckAtIdleSeconds - idleSeconds
            : 0u;

        if (_timing.Phase == SmartLockMonitorPhase.InPresenceHolding)
        {
            if (ownerMode)
            {
                string alertPrefix = !alertEval.IsWakeVerifyEnabled
                    ? "认主守护中"
                    : (alertEval.IsAlertArmed
                        ? "🛡️ 认主警戒中(动键鼠即验)"
                        : $"认主信任期(余 {alertEval.SecondsUntilAlert}s 警戒)");
                string recheckTag = recheckEval.IsBackoffActive
                    ? $"复检已退避 {recheckEval.EffectiveIntervalSeconds}s/默认{recheckEval.DefaultIntervalSeconds}s"
                    : (_timing.LastPresenceHadMultiNearFaces
                        ? $"多脸暂停退避·默认{recheckEval.DefaultIntervalSeconds}s"
                        : $"默认复检{recheckEval.DefaultIntervalSeconds}s");
                _liveStatusText = $"{alertPrefix} · 在岗保持[{recheckTag}] (空闲 {idleSeconds}s，{remainNext}s 后复检)";
            }
            else
            {
                _liveStatusText = $"守护中 · 在岗保持不锁屏 (已空闲 {idleSeconds}s，{remainNext}s 后复检)";
            }
        }
        else if (_timing.Phase == SmartLockMonitorPhase.RetryBackoff)
        {
            _liveStatusText = $"守护中 · 设备暂不可用 ({remainNext}s 后按默认 {cfg.RecheckIntervalSeconds}s 重试)";
        }
        else if (alertEval.IsAlertArmed)
        {
            _liveStatusText = $"🛡️ 认主警戒中 · 空闲 {idleSeconds}s / 默认首检 {cfg.IdleThresholdSeconds}s (动键鼠必先验主)";
        }
        else if (ownerMode)
        {
            _liveStatusText = _verifyOnInputAfterIdle
                ? $"认主守护中 · 空闲 {idleSeconds}s (满 {cfg.InputAlertIdleSeconds}s 警戒 / 默认首检 {cfg.IdleThresholdSeconds}s)"
                : $"认主守护中 · 空闲计时 {idleSeconds}s / 默认首检 {cfg.IdleThresholdSeconds}s";
        }
        else
        {
            _liveStatusText = $"守护中 · 空闲计时 {idleSeconds}s / 默认首检 {cfg.IdleThresholdSeconds}s";
        }
    }

    public static void AddHistoryLog(string category, string bg, string fg, string detail)
    {
        List<SmartLockLogEntry> snapshot;
        lock (_historyLogs)
        {
            _historyLogs.Insert(0, new SmartLockLogEntry
            {
                Timestamp = DateTime.Now,
                Category = category,
                CategoryBg = bg,
                CategoryFg = fg,
                Detail = detail
            });

            if (_historyLogs.Count > MaxHistoryLogCount)
            {
                _historyLogs.RemoveRange(MaxHistoryLogCount, _historyLogs.Count - MaxHistoryLogCount);
            }
            Interlocked.Increment(ref _logVersion);
            snapshot = _historyLogs.ToList();
        }

        SaveHistoryLogsToDisk(snapshot);
    }

    private static void LoadHistoryLogsFromDisk()
    {
        try
        {
            List<SmartLockLogEntry>? loaded = null;
            lock (HistoryFileLock)
            {
                if (File.Exists(HistoryLogFilePath))
                {
                    string json = File.ReadAllText(HistoryLogFilePath);
                    loaded = JsonSerializer.Deserialize<List<SmartLockLogEntry>>(json, HistoryJsonOptions);
                }
            }

            if (loaded != null && loaded.Count > 0)
            {
                lock (_historyLogs)
                {
                    _historyLogs.Clear();
                    _historyLogs.AddRange(loaded.Take(MaxHistoryLogCount));
                    Interlocked.Increment(ref _logVersion);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SmartLock] 读取历史巡检记录失败 (路径: {HistoryLogFilePath})", ex);
        }
    }

    private static void SaveHistoryLogsToDisk(List<SmartLockLogEntry> logs)
    {
        if (!_hooks.PersistSettingsAndHistoryToDisk) return;
        try
        {
            lock (HistoryFileLock)
            {
                string tempFile = HistoryLogFilePath + ".tmp";
                string json = JsonSerializer.Serialize(logs, HistoryJsonOptions);
                File.WriteAllText(tempFile, json);
                File.Move(tempFile, HistoryLogFilePath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SmartLock] 保存历史巡检记录失败 (路径: {HistoryLogFilePath})", ex);
        }
    }

    private static void SaveSettings()
    {
        if (!_hooks.PersistSettingsAndHistoryToDisk) return;
        try
        {
            var settings = LayoutStorageService.LoadSettings();
            var timingCfg = _timing.Config;
            settings.SmartLockEnabled = true;
            settings.SmartLockSafetySchemaVersion = CurrentSmartLockSafetySchemaVersion;
            settings.SmartLockIdleSeconds = timingCfg.IdleThresholdSeconds;
            settings.SmartLockRecheckSeconds = timingCfg.RecheckIntervalSeconds;
            settings.SmartLockMaxRecheckBackoffSeconds = timingCfg.MaxRecheckBackoffSeconds;
            settings.SmartLockBackoffTriggerConfirmations = timingCfg.BackoffTriggerConfirmations;
            if (_savedCustomTimingConfig.HasValue)
            {
                var customCfg = _savedCustomTimingConfig.Value;
                settings.SmartLockHasCustomTiming = true;
                settings.SmartLockCustomIdleSeconds = customCfg.IdleThresholdSeconds;
                settings.SmartLockCustomRecheckSeconds = customCfg.RecheckIntervalSeconds;
                settings.SmartLockCustomMaxRecheckBackoffSeconds = customCfg.MaxRecheckBackoffSeconds;
                settings.SmartLockCustomInputAlertIdleSeconds = customCfg.InputAlertIdleSeconds;
            }
            else
            {
                settings.SmartLockHasCustomTiming = false;
            }
            settings.SmartLockCountdownSeconds = _countdownSeconds;
            settings.SmartLockCameraDeviceId = _cameraDeviceId;
            settings.SmartLockOwnerVerifyEnabled = _ownerVerifyEnabled;
            settings.SmartLockVerifyOnInputAfterIdle = _verifyOnInputAfterIdle;
            settings.SmartLockInputAlertIdleSeconds = timingCfg.InputAlertIdleSeconds;
            settings.SmartLockOwnerSimilarityThreshold = _ownerSimilarityThreshold;
            settings.SmartLockStrictNoFaceOnInput = _strictNoFaceOnInput;
            settings.SmartLockPrivacyCurtainEnabled = _privacyCurtainEnabled;
            settings.SmartLockIntruderCaptureEnabled = _intruderCaptureEnabled;
            LayoutStorageService.SaveSettings(settings);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 保存智能锁屏配置失败", ex);
        }
    }
}
