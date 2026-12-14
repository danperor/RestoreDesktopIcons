#if DEBUG
using System.Text;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 主程序/指示器自动重启限流器自测：窗口上限、指数退避、窗口重置、时间回拨与手动复位。
/// 目标是不允许出现崩溃循环，同时保证连续失败后红色常显所需的决策数据完整。
/// </summary>
internal static class RestartLimiterTest
{
    private static readonly DateTime BaseUtc = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"断言失败: {message}");
    }

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("R01_构造参数校验_非正次数与非正窗口必须抛异常", R01_ConstructorValidation),
            ("R02_首次获取允许且退避1秒_计数与剩余额度正确", R02_FirstAcquireAllowsWithOneSecondBackoff),
            ("R03_窗口内最多3次_指数退避1_2_4秒_第4次拒绝并给出重试时刻", R03_WindowLimitAndExponentialBackoff),
            ("R04_窗口到期后自动重置并恢复允许", R04_WindowExpiryResetsQuota),
            ("R05_系统时间回拨必须安全重置窗口", R05_ClockRollbackResetsWindow),
            ("R06_手动Reset立即清空额度与窗口", R06_ManualResetClearsState),
            ("R07_窗口重置时刻在未开始时为空_开始后等于起点加窗口", R07_WindowResetUtcLifecycle),
            ("R08_被拒绝的尝试不得消耗额度", R08_RejectedAcquireDoesNotConsumeQuota),
            ("R09_退避封顶32秒且默认参数与设计上限一致", R09_BackoffCapAndDefaultLimits)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"守护重启限流策略自测报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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
        sb.AppendLine($"总计: {tests.Length} 项 | 通过: {passed} | 失败: {failed}");
        sb.AppendLine("============================================================");
        return (passed, failed, sb.ToString());
    }

    private static void R01_ConstructorValidation()
    {
        Assert(Throws<ArgumentOutOfRangeException>(() => new RestartLimiter(0, TimeSpan.FromSeconds(60))),
            "重启次数上限为 0 必须被拒绝");
        Assert(Throws<ArgumentOutOfRangeException>(() => new RestartLimiter(-1, TimeSpan.FromSeconds(60))),
            "重启次数上限为负必须被拒绝");
        Assert(Throws<ArgumentOutOfRangeException>(() => new RestartLimiter(3, TimeSpan.Zero)),
            "限流窗口为 0 必须被拒绝");
        Assert(Throws<ArgumentOutOfRangeException>(() => new RestartLimiter(3, TimeSpan.FromSeconds(-60))),
            "限流窗口为负必须被拒绝");
    }

    private static void R02_FirstAcquireAllowsWithOneSecondBackoff()
    {
        var limiter = new RestartLimiter(3, TimeSpan.FromSeconds(60));
        var decision = limiter.TryAcquire(BaseUtc);

        Assert(decision.IsAllowed, "窗口内首次重启必须允许");
        Assert(decision.BackoffDelay == TimeSpan.FromSeconds(1), "首次退避必须为 1 秒");
        Assert(decision.RetryAfter == decision.BackoffDelay, "允许时 RetryAfter 应等于本次退避等待");
        Assert(decision.AttemptsInWindow == 1 && decision.RemainingAttempts == 2, "计数与剩余额度必须准确");
        Assert(decision.WindowResetUtc == BaseUtc.AddSeconds(60), "窗口重置时刻必须等于窗口起点加窗口长度");
        Assert(limiter.AttemptsInWindow == 1 && limiter.WindowStartedUtc == BaseUtc, "限流器内部状态必须与决策一致");
    }

    private static void R03_WindowLimitAndExponentialBackoff()
    {
        var limiter = new RestartLimiter(3, TimeSpan.FromSeconds(60));
        var first = limiter.TryAcquire(BaseUtc);
        var second = limiter.TryAcquire(BaseUtc.AddSeconds(5));
        var third = limiter.TryAcquire(BaseUtc.AddSeconds(10));

        Assert(first.BackoffDelay == TimeSpan.FromSeconds(1) && second.BackoffDelay == TimeSpan.FromSeconds(2)
            && third.BackoffDelay == TimeSpan.FromSeconds(4), "退避必须按 1/2/4 秒指数增长");
        Assert(third.RemainingAttempts == 0, "第三次后窗口额度必须耗尽");

        var fourth = limiter.TryAcquire(BaseUtc.AddSeconds(15));
        Assert(!fourth.IsAllowed, "60 秒内第 4 次自动重启必须被拒绝，防止崩溃循环");
        Assert(fourth.BackoffDelay == TimeSpan.Zero, "被拒绝时不应再给出退避延迟");
        Assert(fourth.RetryAfter == TimeSpan.FromSeconds(45), $"拒绝时必须告知窗口剩余等待，实际={fourth.RetryAfter}");
        Assert(fourth.WindowResetUtc == BaseUtc.AddSeconds(60) && fourth.RemainingAttempts == 0,
            "拒绝决策必须携带窗口重置时刻供红色常显提示");
    }

    private static void R04_WindowExpiryResetsQuota()
    {
        var limiter = new RestartLimiter(3, TimeSpan.FromSeconds(60));
        limiter.TryAcquire(BaseUtc);
        limiter.TryAcquire(BaseUtc.AddSeconds(1));
        limiter.TryAcquire(BaseUtc.AddSeconds(2));
        Assert(!limiter.TryAcquire(BaseUtc.AddSeconds(3)).IsAllowed, "前置条件：窗口额度必须已耗尽");

        var afterWindow = limiter.TryAcquire(BaseUtc.AddSeconds(60));
        Assert(afterWindow.IsAllowed, "窗口到期后必须恢复允许自动重启");
        Assert(afterWindow.AttemptsInWindow == 1 && afterWindow.RemainingAttempts == 2, "新窗口计数必须从头开始");
        Assert(afterWindow.BackoffDelay == TimeSpan.FromSeconds(1), "新窗口退避必须重新从 1 秒起步");
        Assert(afterWindow.WindowResetUtc == BaseUtc.AddSeconds(120), "新窗口重置时刻必须随起点滚动");
    }

    private static void R05_ClockRollbackResetsWindow()
    {
        var limiter = new RestartLimiter(3, TimeSpan.FromSeconds(60));
        limiter.TryAcquire(BaseUtc);
        var rollback = limiter.TryAcquire(BaseUtc.AddSeconds(-30));

        Assert(rollback.IsAllowed, "系统时间回拨不得把限流器锁死");
        Assert(rollback.AttemptsInWindow == 1 && rollback.WindowResetUtc == BaseUtc.AddSeconds(30),
            "回拨后必须以新时刻重建窗口，避免长期拒绝恢复");
        Assert(limiter.WindowStartedUtc == BaseUtc.AddSeconds(-30), "窗口起点必须更新为回拨后的时间");
    }

    private static void R06_ManualResetClearsState()
    {
        var limiter = new RestartLimiter(3, TimeSpan.FromSeconds(60));
        limiter.TryAcquire(BaseUtc);
        limiter.TryAcquire(BaseUtc.AddSeconds(1));
        limiter.TryAcquire(BaseUtc.AddSeconds(2));
        Assert(!limiter.TryAcquire(BaseUtc.AddSeconds(3)).IsAllowed, "前置条件：自动恢复必须已被限流");

        limiter.Reset();
        Assert(limiter.AttemptsInWindow == 0 && limiter.WindowStartedUtc == default, "手动复位必须清空计数与窗口起点");
        Assert(limiter.WindowResetUtc == default, "无活动窗口时窗口重置时刻必须为空");

        var manual = limiter.TryAcquire(BaseUtc.AddSeconds(4));
        Assert(manual.IsAllowed && manual.BackoffDelay == TimeSpan.FromSeconds(1),
            "用户手动点击立即重启必须能绕过此前的自动限流状态");
    }

    private static void R07_WindowResetUtcLifecycle()
    {
        var limiter = new RestartLimiter();
        Assert(limiter.WindowResetUtc == default, "尚未发生任何重启时不存在窗口重置时刻");
        Assert(limiter.AttemptsInWindow == 0, "初始计数必须为 0");

        limiter.TryAcquire(BaseUtc);
        Assert(limiter.WindowResetUtc == BaseUtc.AddSeconds(SmartLockGuardLimits.RestartWindowSeconds),
            "首次重启后窗口重置时刻必须与默认 60 秒窗口一致");
    }

    private static void R08_RejectedAcquireDoesNotConsumeQuota()
    {
        var limiter = new RestartLimiter(1, TimeSpan.FromSeconds(30));
        Assert(limiter.TryAcquire(BaseUtc).IsAllowed, "唯一一次额度必须可用");

        var rejectedOnce = limiter.TryAcquire(BaseUtc.AddSeconds(1));
        var rejectedTwice = limiter.TryAcquire(BaseUtc.AddSeconds(2));
        Assert(!rejectedOnce.IsAllowed && !rejectedTwice.IsAllowed, "超额尝试必须持续被拒绝");
        Assert(limiter.AttemptsInWindow == 1, "被拒绝的尝试绝不能增加计数，否则窗口统计失真");
        Assert(rejectedTwice.RetryAfter == TimeSpan.FromSeconds(28), "剩余等待必须随当前时间精确递减");

        var afterWindow = limiter.TryAcquire(BaseUtc.AddSeconds(30));
        Assert(afterWindow.IsAllowed && afterWindow.AttemptsInWindow == 1, "窗口结束后必须能正常恢复一次额度");
    }

    private static void R09_BackoffCapAndDefaultLimits()
    {
        Assert(SmartLockGuardLimits.MaxRestartAttemptsPerWindow == 3 && SmartLockGuardLimits.RestartWindowSeconds == 60,
            "默认限流必须与设计一致：60 秒内最多 3 次");
        Assert(SmartLockGuardLimits.MinPauseMinutes == 1 && SmartLockGuardLimits.MaxPauseMinutes == 1440,
            "暂停上下限必须为 1 分钟至 24 小时，不存在永久暂停档位");

        var limiter = new RestartLimiter(8, TimeSpan.FromSeconds(600));
        var expectedSeconds = new[] { 1, 2, 4, 8, 16, 32, 32, 32 };
        for (int i = 0; i < expectedSeconds.Length; i++)
        {
            var decision = limiter.TryAcquire(BaseUtc.AddSeconds(i * 10));
            Assert(decision.IsAllowed, $"窗口内第 {i + 1} 次必须允许");
            Assert(decision.BackoffDelay == TimeSpan.FromSeconds(expectedSeconds[i]),
                $"第 {i + 1} 次退避应为 {expectedSeconds[i]} 秒（32 秒封顶），实际={decision.BackoffDelay.TotalSeconds} 秒");
        }
    }

    private static bool Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }
}
#endif