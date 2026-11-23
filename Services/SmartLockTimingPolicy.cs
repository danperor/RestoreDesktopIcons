namespace RestoreDesktopIcons.Services;

/// <summary>
/// 智能离席守护场景策略预设
/// </summary>
public enum SmartLockTimingPreset
{
    /// <summary>
    /// 🏢 办公均衡（默认）：警戒 20s · 首检 60s · 复检 60s → 平滑退避≤240s
    /// </summary>
    OfficeBalanced,

    /// <summary>
    /// 🔒 高敏隐私：警戒 10s · 首检 30s · 复检 30s → 平滑退避≤120s
    /// </summary>
    HighSecurity,

    /// <summary>
    /// 🎬 观影低打扰：警戒 30s · 首检 180s · 复检 120s → 平滑退避≤360s
    /// </summary>
    MediaRelaxed,

    /// <summary>
    /// ⚙️ 自定义参数组合
    /// </summary>
    Custom
}

/// <summary>
/// 参数关系校验提示级别
/// </summary>
public enum SmartLockTimingNoticeSeverity
{
    Info,
    Warning
}

/// <summary>
/// 跨时间参数关系校验编码
/// </summary>
public enum SmartLockTimingNoticeCode
{
    /// <summary>
    /// 动键鼠警戒时长 ≥ 默认首次空闲巡检时长（首检会早于警戒触发）
    /// </summary>
    AlertNotShorterThanIdle,

    /// <summary>
    /// 用户主动将最大退避上限设为 0（已关闭退避）
    /// </summary>
    BackoffDisabledByUser,

    /// <summary>
    /// 最大退避上限 ≤ 默认在岗复检间隔（按硬不变量绝不反向缩短，退避等效不生效）
    /// </summary>
    BackoffCapNotGreaterThanRecheck,

    /// <summary>
    /// 默认首次空闲巡检时长 > 最大退避上限（在岗复检将比首次巡检更频密）
    /// </summary>
    IdleLongerThanMaxBackoff
}

/// <summary>
/// 结构化的跨参数关系校验提示条目（单一真值来源，供 UI 时间轴与自动化测试共用）
/// </summary>
public readonly record struct SmartLockTimingNotice(
    SmartLockTimingNoticeCode Code,
    SmartLockTimingNoticeSeverity Severity,
    string ShortTag,
    string Message);

/// <summary>
/// 不可变、经硬不变量规范化后的智能离席时间配置值对象
/// </summary>
public readonly record struct SmartLockTimingConfig
{
    public const int MinIdleThresholdSeconds = 10;
    public const int MaxIdleThresholdSeconds = 7200;
    public const int DefaultIdleThresholdSeconds = 60;

    public const int MinRecheckIntervalSeconds = 10;
    public const int MaxRecheckIntervalSeconds = 3600;
    public const int DefaultRecheckIntervalSeconds = 60;

    /// <summary>
    /// 0 表示显式关闭在岗退避；非 0 时有效范围为 [15, 3600] 秒
    /// </summary>
    public const int DisabledBackoffCapSeconds = 0;
    public const int MinEnabledBackoffCapSeconds = 15;
    public const int MaxAllowedBackoffCapSeconds = 3600;
    public const int DefaultMaxRecheckBackoffSeconds = 240;

    public const int MinInputAlertIdleSeconds = 5;
    public const int MaxInputAlertIdleSeconds = 300;
    public const int DefaultInputAlertIdleSeconds = 20;

    public const int MinBackoffTriggerConfirmations = 1;
    public const int MaxBackoffTriggerConfirmations = 10;
    public const int DefaultBackoffTriggerConfirmations = 2;

    /// <summary>
    /// 平滑乘性退避倍率（×1.5，步进按 5 秒对齐并严格递增直至封顶）
    /// </summary>
    public const double BackoffStepMultiplier = 1.5;

    public int IdleThresholdSeconds { get; }
    public int RecheckIntervalSeconds { get; }
    public int MaxRecheckBackoffSeconds { get; }
    public int InputAlertIdleSeconds { get; }
    public int BackoffTriggerConfirmations { get; }

    public SmartLockTimingConfig(
        int idleThresholdSeconds,
        int recheckIntervalSeconds,
        int maxRecheckBackoffSeconds,
        int inputAlertIdleSeconds,
        int backoffTriggerConfirmations = DefaultBackoffTriggerConfirmations)
    {
        IdleThresholdSeconds = ClampIdleThreshold(idleThresholdSeconds);
        RecheckIntervalSeconds = ClampRecheckInterval(recheckIntervalSeconds);
        MaxRecheckBackoffSeconds = ClampMaxRecheckBackoff(maxRecheckBackoffSeconds);
        InputAlertIdleSeconds = ClampInputAlertIdle(inputAlertIdleSeconds);
        BackoffTriggerConfirmations = ClampBackoffTriggerConfirmations(backoffTriggerConfirmations);
    }

    public static SmartLockTimingConfig Default { get; } = FromPreset(SmartLockTimingPreset.OfficeBalanced);

    /// <summary>
    /// 当前配置下退避是否有实际生效空间（未关闭且上限严格大于默认复检间隔）
    /// </summary>
    public bool IsBackoffConfiguredActive =>
        MaxRecheckBackoffSeconds > DisabledBackoffCapSeconds &&
        MaxRecheckBackoffSeconds > RecheckIntervalSeconds;

    public static int ClampIdleThreshold(int seconds) =>
        Math.Clamp(seconds, MinIdleThresholdSeconds, MaxIdleThresholdSeconds);

    public static int ClampRecheckInterval(int seconds) =>
        Math.Clamp(seconds, MinRecheckIntervalSeconds, MaxRecheckIntervalSeconds);

    public static int ClampMaxRecheckBackoff(int seconds) =>
        seconds <= DisabledBackoffCapSeconds
            ? DisabledBackoffCapSeconds
            : Math.Clamp(seconds, MinEnabledBackoffCapSeconds, MaxAllowedBackoffCapSeconds);

    public static int ClampInputAlertIdle(int seconds) =>
        Math.Clamp(seconds, MinInputAlertIdleSeconds, MaxInputAlertIdleSeconds);

    public static int ClampBackoffTriggerConfirmations(int count) =>
        Math.Clamp(count, MinBackoffTriggerConfirmations, MaxBackoffTriggerConfirmations);

    public static SmartLockTimingConfig FromPreset(
        SmartLockTimingPreset preset,
        int backoffTriggerConfirmations = DefaultBackoffTriggerConfirmations) => preset switch
    {
        SmartLockTimingPreset.HighSecurity => new SmartLockTimingConfig(
            idleThresholdSeconds: 30,
            recheckIntervalSeconds: 30,
            maxRecheckBackoffSeconds: 120,
            inputAlertIdleSeconds: 10,
            backoffTriggerConfirmations: backoffTriggerConfirmations),

        SmartLockTimingPreset.MediaRelaxed => new SmartLockTimingConfig(
            idleThresholdSeconds: 180,
            recheckIntervalSeconds: 120,
            maxRecheckBackoffSeconds: 360,
            inputAlertIdleSeconds: 30,
            backoffTriggerConfirmations: backoffTriggerConfirmations),

        _ => new SmartLockTimingConfig(
            idleThresholdSeconds: 60,
            recheckIntervalSeconds: 60,
            maxRecheckBackoffSeconds: 240,
            inputAlertIdleSeconds: 20,
            backoffTriggerConfirmations: backoffTriggerConfirmations)
    };

    public SmartLockTimingPreset MatchPreset()
    {
        if (MatchesCoreFields(FromPreset(SmartLockTimingPreset.OfficeBalanced, BackoffTriggerConfirmations)))
            return SmartLockTimingPreset.OfficeBalanced;
        if (MatchesCoreFields(FromPreset(SmartLockTimingPreset.HighSecurity, BackoffTriggerConfirmations)))
            return SmartLockTimingPreset.HighSecurity;
        if (MatchesCoreFields(FromPreset(SmartLockTimingPreset.MediaRelaxed, BackoffTriggerConfirmations)))
            return SmartLockTimingPreset.MediaRelaxed;
        return SmartLockTimingPreset.Custom;
    }

    private bool MatchesCoreFields(SmartLockTimingConfig other) =>
        IdleThresholdSeconds == other.IdleThresholdSeconds &&
        RecheckIntervalSeconds == other.RecheckIntervalSeconds &&
        MaxRecheckBackoffSeconds == other.MaxRecheckBackoffSeconds &&
        InputAlertIdleSeconds == other.InputAlertIdleSeconds;

    public static string GetPresetDisplayName(SmartLockTimingPreset preset) => preset switch
    {
        SmartLockTimingPreset.OfficeBalanced => "办公均衡",
        SmartLockTimingPreset.HighSecurity => "高敏隐私",
        SmartLockTimingPreset.MediaRelaxed => "观影低打扰",
        _ => "自定义"
    };

    public SmartLockTimingConfig WithIdleThreshold(int seconds) =>
        new(seconds, RecheckIntervalSeconds, MaxRecheckBackoffSeconds, InputAlertIdleSeconds, BackoffTriggerConfirmations);

    public SmartLockTimingConfig WithRecheckInterval(int seconds) =>
        new(IdleThresholdSeconds, seconds, MaxRecheckBackoffSeconds, InputAlertIdleSeconds, BackoffTriggerConfirmations);

    public SmartLockTimingConfig WithMaxRecheckBackoff(int seconds) =>
        new(IdleThresholdSeconds, RecheckIntervalSeconds, seconds, InputAlertIdleSeconds, BackoffTriggerConfirmations);

    public SmartLockTimingConfig WithInputAlertIdle(int seconds) =>
        new(IdleThresholdSeconds, RecheckIntervalSeconds, MaxRecheckBackoffSeconds, seconds, BackoffTriggerConfirmations);

    public SmartLockTimingConfig WithBackoffTriggerConfirmations(int count) =>
        new(IdleThresholdSeconds, RecheckIntervalSeconds, MaxRecheckBackoffSeconds, InputAlertIdleSeconds, count);
}

/// <summary>
/// 动键鼠警戒与认主信任窗口的单一真值判定结果
/// </summary>
public readonly record struct AlertWindowEvaluation(
    bool IsWakeVerifyEnabled,
    bool IsAlertArmed,
    bool IsInPostCameraVerifyTrustWindow,
    int SecondsUntilAlert,
    double EffectiveUnverifiedSeconds);

/// <summary>
/// 在岗保持复检与平滑退避调度评估结果
/// </summary>
public readonly record struct RecheckScheduleEvaluation(
    int DefaultIntervalSeconds,
    int EffectiveIntervalSeconds,
    int MaxBackoffCapSeconds,
    bool IsBackoffConfiguredActive,
    bool IsBackoffActive,
    bool IsAtBackoffCap,
    int ConsecutiveSoloConfirmations,
    int NextStepIntervalSeconds);

/// <summary>
/// 下次定时巡检倒计时与预计触发时刻
/// </summary>
public readonly record struct NextCheckEtaEvaluation(
    uint RemainingSeconds,
    DateTime? EstimatedNextUtc);

/// <summary>
/// 纯函数、无状态、零 UI/硬件依赖的智能离席时间策略与退避算法引擎：
/// 作为状态机、实时状态栏、配置界面时间轴与单元测试的唯一真值来源。
/// </summary>
public static class SmartLockTimingPolicy
{
    private const uint TickWrapGuardThreshold = 0xFFFF0000u;

    /// <summary>
    /// 安全计算无符号 32 位系统毫秒 Tick 差值（免疫 49.7 天回绕与轻微时钟倒退）
    /// </summary>
    public static uint ComputeSafeElapsedMilliseconds(uint currentTick, uint startTick)
    {
        uint elapsedMs = unchecked(currentTick - startTick);
        return elapsedMs > TickWrapGuardThreshold ? 0u : elapsedMs;
    }

    public static uint ComputeSafeElapsedSeconds(uint currentTick, uint startTick) =>
        ComputeSafeElapsedMilliseconds(currentTick, startTick) / 1000u;

    /// <summary>
    /// 统一判定“动键鼠警戒”与“刚认主信任期”：
    /// 核心硬不变量：
    /// 1) “刚通过摄像头独处认主”与“刚动过键鼠”享有同等的 InputAlertIdleSeconds 信任窗口；
    /// 2) 警戒时长绝不随在岗复检退避延长；
    /// 3) 使用 effectiveUnverified = Min(idleSeconds, sinceLastOwnerVerified)，彻底避免 since=+Infinity 时减法溢出。
    /// </summary>
    public static AlertWindowEvaluation EvaluateAlertWindow(
        SmartLockTimingConfig config,
        bool isOwnerVerificationActive,
        bool verifyOnInputAfterIdle,
        uint idleSeconds,
        double secondsSinceLastOwnerVerified)
    {
        bool wakeEnabled = isOwnerVerificationActive && verifyOnInputAfterIdle;
        double safeSince = double.IsNaN(secondsSinceLastOwnerVerified)
            ? double.PositiveInfinity
            : Math.Max(0.0, secondsSinceLastOwnerVerified);

        double effectiveUnverified = Math.Min(idleSeconds, safeSince);
        if (!wakeEnabled)
        {
            return new AlertWindowEvaluation(
                IsWakeVerifyEnabled: false,
                IsAlertArmed: false,
                IsInPostCameraVerifyTrustWindow: false,
                SecondsUntilAlert: 0,
                EffectiveUnverifiedSeconds: effectiveUnverified);
        }

        int alertSec = config.InputAlertIdleSeconds;
        bool isArmed = effectiveUnverified >= alertSec;
        bool inPostVerifyTrust = !isArmed &&
                                 idleSeconds >= (uint)alertSec &&
                                 safeSince < alertSec;
        int secUntilAlert = isArmed
            ? 0
            : Math.Max(1, (int)Math.Ceiling(alertSec - effectiveUnverified));

        return new AlertWindowEvaluation(
            IsWakeVerifyEnabled: true,
            IsAlertArmed: isArmed,
            IsInPostCameraVerifyTrustWindow: inPostVerifyTrust,
            SecondsUntilAlert: secUntilAlert,
            EffectiveUnverifiedSeconds: effectiveUnverified);
    }

    /// <summary>
    /// 尺度自适应平滑乘性退避（×1.5，向 5 秒网格对齐，严格递增直至封顶）：
    /// 硬不变量：
    /// 1) 仅认主模式生效；基础模式固定返回默认复检间隔；
    /// 2) 当 MaxRecheckBackoffSeconds == 0（显式关闭）或 ≤ RecheckIntervalSeconds 时，绝不反向缩短默认间隔；
    /// 3) 连续独处认主满 BackoffTriggerConfirmations 次后启动退避，任意区间均在有限步内平滑收敛至上限。
    /// </summary>
    public static int ComputeBackedOffRecheckSeconds(
        SmartLockTimingConfig config,
        bool isOwnerVerificationActive,
        int consecutiveSoloConfirmations)
    {
        int baseSec = config.RecheckIntervalSeconds;
        int capSec = config.MaxRecheckBackoffSeconds;

        if (!isOwnerVerificationActive ||
            capSec <= SmartLockTimingConfig.DisabledBackoffCapSeconds ||
            capSec <= baseSec)
        {
            return baseSec;
        }

        if (consecutiveSoloConfirmations < config.BackoffTriggerConfirmations)
        {
            return baseSec;
        }

        int steps = consecutiveSoloConfirmations - (config.BackoffTriggerConfirmations - 1);
        long current = baseSec;

        for (int i = 0; i < steps && current < capSec; i++)
        {
            long next = ComputeNextSmoothStep(current, capSec);
            current = next;
        }

        return (int)Math.Clamp(current, baseSec, capSec);
    }

    /// <summary>
    /// 计算单步平滑乘性推进（×1.5 四舍五入至 5 秒整倍，且保证至少递增 1 秒、不超过上限）
    /// </summary>
    public static long ComputeNextSmoothStep(long currentSeconds, long capSeconds)
    {
        if (currentSeconds >= capSeconds) return capSeconds;

        double scaled = currentSeconds * SmartLockTimingConfig.BackoffStepMultiplier;
        long roundedTo5 = (long)Math.Round(scaled / 5.0, MidpointRounding.AwayFromZero) * 5L;
        long strictlyIncreased = Math.Max(currentSeconds + 1L, roundedTo5);
        return Math.Min(capSeconds, strictlyIncreased);
    }

    /// <summary>
    /// 计算在岗保持复检与退避的完整运行态评估（含下一步预告值）
    /// </summary>
    public static RecheckScheduleEvaluation EvaluateRecheckSchedule(
        SmartLockTimingConfig config,
        bool isOwnerVerificationActive,
        SmartLockMonitorPhase phase,
        int consecutiveSoloConfirmations,
        int currentEffectiveRecheckSeconds)
    {
        int baseSec = config.RecheckIntervalSeconds;
        int capSec = config.MaxRecheckBackoffSeconds;
        bool configuredActive = isOwnerVerificationActive && config.IsBackoffConfiguredActive;

        int effective = (isOwnerVerificationActive && phase == SmartLockMonitorPhase.InPresenceHolding)
            ? Math.Max(baseSec, currentEffectiveRecheckSeconds)
            : baseSec;

        if (configuredActive)
        {
            effective = Math.Min(effective, capSec);
        }
        else
        {
            effective = baseSec;
        }

        bool isBackedOff = configuredActive &&
                           phase == SmartLockMonitorPhase.InPresenceHolding &&
                           effective > baseSec;
        bool atCap = isBackedOff && effective >= capSec;

        int nextStep = configuredActive
            ? ComputeBackedOffRecheckSeconds(config, isOwnerVerificationActive, Math.Max(0, consecutiveSoloConfirmations) + 1)
            : baseSec;

        return new RecheckScheduleEvaluation(
            DefaultIntervalSeconds: baseSec,
            EffectiveIntervalSeconds: effective,
            MaxBackoffCapSeconds: capSec,
            IsBackoffConfiguredActive: configuredActive,
            IsBackoffActive: isBackedOff,
            IsAtBackoffCap: atCap,
            ConsecutiveSoloConfirmations: Math.Max(0, consecutiveSoloConfirmations),
            NextStepIntervalSeconds: nextStep);
    }

    /// <summary>
    /// 计算距离下一次定时巡检的剩余秒数及毫秒级精确预计时刻（无 ±1s 跳动）
    /// </summary>
    public static NextCheckEtaEvaluation ComputeNextCheckEta(
        uint nextCameraCheckAtIdleSeconds,
        uint effectiveIdleMilliseconds,
        DateTime nowUtc,
        bool isScheduleActive)
    {
        uint idleSeconds = effectiveIdleMilliseconds / 1000u;
        uint remainSec = nextCameraCheckAtIdleSeconds > idleSeconds
            ? nextCameraCheckAtIdleSeconds - idleSeconds
            : 0u;

        if (!isScheduleActive)
        {
            return new NextCheckEtaEvaluation(remainSec, null);
        }

        long targetMs = (long)nextCameraCheckAtIdleSeconds * 1000L;
        long remainMs = Math.Max(0L, targetMs - effectiveIdleMilliseconds);
        return new NextCheckEtaEvaluation(remainSec, nowUtc.AddMilliseconds(remainMs));
    }

    /// <summary>
    /// 统一校验 4 项核心时间参数之间的业务语义关系，返回结构化软提示列表（硬不变量已在配置与算法层兜底）
    /// </summary>
    public static IReadOnlyList<SmartLockTimingNotice> ValidateRelations(
        SmartLockTimingConfig config,
        bool ownerVerifyEnabled,
        bool verifyOnInputAfterIdle)
    {
        var notices = new List<SmartLockTimingNotice>(3);

        if (ownerVerifyEnabled && verifyOnInputAfterIdle &&
            config.InputAlertIdleSeconds >= config.IdleThresholdSeconds)
        {
            notices.Add(new SmartLockTimingNotice(
                SmartLockTimingNoticeCode.AlertNotShorterThanIdle,
                SmartLockTimingNoticeSeverity.Warning,
                $"警戒({config.InputAlertIdleSeconds}s)≥首检({config.IdleThresholdSeconds}s)",
                $"警戒时长 ({config.InputAlertIdleSeconds}s) ≥ 默认首次巡检 ({config.IdleThresholdSeconds}s)，定时首检将早于“动键鼠警戒”触发，建议缩短警戒时长。"));
        }

        if (ownerVerifyEnabled)
        {
            if (config.MaxRecheckBackoffSeconds == SmartLockTimingConfig.DisabledBackoffCapSeconds)
            {
                notices.Add(new SmartLockTimingNotice(
                    SmartLockTimingNoticeCode.BackoffDisabledByUser,
                    SmartLockTimingNoticeSeverity.Info,
                    "退避已关闭",
                    $"已手动关闭在岗退避（上限设为 0s），在岗期间将固定按默认 {config.RecheckIntervalSeconds}s 复检。"));
            }
            else if (config.MaxRecheckBackoffSeconds <= config.RecheckIntervalSeconds)
            {
                notices.Add(new SmartLockTimingNotice(
                    SmartLockTimingNoticeCode.BackoffCapNotGreaterThanRecheck,
                    SmartLockTimingNoticeSeverity.Warning,
                    $"退避上限({config.MaxRecheckBackoffSeconds}s)≤复检({config.RecheckIntervalSeconds}s)",
                    $"最大退避上限 ({config.MaxRecheckBackoffSeconds}s) ≤ 默认复检间隔 ({config.RecheckIntervalSeconds}s)，按安全规则绝不缩短默认复检，当前按默认 {config.RecheckIntervalSeconds}s 固定执行。"));
            }
            else if (config.IdleThresholdSeconds > config.MaxRecheckBackoffSeconds)
            {
                notices.Add(new SmartLockTimingNotice(
                    SmartLockTimingNoticeCode.IdleLongerThanMaxBackoff,
                    SmartLockTimingNoticeSeverity.Info,
                    $"首检({config.IdleThresholdSeconds}s)>退避上限({config.MaxRecheckBackoffSeconds}s)",
                    $"默认首次巡检 ({config.IdleThresholdSeconds}s) 长于最大退避上限 ({config.MaxRecheckBackoffSeconds}s)：首次仍按 {config.IdleThresholdSeconds}s 触发，进入在岗保持后复检频率（{config.RecheckIntervalSeconds}s→{config.MaxRecheckBackoffSeconds}s）会更频密。"));
            }
        }

        return notices;
    }
}

/// <summary>
/// 智能离席时间状态机内核：
/// 收口全部时间基线、在岗保持阶段、独处连击、退避间隔与主人信任时间戳，通过显式事件转移保证所有硬不变量原子成立。
/// </summary>
internal sealed class SmartLockTimingTracker
{
    public SmartLockTimingConfig Config { get; private set; } = SmartLockTimingConfig.Default;
    public SmartLockMonitorPhase Phase { get; private set; } = SmartLockMonitorPhase.IdleWaiting;
    public int ConsecutiveSoloOwnerConfirmations { get; private set; }
    public int CurrentEffectiveRecheckIntervalSeconds { get; private set; } = SmartLockTimingConfig.DefaultRecheckIntervalSeconds;
    public bool LastPresenceHadMultiNearFaces { get; private set; }
    public DateTime LastOwnerVerifiedUtc { get; private set; } = DateTime.MinValue;
    public uint LastKnownInputTick { get; private set; }
    public uint EffectiveIdleStartTick { get; private set; }
    public uint NextCameraCheckAtIdleSeconds { get; private set; } = SmartLockTimingConfig.DefaultIdleThresholdSeconds;

    public void ResetAll(SmartLockTimingConfig config, uint currentTick, uint? latestInputTick)
    {
        Config = config;
        ResetBaseline(currentTick, latestInputTick, clearOwnerVerifyTrust: true);
    }

    public void ApplyConfig(
        SmartLockTimingConfig newConfig,
        uint currentTick,
        uint? latestInputTick,
        uint currentIdleSeconds,
        bool isOwnerVerificationActive,
        bool resetBaseline,
        bool clearOwnerVerifyTrust = false)
    {
        bool idleThresholdChanged = Config.IdleThresholdSeconds != newConfig.IdleThresholdSeconds;
        bool recheckBaseChanged = Config.RecheckIntervalSeconds != newConfig.RecheckIntervalSeconds;
        bool backoffCapOrTriggerChanged =
            Config.MaxRecheckBackoffSeconds != newConfig.MaxRecheckBackoffSeconds ||
            Config.BackoffTriggerConfirmations != newConfig.BackoffTriggerConfirmations;

        Config = newConfig;

        if (resetBaseline)
        {
            ResetBaseline(currentTick, latestInputTick, clearOwnerVerifyTrust);
            return;
        }

        if (idleThresholdChanged && Phase == SmartLockMonitorPhase.IdleWaiting)
        {
            NextCameraCheckAtIdleSeconds = (uint)Config.IdleThresholdSeconds;
        }

        if (recheckBaseChanged)
        {
            ResetBackoff();
            if (Phase != SmartLockMonitorPhase.IdleWaiting)
            {
                NextCameraCheckAtIdleSeconds = currentIdleSeconds + (uint)Config.RecheckIntervalSeconds;
            }
            return;
        }

        if (backoffCapOrTriggerChanged)
        {
            int prevEffective = CurrentEffectiveRecheckIntervalSeconds;
            int recomputed = SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(
                Config,
                isOwnerVerificationActive,
                ConsecutiveSoloOwnerConfirmations);
            CurrentEffectiveRecheckIntervalSeconds = recomputed;
            if (Phase == SmartLockMonitorPhase.InPresenceHolding && recomputed != prevEffective)
            {
                // 仅当有效复检间隔实际发生变化（例如缩短上限或关闭退避）时重排下次复检，避免无故推迟当前未变周期
                NextCameraCheckAtIdleSeconds = currentIdleSeconds + (uint)recomputed;
            }
        }
    }

    public void ResetBaseline(uint currentTick, uint? latestInputTick, bool clearOwnerVerifyTrust = false)
    {
        if (latestInputTick.HasValue)
        {
            LastKnownInputTick = latestInputTick.Value;
        }
        EffectiveIdleStartTick = currentTick;
        NextCameraCheckAtIdleSeconds = (uint)Config.IdleThresholdSeconds;
        Phase = SmartLockMonitorPhase.IdleWaiting;
        ResetBackoff();
        if (clearOwnerVerifyTrust)
        {
            LastOwnerVerifiedUtc = DateTime.MinValue;
        }
    }

    public void ResetBackoff(bool markMultiFacePause = false)
    {
        ConsecutiveSoloOwnerConfirmations = 0;
        CurrentEffectiveRecheckIntervalSeconds = Config.RecheckIntervalSeconds;
        LastPresenceHadMultiNearFaces = markMultiFacePause;
    }

    public void ClearOwnerTrustAndBackoff()
    {
        ResetBackoff();
        LastOwnerVerifiedUtc = DateTime.MinValue;
    }

    public void RecordOwnerVerifiedNow(DateTime nowUtc)
    {
        LastOwnerVerifiedUtc = nowUtc;
    }

    public void ConsumeInputEdgeOnly(uint latestInputTick)
    {
        LastKnownInputTick = latestInputTick;
    }

    /// <summary>
    /// 合法提交新键鼠输入（正常活跃期、刚独处认主信任期或基础模式）：同步更新基线并归零在岗退避
    /// </summary>
    public (uint IdleSeconds, bool WasHoldingOrBackedOff) CommitUserInput(
        uint inputTick,
        uint currentTick,
        bool isOwnerVerificationActive)
    {
        var prevSchedule = EvaluateRecheckSchedule(isOwnerVerificationActive);
        bool wasHoldingOrBackedOff = Phase != SmartLockMonitorPhase.IdleWaiting || prevSchedule.IsBackoffActive;

        LastKnownInputTick = inputTick;
        EffectiveIdleStartTick = inputTick;
        ResetBackoff();
        NextCameraCheckAtIdleSeconds = (uint)Config.IdleThresholdSeconds;
        Phase = SmartLockMonitorPhase.IdleWaiting;

        uint idleSec = SmartLockTimingPolicy.ComputeSafeElapsedSeconds(currentTick, EffectiveIdleStartTick);
        return (idleSec, wasHoldingOrBackedOff);
    }

    /// <summary>
    /// 认主巡检确认为原主人独处（FaceCount == 1）：授予 20s 信任窗、推进连击并按平滑乘性公式计算下次复检间隔
    /// </summary>
    public RecheckScheduleEvaluation OnSoloOwnerPresenceConfirmed(
        DateTime nowUtc,
        uint currentIdleSeconds,
        bool isOwnerVerificationActive)
    {
        Phase = SmartLockMonitorPhase.InPresenceHolding;
        LastOwnerVerifiedUtc = nowUtc;
        LastPresenceHadMultiNearFaces = false;
        ConsecutiveSoloOwnerConfirmations++;

        int nextInterval = SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(
            Config,
            isOwnerVerificationActive,
            ConsecutiveSoloOwnerConfirmations);
        CurrentEffectiveRecheckIntervalSeconds = nextInterval;
        NextCameraCheckAtIdleSeconds = currentIdleSeconds + (uint)nextInterval;

        return EvaluateRecheckSchedule(isOwnerVerificationActive);
    }

    /// <summary>
    /// 认主巡检或终检同框检测到多张近距人脸：暂停退避恢复默认间隔，且清空信任时间戳保持警戒武装
    /// </summary>
    public void OnMultiFaceOwnerPresenceConfirmed(uint currentIdleSeconds)
    {
        Phase = SmartLockMonitorPhase.InPresenceHolding;
        LastOwnerVerifiedUtc = DateTime.MinValue;
        ResetBackoff(markMultiFacePause: true);
        NextCameraCheckAtIdleSeconds = currentIdleSeconds + (uint)Config.RecheckIntervalSeconds;
    }

    /// <summary>
    /// 倒计时终检/自动核验无人键鼠干预下确认为原主人（独处或多脸）：退避必须归零，仅独处时授予信任窗
    /// </summary>
    public void OnCountdownPresenceRecovered(DateTime nowUtc, uint currentIdleSeconds, bool multiFace)
    {
        Phase = SmartLockMonitorPhase.InPresenceHolding;
        LastOwnerVerifiedUtc = multiFace ? DateTime.MinValue : nowUtc;
        ResetBackoff(markMultiFacePause: multiFace);
        NextCameraCheckAtIdleSeconds = currentIdleSeconds + (uint)Config.RecheckIntervalSeconds;
    }

    /// <summary>
    /// 基础模式检测到近距人脸在岗：不做退避，按默认间隔复检
    /// </summary>
    public void OnBasicFacePresenceConfirmed(uint currentIdleSeconds)
    {
        ResetBackoff();
        Phase = SmartLockMonitorPhase.InPresenceHolding;
        NextCameraCheckAtIdleSeconds = currentIdleSeconds + (uint)Config.RecheckIntervalSeconds;
    }

    /// <summary>
    /// 摄像头异常或 LockWorkStation 失败：归零退避，按默认复检间隔重试
    /// </summary>
    public void OnRetryBackoff(uint currentIdleSeconds)
    {
        ResetBackoff();
        Phase = SmartLockMonitorPhase.RetryBackoff;
        NextCameraCheckAtIdleSeconds = currentIdleSeconds + (uint)Config.RecheckIntervalSeconds;
    }

    /// <summary>
    /// 进入任何遮罩/倒计时缓冲：立即归零退避
    /// </summary>
    public void OnCountdownEntered(uint? latestInputTick)
    {
        ResetBackoff();
        if (latestInputTick.HasValue)
        {
            LastKnownInputTick = latestInputTick.Value;
        }
    }

    public double GetSecondsSinceLastOwnerVerified(DateTime nowUtc)
    {
        if (LastOwnerVerifiedUtc == DateTime.MinValue) return double.PositiveInfinity;
        return Math.Max(0.0, (nowUtc - LastOwnerVerifiedUtc).TotalSeconds);
    }

    public uint PeekEffectiveIdleMilliseconds(uint currentTick, uint? currentInputTick, bool isOwnerVerificationPending)
    {
        if (!currentInputTick.HasValue) return 0u;

        // 认主核验/认主倒计时/警戒待验期间绝不让未核验的键鼠抖动在显示或日志里把空闲秒数归零
        if (currentInputTick.Value != LastKnownInputTick && !isOwnerVerificationPending)
        {
            return SmartLockTimingPolicy.ComputeSafeElapsedMilliseconds(currentTick, currentInputTick.Value);
        }

        return SmartLockTimingPolicy.ComputeSafeElapsedMilliseconds(currentTick, EffectiveIdleStartTick);
    }

    public AlertWindowEvaluation EvaluateAlertWindow(
        DateTime nowUtc,
        uint idleSeconds,
        bool isOwnerVerificationActive,
        bool verifyOnInputAfterIdle) =>
        SmartLockTimingPolicy.EvaluateAlertWindow(
            Config,
            isOwnerVerificationActive,
            verifyOnInputAfterIdle,
            idleSeconds,
            GetSecondsSinceLastOwnerVerified(nowUtc));

    public RecheckScheduleEvaluation EvaluateRecheckSchedule(bool isOwnerVerificationActive) =>
        SmartLockTimingPolicy.EvaluateRecheckSchedule(
            Config,
            isOwnerVerificationActive,
            Phase,
            ConsecutiveSoloOwnerConfirmations,
            CurrentEffectiveRecheckIntervalSeconds);

    public NextCheckEtaEvaluation ComputeNextCheckEta(
        uint effectiveIdleMs,
        DateTime nowUtc,
        bool isScheduleActive) =>
        SmartLockTimingPolicy.ComputeNextCheckEta(
            NextCameraCheckAtIdleSeconds,
            effectiveIdleMs,
            nowUtc,
            isScheduleActive);
}
