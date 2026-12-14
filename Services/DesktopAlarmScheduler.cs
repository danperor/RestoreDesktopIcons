using Microsoft.Win32;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 桌面精准单闹钟调度内核（基于 .NET 10 原生 TimeProvider + ITimer，零外部依赖）：
/// - 全局仅维护 1 个指向全系统“最近下一次唤醒时刻”的一次性精准定时器；
/// - 平时无待唤醒项时定时器完全停转（0 空转、0 CPU 唤醒）；
/// - 长延时自动按 30 分钟安全分片（杜绝 24.8 天 / 49.7 天 Timer 溢出并抗时钟漂移）；
/// - 支持注入模拟 TimeProvider，实现零等待、毫秒级确定性单元测试。
/// </summary>
public sealed class DesktopAlarmScheduler : IDisposable
{
    public static readonly TimeSpan DefaultMaxChunkDelay = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MinGuardRetryDelay = TimeSpan.FromSeconds(1);

    private sealed class SourceEntry
    {
        public required string Key { get; init; }
        public required Func<DateTime, DateTime?> GetNextWakeTime { get; init; }
        public required Action<DateTime> OnWakeTriggered { get; init; }
        public DateTime? LastPlannedWakeLocal { get; set; }
    }

    private readonly object _syncLock = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _maxChunkDelay;
    private readonly Dictionary<string, SourceEntry> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly ITimer _timer;

    private DateTime? _nextLogicalWakeLocal;
    private TimeSpan? _lastArmedTimerDelay;
    private long _recalcGeneration;
    private bool _isDisposed;

    public DesktopAlarmScheduler(TimeProvider? timeProvider = null, TimeSpan? maxChunkDelay = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxChunkDelay = maxChunkDelay.HasValue && maxChunkDelay.Value > TimeSpan.Zero
            ? maxChunkDelay.Value
            : DefaultMaxChunkDelay;

        _timer = _timeProvider.CreateTimer(
            OnTimerFired,
            state: null,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// 当前计划的最近一次逻辑唤醒时刻（无待唤醒项时为 null）
    /// </summary>
    public DateTime? NextLogicalWakeLocal
    {
        get { lock (_syncLock) return _nextLogicalWakeLocal; }
    }

    /// <summary>
    /// 当前底层 ITimer 实际预约的延时（用于单测验证 30 分钟分片与空转停表）
    /// </summary>
    public TimeSpan? LastArmedTimerDelay
    {
        get { lock (_syncLock) return _lastArmedTimerDelay; }
    }

    public bool IsTimerArmed
    {
        get { lock (_syncLock) return _lastArmedTimerDelay.HasValue; }
    }

    public DateTime GetLocalNow() => _timeProvider.GetLocalNow().DateTime;

    public void RegisterSource(
        string key,
        Func<DateTime, DateTime?> getNextWakeTime,
        Action<DateTime> onWakeTriggered,
        bool triggerInitialEvaluation = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(getNextWakeTime);
        ArgumentNullException.ThrowIfNull(onWakeTriggered);

        lock (_syncLock)
        {
            if (_isDisposed) return;

            _sources[key] = new SourceEntry
            {
                Key = key,
                GetNextWakeTime = getNextWakeTime,
                OnWakeTriggered = onWakeTriggered
            };
        }

        if (triggerInitialEvaluation)
        {
            DateTime now = GetLocalNow();
            SafeInvokeSource(key, onWakeTriggered, now);
        }

        Recalculate();
    }

    public void UnregisterSource(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        lock (_syncLock)
        {
            if (_isDisposed) return;
            _sources.Remove(key);
        }

        Recalculate();
    }

    /// <summary>
    /// 数据变更（新增/编辑/搁置/完成/删除）后立即重算全系统最近一次唤醒闹钟：
    /// 采用单调递增 _recalcGeneration 乐观版本栅栏，彻底杜绝多线程并发重算时旧查询覆盖新闹钟的竞态。
    /// </summary>
    public void Recalculate()
    {
        long generation;
        List<SourceEntry> snapshot;
        lock (_syncLock)
        {
            if (_isDisposed) return;
            generation = ++_recalcGeneration;
            snapshot = _sources.Values.ToList();
        }

        DateTime now = GetLocalNow();
        DateTime? earliest = null;
        var plannedPerSource = new Dictionary<string, DateTime?>(snapshot.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var src in snapshot)
        {
            DateTime? candidate = null;
            try
            {
                candidate = src.GetNextWakeTime(now);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[AlarmScheduler] 查询模块「{src.Key}」下次唤醒时刻异常", ex);
            }

            plannedPerSource[src.Key] = candidate;
            if (candidate.HasValue && (!earliest.HasValue || candidate.Value < earliest.Value))
            {
                earliest = candidate.Value;
            }
        }

        lock (_syncLock)
        {
            if (_isDisposed || _recalcGeneration != generation)
            {
                // 已有更新的一轮 Recalculate 接管调度，直接丢弃本轮陈旧计算结果
                return;
            }

            foreach (var kv in plannedPerSource)
            {
                if (_sources.TryGetValue(kv.Key, out var entry))
                {
                    entry.LastPlannedWakeLocal = kv.Value;
                }
            }

            ArmTimerLocked(earliest, now);
        }
    }

    /// <summary>
    /// 外部桌面事件（休眠唤醒 / 锁屏解锁 / 修改系统时间或时区）到来时立即触发全模块核验并重算闹钟
    /// </summary>
    public void NotifyExternalClockOrWakeEvent(string reason)
    {
        List<SourceEntry> snapshot;
        lock (_syncLock)
        {
            if (_isDisposed) return;
            snapshot = _sources.Values.ToList();
        }

        DateTime now = GetLocalNow();
        AppLogger.Debug($"[AlarmScheduler] 收到系统事件({reason})，立即校时并刷新 {snapshot.Count} 个调度源");

        foreach (var src in snapshot)
        {
            SafeInvokeSource(src.Key, src.OnWakeTriggered, now);
        }

        Recalculate();
    }

    private void OnTimerFired(object? state)
    {
        DateTime now = GetLocalNow();
        List<SourceEntry> dueSources = [];
        DateTime? currentTarget;

        lock (_syncLock)
        {
            if (_isDisposed) return;
            currentTarget = _nextLogicalWakeLocal;

            // 若仍早于逻辑目标时刻，说明本次仅为 30 分钟安全分片心跳，无需打扰业务模块，直接预约下一段分片
            if (currentTarget.HasValue && now < currentTarget.Value)
            {
                ArmTimerLocked(currentTarget, now);
                return;
            }

            foreach (var src in _sources.Values)
            {
                if (src.LastPlannedWakeLocal.HasValue && now >= src.LastPlannedWakeLocal.Value)
                {
                    dueSources.Add(src);
                }
            }

            // 极端兜底：目标已到但所有源的 LastPlannedWakeLocal 均略高于 now（如毫秒误差）时仍全量核验一次
            if (dueSources.Count == 0 && currentTarget.HasValue)
            {
                dueSources.AddRange(_sources.Values);
            }
        }

        foreach (var src in dueSources)
        {
            SafeInvokeSource(src.Key, src.OnWakeTriggered, now);
        }

        Recalculate();
    }

    private void ArmTimerLocked(DateTime? targetLocal, DateTime now)
    {
        _nextLogicalWakeLocal = targetLocal;

        if (!targetLocal.HasValue)
        {
            _lastArmedTimerDelay = null;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        TimeSpan remaining = targetLocal.Value - now;
        TimeSpan delay;

        if (remaining <= TimeSpan.Zero)
        {
            // 防御性最小间隔：避免业务方误返回 <= now 导致 0ms 死循环空转
            delay = MinGuardRetryDelay;
        }
        else if (remaining > _maxChunkDelay)
        {
            delay = _maxChunkDelay;
        }
        else
        {
            delay = remaining;
        }

        _lastArmedTimerDelay = delay;
        _timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private static void SafeInvokeSource(string key, Action<DateTime> callback, DateTime now)
    {
        try
        {
            callback(now);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[AlarmScheduler] 唤醒模块「{key}」执行异常", ex);
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _sources.Clear();
            _nextLogicalWakeLocal = null;
            _lastArmedTimerDelay = null;
        }

        _timer.Dispose();
    }
}

/// <summary>
/// 应用级桌面闹钟宿主单例：统一监听休眠唤醒、锁屏解锁与系统改时事件，供信用守护、随手备忘及未来计划任务共享
/// </summary>
public static class DesktopAlarmHost
{
    private static readonly object HostLock = new();
    private static DesktopAlarmScheduler? _scheduler;
    private static bool _isInitialized;

    public static void Initialize()
    {
        lock (HostLock)
        {
            if (_isInitialized) return;
            _isInitialized = true;
            _scheduler = new DesktopAlarmScheduler(TimeProvider.System);
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.TimeChanged += OnTimeChanged;

        AppLogger.Info("[AlarmHost] 全局桌面精准单闹钟引擎初始化完成 (TimeProvider + 休眠/解锁/校时监听)");
    }

    public static void Shutdown()
    {
        DesktopAlarmScheduler? toDispose;
        lock (HostLock)
        {
            if (!_isInitialized) return;
            _isInitialized = false;
            toDispose = _scheduler;
            _scheduler = null;
        }

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.TimeChanged -= OnTimeChanged;

        toDispose?.Dispose();
    }

    public static void RegisterSource(
        string key,
        Func<DateTime, DateTime?> getNextWakeTime,
        Action<DateTime> onWakeTriggered,
        bool triggerInitialEvaluation = false)
    {
        var scheduler = EnsureInitialized();
        scheduler.RegisterSource(key, getNextWakeTime, onWakeTriggered, triggerInitialEvaluation);
    }

    public static void UnregisterSource(string key)
    {
        DesktopAlarmScheduler? scheduler;
        lock (HostLock)
        {
            scheduler = _scheduler;
        }
        scheduler?.UnregisterSource(key);
    }

    public static void Recalculate()
    {
        DesktopAlarmScheduler? scheduler;
        lock (HostLock)
        {
            scheduler = _scheduler;
        }
        scheduler?.Recalculate();
    }

    private static DesktopAlarmScheduler EnsureInitialized()
    {
        lock (HostLock)
        {
            if (!_isInitialized || _scheduler == null)
            {
                // 若某个子服务在 Initialize 前调用，自动补齐初始化
                _isInitialized = true;
                _scheduler = new DesktopAlarmScheduler(TimeProvider.System);
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                SystemEvents.SessionSwitch += OnSessionSwitch;
                SystemEvents.TimeChanged += OnTimeChanged;
            }
            return _scheduler;
        }
    }

    private static void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            NotifyExternal("PowerModes.Resume");
        }
    }

    private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect)
        {
            NotifyExternal($"SessionSwitch.{e.Reason}");
        }
    }

    private static void OnTimeChanged(object? sender, EventArgs e)
    {
        NotifyExternal("SystemEvents.TimeChanged");
    }

    private static void NotifyExternal(string reason)
    {
        DesktopAlarmScheduler? scheduler;
        lock (HostLock)
        {
            scheduler = _scheduler;
        }
        scheduler?.NotifyExternalClockOrWakeEvent(reason);
    }
}
