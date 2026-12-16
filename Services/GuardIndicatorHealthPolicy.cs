using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

public static class GuardIndicatorHealthPolicy
{
    private static readonly TimeSpan AllowedFutureSkew = TimeSpan.FromSeconds(1);

    public static SmartLockGuardVisualState Evaluate(
        SmartLockGuardStatus? status,
        DateTime nowUtc,
        bool isParentProcessAlive,
        bool isRecovering = false,
        bool hasRecoveryFailed = false)
    {
        nowUtc = NormalizeUtc(nowUtc);

        if (hasRecoveryFailed) return SmartLockGuardVisualState.Failed;
        if (isRecovering) return SmartLockGuardVisualState.Recovering;
        if (!isParentProcessAlive) return SmartLockGuardVisualState.Failed;
        if (status is null) return SmartLockGuardVisualState.Starting;
        if (status.ExplicitShutdown) return SmartLockGuardVisualState.Unknown;
        if (!IsHeartbeatFresh(status, nowUtc)) return SmartLockGuardVisualState.Unknown;
        if (status.MonitorLoopLastTickUtc == default) return SmartLockGuardVisualState.Starting;
        if (!IsMonitorLoopFresh(status, nowUtc)) return SmartLockGuardVisualState.Unknown;
        if (!status.SelfCheckPassed) return SmartLockGuardVisualState.Starting;
        if (status.ProtectionState == SmartLockProtectionState.Paused)
        {
            if (status.PauseUntilUtc is null) return SmartLockGuardVisualState.Unknown;
            return NormalizeUtc(status.PauseUntilUtc.Value) > nowUtc
                ? SmartLockGuardVisualState.Paused
                : SmartLockGuardVisualState.Unknown;
        }

        if (!string.IsNullOrWhiteSpace(status.DegradedReason)) return SmartLockGuardVisualState.Degraded;
        return SmartLockGuardVisualState.Guarding;
    }

    public static bool IsHeartbeatFresh(SmartLockGuardStatus status, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(status);
        return IsFresh(
            status.HeartbeatUtc,
            nowUtc,
            TimeSpan.FromSeconds(SmartLockGuardLimits.HeartbeatTimeoutSeconds));
    }

    public static bool IsMonitorLoopFresh(SmartLockGuardStatus status, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(status);
        return IsFresh(
            status.MonitorLoopLastTickUtc,
            nowUtc,
            TimeSpan.FromSeconds(SmartLockGuardLimits.MonitorLoopTimeoutSeconds));
    }

    public static DateTime NormalizeUtc(DateTime value)
    {
        if (value.Kind == DateTimeKind.Local) return value.ToUniversalTime();
        return value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }

    /// <summary>
    /// 暂停倒计时环剩余比例：1 表示刚暂停（满环），0 表示已到期；结果钳制在 [0,1]。
    /// 起点异常（不早于截止）但尚未到期时按满环处理，避免出现负比例或除零。
    /// </summary>
    public static double ComputePauseProgress(DateTime pauseStartUtc, DateTime pauseUntilUtc, DateTime nowUtc)
    {
        pauseStartUtc = NormalizeUtc(pauseStartUtc);
        pauseUntilUtc = NormalizeUtc(pauseUntilUtc);
        nowUtc = NormalizeUtc(nowUtc);
        if (nowUtc >= pauseUntilUtc) return 0;
        double totalMilliseconds = (pauseUntilUtc - pauseStartUtc).TotalMilliseconds;
        if (totalMilliseconds <= 0) return 1;
        double remainingMilliseconds = (pauseUntilUtc - nowUtc).TotalMilliseconds;
        return Math.Clamp(remainingMilliseconds / totalMilliseconds, 0, 1);
    }

    private static bool IsFresh(DateTime timestampUtc, DateTime nowUtc, TimeSpan timeout)
    {
        if (timestampUtc == default) return false;
        TimeSpan age = NormalizeUtc(nowUtc) - NormalizeUtc(timestampUtc);
        return age <= timeout && age >= -AllowedFutureSkew;
    }

    /// <summary>
    /// 快照缩减唯一判定点：显式退出优先于一切，其次过滤无效 PID、识别主进程切换，最后丢弃乱序/重复旧快照。
    /// </summary>
    public static GuardSnapshotDecision EvaluateSnapshot(
        SmartLockGuardStatus? latestAccepted,
        long lastAcceptedSequence,
        int currentParentPid,
        SmartLockGuardStatus incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        if (incoming.ExplicitShutdown) return GuardSnapshotDecision.ExplicitShutdown;
        if (incoming.ProcessId <= 0) return GuardSnapshotDecision.RejectInvalidProcessId;
        if (incoming.ProcessId != currentParentPid) return GuardSnapshotDecision.AcceptNewParent;
        if (latestAccepted is not null && incoming.Sequence <= lastAcceptedSequence)
        {
            return GuardSnapshotDecision.RejectStaleSnapshot;
        }
        return GuardSnapshotDecision.Accept;
    }
}

/// <summary>
/// 指示器对收到的守护快照应采取的唯一动作
/// </summary>
public enum GuardSnapshotDecision
{
    Accept,
    AcceptNewParent,
    ExplicitShutdown,
    RejectInvalidProcessId,
    RejectStaleSnapshot
}

public readonly record struct GuardRestartDecision(
    bool IsAllowed,
    TimeSpan BackoffDelay,
    TimeSpan RetryAfter,
    DateTime WindowResetUtc,
    int AttemptsInWindow,
    int RemainingAttempts);

public sealed class RestartLimiter
{
    private readonly object _sync = new();
    private readonly int _maxAttempts;
    private readonly TimeSpan _window;
    private DateTime _windowStartedUtc;
    private int _attempts;

    public RestartLimiter()
        : this(
            SmartLockGuardLimits.MaxRestartAttemptsPerWindow,
            TimeSpan.FromSeconds(SmartLockGuardLimits.RestartWindowSeconds))
    {
    }

    public RestartLimiter(int maxAttempts, TimeSpan window)
    {
        if (maxAttempts <= 0) throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));
        _maxAttempts = maxAttempts;
        _window = window;
    }

    public int AttemptsInWindow
    {
        get
        {
            lock (_sync) return _attempts;
        }
    }

    public DateTime WindowStartedUtc
    {
        get
        {
            lock (_sync) return _windowStartedUtc;
        }
    }

    public DateTime WindowResetUtc
    {
        get
        {
            lock (_sync)
            {
                return _windowStartedUtc == default ? default : _windowStartedUtc.Add(_window);
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _windowStartedUtc = default;
            _attempts = 0;
        }
    }

    public GuardRestartDecision TryAcquire(DateTime nowUtc)
    {
        nowUtc = GuardIndicatorHealthPolicy.NormalizeUtc(nowUtc);
        lock (_sync)
        {
            if (_windowStartedUtc == default || nowUtc < _windowStartedUtc || nowUtc >= _windowStartedUtc.Add(_window))
            {
                _windowStartedUtc = nowUtc;
                _attempts = 0;
            }

            DateTime windowResetUtc = _windowStartedUtc.Add(_window);
            if (_attempts >= _maxAttempts)
            {
                TimeSpan retryAfter = windowResetUtc > nowUtc ? windowResetUtc - nowUtc : TimeSpan.Zero;
                return new GuardRestartDecision(
                    false,
                    TimeSpan.Zero,
                    retryAfter,
                    windowResetUtc,
                    _attempts,
                    0);
            }

            int attemptIndex = _attempts;
            _attempts++;
            TimeSpan backoff = TimeSpan.FromSeconds(Math.Min(32, 1 << Math.Min(attemptIndex, 5)));
            return new GuardRestartDecision(
                true,
                backoff,
                backoff,
                windowResetUtc,
                _attempts,
                _maxAttempts - _attempts);
        }
    }
}