#if DEBUG
using System.Text;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 基于 .NET 10 原生 TimeProvider 的精准单闹钟调度器单元测试（DesktopAlarmScheduler）：
/// 通过内存假时钟零等待验证 0 空转停表、毫秒级精准唤醒、60 天长延时 30 分钟安全分片、
/// 多模块竞争调度、休眠补弹、系统时钟前后跳变校准与防御性防死循环。
/// </summary>
internal static class DesktopAlarmSchedulerTests
{
    private sealed class ManualFakeTimeProvider : TimeProvider
    {
        private sealed class FakeTimer : ITimer
        {
            private readonly ManualFakeTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private bool _disposed;

            public DateTimeOffset? NextFireUtc { get; private set; }

            public FakeTimer(ManualFakeTimeProvider owner, TimerCallback callback, object? state)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed) return false;
                NextFireUtc = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : _owner._utcNow.Add(dueTime);
                return true;
            }

            public void Fire()
            {
                if (_disposed) return;
                NextFireUtc = null;
                _callback(_state);
            }

            public void Dispose()
            {
                _disposed = true;
                NextFireUtc = null;
                _owner._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _utcNow;

        public ManualFakeTimeProvider(DateTime startLocal)
        {
            var localOffset = TimeZoneInfo.Local.GetUtcOffset(startLocal);
            _utcNow = new DateTimeOffset(DateTime.SpecifyKind(startLocal, DateTimeKind.Unspecified), localOffset).ToUniversalTime();
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>
        /// 模拟正常流逝时间：沿途依次触发所有到期的 ITimer（完整模拟分片接力）
        /// </summary>
        public void Advance(TimeSpan delta)
        {
            DateTimeOffset targetUtc = _utcNow.Add(delta);
            int guard = 0;
            while (guard++ < 10000)
            {
                var nextTimer = _timers
                    .Where(t => t.NextFireUtc.HasValue && t.NextFireUtc.Value <= targetUtc)
                    .OrderBy(t => t.NextFireUtc!.Value)
                    .FirstOrDefault();

                if (nextTimer == null)
                    break;

                _utcNow = nextTimer.NextFireUtc!.Value;
                nextTimer.Fire();
            }

            _utcNow = targetUtc;
        }

        /// <summary>
        /// 模拟电脑休眠或系统修改时钟（时钟直接跃迁而不逐段触发休眠期间的 Timer）
        /// </summary>
        public void JumpClockWithoutFiring(TimeSpan delta)
        {
            _utcNow = _utcNow.Add(delta);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("A01_无待唤醒项时0空转停表_新增后精确到点触发", A01_ZeroIdleAndExactWake),
            ("A02_长延时60天自动30分钟安全分片_不溢出不提前误触发_第60天准时唤醒", A02_SixtyDayChunkingNoOverflowOrEarlyTrigger),
            ("A03_多模块竞争最近唤醒时刻_先触发最早者再无缝切至下一个", A03_MultiSourceEarliestArbitration),
            ("A04_模拟合盖休眠5小时与时钟前跳_唤醒瞬间立即补弹并重算", A04_SleepResumeAndForwardClockJump),
            ("A05_系统时间向后回调2小时_重算延后不提前误触发", A05_BackwardClockChangeDelaysCleanly),
            ("A06_源误返回过去时刻防御性限流_绝不产生0ms死循环", A06_DefensiveGuardAgainstPastWakeReturn),
            ("A07_并发Recalculate乐观版本栅栏_陈旧线程绝不覆盖更早的新闹钟", A07_ConcurrentRecalculateStaleResultNeverOverwritesNewerAlarm)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"DesktopAlarmScheduler (TimeProvider) 单元测试报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine("============================================================");

        foreach (var (name, run) in tests)
        {
            try
            {
                run();
                passed++;
                sb.AppendLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                sb.AppendLine($"[FAIL] {name}");
                sb.AppendLine($"       -> {ex.Message}");
            }
        }

        sb.AppendLine("------------------------------------------------------------");
        sb.AppendLine($"单闹钟引擎测试总计: {tests.Length} 项 | 通过: {passed} | 失败: {failed}");
        sb.AppendLine("============================================================");
        return (passed, failed, sb.ToString());
    }

    private static void A01_ZeroIdleAndExactWake()
    {
        var start = new DateTime(2026, 12, 9, 10, 0, 0);
        var fakeClock = new ManualFakeTimeProvider(start);
        using var scheduler = new DesktopAlarmScheduler(fakeClock);

        DateTime? target = null;
        int fireCount = 0;

        scheduler.RegisterSource(
            "TodoMemo",
            now => target.HasValue && target.Value > now ? target : null,
            _ => fireCount++);

        Assert(!scheduler.IsTimerArmed && scheduler.NextLogicalWakeLocal == null, "全静默时定时器必须完全停转");
        fakeClock.Advance(TimeSpan.FromHours(10));
        Assert(fireCount == 0, "全静默期间不应触发任何回调");

        // 新增一个 15 分钟后的待办
        target = fakeClock.GetLocalNow().DateTime.AddMinutes(15);
        scheduler.Recalculate();
        Assert(scheduler.IsTimerArmed && scheduler.LastArmedTimerDelay == TimeSpan.FromMinutes(15), "应精确预约 15 分钟延时");

        fakeClock.Advance(TimeSpan.FromMinutes(14) + TimeSpan.FromSeconds(59));
        Assert(fireCount == 0, "差 1 秒到点时绝不提前触发");

        fakeClock.Advance(TimeSpan.FromSeconds(1));
        Assert(fireCount == 1, "精确到达 15 分钟瞬间必须触发 1 次");
        Assert(!scheduler.IsTimerArmed, "无后续待办时触发完成后应自动停表");
    }

    private static void A02_SixtyDayChunkingNoOverflowOrEarlyTrigger()
    {
        var start = new DateTime(2026, 12, 9, 10, 0, 0);
        var fakeClock = new ManualFakeTimeProvider(start);
        using var scheduler = new DesktopAlarmScheduler(fakeClock, maxChunkDelay: TimeSpan.FromMinutes(30));

        // 60 天 > uint.MaxValue/int.MaxValue 普通单次 Timer 极易溢出的长延时
        DateTime target = start.AddDays(60);
        int fireCount = 0;

        scheduler.RegisterSource(
            "LongTask",
            now => target > now ? target : null,
            _ => fireCount++);

        Assert(scheduler.LastArmedTimerDelay == TimeSpan.FromMinutes(30), "超过 30 分钟的长延时必须安全分片为 30 分钟");

        // 快进 59 天 23 小时 59 分钟（沿途经过 2879 次安全分片心跳，业务回调必须 0 次误触发！）
        fakeClock.Advance(TimeSpan.FromDays(60) - TimeSpan.FromMinutes(1));
        Assert(fireCount == 0, $"60 天前 1 分钟不应提前触发，实际 fireCount={fireCount}");

        // 走完最后 1 分钟
        fakeClock.Advance(TimeSpan.FromMinutes(1));
        Assert(fireCount == 1, "到达第 60 天准确时刻必须触发 1 次");
    }

    private static void A03_MultiSourceEarliestArbitration()
    {
        var start = new DateTime(2026, 12, 9, 10, 0, 0);
        var fakeClock = new ManualFakeTimeProvider(start);
        using var scheduler = new DesktopAlarmScheduler(fakeClock);

        DateTime creditTime = start.AddMinutes(10);
        DateTime todoTime = start.AddMinutes(25);
        var firedOrder = new List<string>();

        scheduler.RegisterSource("TodoMemo", now => todoTime > now ? todoTime : null, _ => firedOrder.Add("TodoMemo"));
        scheduler.RegisterSource("CreditGuard", now => creditTime > now ? creditTime : null, _ => firedOrder.Add("CreditGuard"));

        Assert(scheduler.NextLogicalWakeLocal == creditTime, "多模块竞争时应自动选择最早的 CreditGuard (+10m)");

        fakeClock.Advance(TimeSpan.FromMinutes(10));
        Assert(firedOrder.Count == 1 && firedOrder[0] == "CreditGuard", "10 分钟时应只触发 CreditGuard");
        Assert(scheduler.NextLogicalWakeLocal == todoTime && scheduler.LastArmedTimerDelay == TimeSpan.FromMinutes(15),
            "CreditGuard 触发后应自动无缝重算预约 15 分钟后的 TodoMemo");

        fakeClock.Advance(TimeSpan.FromMinutes(15));
        Assert(firedOrder.Count == 2 && firedOrder[1] == "TodoMemo", "25 分钟时应准确触发 TodoMemo");
        Assert(!scheduler.IsTimerArmed, "全部触发完成后应自动停表");
    }

    private static void A04_SleepResumeAndForwardClockJump()
    {
        var start = new DateTime(2026, 12, 9, 10, 0, 0);
        var fakeClock = new ManualFakeTimeProvider(start);
        using var scheduler = new DesktopAlarmScheduler(fakeClock);

        DateTime due1 = start.AddHours(1);  // 11:00
        DateTime due2 = start.AddHours(8);  // 18:00
        int fired = 0;

        scheduler.RegisterSource(
            "TodoMemo",
            now => due1 > now ? due1 : (due2 > now ? due2 : null),
            _ => fired++);

        // 模拟合盖休眠 5 小时（系统时钟跳到 15:00，期间 Timer 未触发）
        fakeClock.JumpClockWithoutFiring(TimeSpan.FromHours(5));
        Assert(fired == 0, "休眠期间未收到唤醒事件前不应触发");

        // 收到 PowerModes.Resume / TimeChanged 外部事件
        scheduler.NotifyExternalClockOrWakeEvent("PowerModes.Resume");
        Assert(fired == 1, "唤醒瞬间必须立即触发业务刷新以补弹 11:00 逾期项");
        Assert(scheduler.NextLogicalWakeLocal == due2, "补弹后应立即重算并预约下一个未来时刻 18:00");
    }

    private static void A05_BackwardClockChangeDelaysCleanly()
    {
        var start = new DateTime(2026, 12, 9, 10, 0, 0);
        var fakeClock = new ManualFakeTimeProvider(start);
        using var scheduler = new DesktopAlarmScheduler(fakeClock);

        DateTime due = start.AddMinutes(20); // 10:20
        int dueTriggers = 0;

        scheduler.RegisterSource(
            "TodoMemo",
            now => due > now ? due : null,
            now =>
            {
                if (now >= due) dueTriggers++;
            });

        // 系统时钟被手动向后调慢 2 小时 -> 变成 08:00
        fakeClock.JumpClockWithoutFiring(TimeSpan.FromHours(-2));
        scheduler.NotifyExternalClockOrWakeEvent("SystemEvents.TimeChanged");

        Assert(dueTriggers == 0, "时钟回调至 08:00 时尚未到 10:20，不应误弹");
        Assert(scheduler.NextLogicalWakeLocal == due, "逻辑目标仍应为 10:20");
        Assert(scheduler.LastArmedTimerDelay == TimeSpan.FromMinutes(30), "剩余 2 小时 20 分应自动切为 30 分钟分片");

        // 正常推进 2 小时 19 分 -> 仍未到点
        fakeClock.Advance(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(19));
        Assert(dueTriggers == 0, "10:19 仍未到 10:20");

        // 再过 1 分钟到达 10:20 -> 准时触发
        fakeClock.Advance(TimeSpan.FromMinutes(1));
        Assert(dueTriggers == 1, "10:20 准时触发");
    }

    private static void A06_DefensiveGuardAgainstPastWakeReturn()
    {
        var start = new DateTime(2026, 12, 9, 10, 0, 0);
        var fakeClock = new ManualFakeTimeProvider(start);
        using var scheduler = new DesktopAlarmScheduler(fakeClock);

        // 模拟异常业务源误返回一个过去时间
        scheduler.RegisterSource("BuggySource", now => now.AddSeconds(-5), _ => { });
        Assert(scheduler.LastArmedTimerDelay >= TimeSpan.FromSeconds(1),
            "业务源误返回过去时刻时，调度器必须启用 >=1s 的防死循环最小保护延时");
    }

    private static void A07_ConcurrentRecalculateStaleResultNeverOverwritesNewerAlarm()
    {
        var start = new DateTime(2026, 12, 9, 10, 0, 0);
        var fakeClock = new ManualFakeTimeProvider(start);
        using var scheduler = new DesktopAlarmScheduler(fakeClock);

        DateTime staleTime = start.AddMinutes(20);  // 10:20
        DateTime urgentTime = start.AddMinutes(2);  // 10:02
        bool injectedNewer = false;

        // 在第一轮 Recalculate 查询回调执行期间，同步插队触发一轮更新的 Recalculate（返回更早的 10:02）
        scheduler.RegisterSource(
            "RaceSource",
            now =>
            {
                if (!injectedNewer)
                {
                    injectedNewer = true;
                    // 模拟另一线程在第一轮查询锁外窗口期间插入了更紧急的 10:02 并先完成 Recalculate
                    scheduler.Recalculate();
                    return staleTime; // 第一轮最终带着过时的 10:20 返回试图提交
                }
                return urgentTime;
            },
            _ => { });

        Assert(scheduler.NextLogicalWakeLocal == urgentTime,
            $"陈旧轮次的 10:20 绝不能覆盖更新轮次已预约的 10:02，实际={scheduler.NextLogicalWakeLocal}");
        Assert(scheduler.LastArmedTimerDelay == TimeSpan.FromMinutes(2),
            "底层 ITimer 应保持更新轮次的 2 分钟延时");
    }
}
#endif
