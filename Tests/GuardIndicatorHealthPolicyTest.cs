#if DEBUG
using System.Text;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 独立守护指示器健康判定与快照缩减策略自测：覆盖心跳租约、主循环假活、自检门控、
/// 暂停剩余/到期切换、退化与失效优先级、显式退出区分以及乱序/旧快照丢弃。
/// 全部为纯逻辑测试，不创建真实窗口、不启动真实进程、不触碰磁盘。
/// </summary>
internal static class GuardIndicatorHealthPolicyTest
{
    private static readonly DateTime BaseUtc = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"断言失败: {message}");
    }

    private static SmartLockGuardStatus HealthyStatus(
        SmartLockProtectionState state = SmartLockProtectionState.Guarding,
        int processId = 4242,
        long sequence = 10) => new()
    {
        Sequence = sequence,
        HeartbeatUtc = BaseUtc,
        MonitorLoopLastTickUtc = BaseUtc,
        ProcessId = processId,
        ProtectionState = state,
        PauseUntilUtc = null,
        SelfCheckPassed = true,
        DegradedReason = null,
        ExplicitShutdown = false
    };

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("H01_无快照时启动中_父进程消失即失效", H01_NoSnapshotStartingAndParentGoneFails),
            ("H02_显式退出快照区别于崩溃_绝不显示守护绿色", H02_ExplicitShutdownDistinguishedFromCrash),
            ("H03_心跳主循环自检全部有效才允许守护绿色", H03_HealthySnapshotIsGuarding),
            ("H04_心跳租约过期与未来偏移篡改均为状态未知", H04_HeartbeatLeaseAndFutureSkew),
            ("H05_进程存在但主循环假活绝不显示健康", H05_MonitorLoopStallIsNotHealthy),
            ("H06_自检未通过保持恢复启动语义而非绿色", H06_SelfCheckGatePreventsGreen),
            ("H07_暂停剩余与到期切换_缺失截止按未知处理", H07_PausedDeadlineTransitions),
            ("H08_退化原因显示橙色且暂停语义优先于退化", H08_DegradedReasonAndPausedPrecedence),
            ("H09_恢复中与恢复失败优先级最高", H09_RecoveringAndFailedPrecedence),
            ("H10_UTC归一化与默认时间戳不新鲜", H10_NormalizeUtcAndDefaultTimestamp),
            ("H11_心跳与主循环新鲜度边界值精确判定", H11_FreshnessBoundaries),
            ("H12_快照缩减_显式退出_无效PID_乱序旧快照_主进程切换", H12_SnapshotReductionRules)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"守护指示器健康策略与快照缩减自测报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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

    private static void H01_NoSnapshotStartingAndParentGoneFails()
    {
        Assert(GuardIndicatorHealthPolicy.Evaluate(null, BaseUtc, isParentProcessAlive: true) == SmartLockGuardVisualState.Starting,
            "主进程存活但尚未发布任何快照时必须显示启动/自检中");
        Assert(GuardIndicatorHealthPolicy.Evaluate(null, BaseUtc, isParentProcessAlive: false) == SmartLockGuardVisualState.Failed,
            "主进程消失且非显式退出必须判定为保护失效");
        Assert(GuardIndicatorHealthPolicy.Evaluate(HealthyStatus(), BaseUtc, isParentProcessAlive: false) == SmartLockGuardVisualState.Failed,
            "即使持有新鲜快照，主进程已消失也必须失效而非绿色");
    }

    private static void H02_ExplicitShutdownDistinguishedFromCrash()
    {
        var status = HealthyStatus();
        status.ExplicitShutdown = true;
        var visual = GuardIndicatorHealthPolicy.Evaluate(status, BaseUtc, isParentProcessAlive: true);
        Assert(visual == SmartLockGuardVisualState.Unknown, "显式退出不应被误判为健康守护或崩溃恢复中");
        Assert(visual != SmartLockGuardVisualState.Guarding && visual != SmartLockGuardVisualState.Recovering,
            "显式退出路径绝不允许触发绿色或自动恢复语义");
    }

    private static void H03_HealthySnapshotIsGuarding()
    {
        var status = HealthyStatus();
        Assert(GuardIndicatorHealthPolicy.Evaluate(status, BaseUtc.AddSeconds(2), true) == SmartLockGuardVisualState.Guarding,
            "心跳 2 秒内、主循环推进、自检通过且无退化原因时必须为守护绿色");
        status.DegradedReason = "摄像头硬件缺失";
        Assert(GuardIndicatorHealthPolicy.Evaluate(status, BaseUtc.AddSeconds(2), true) == SmartLockGuardVisualState.Degraded,
            "存在退化原因时不得显示健康绿色");
    }

    private static void H04_HeartbeatLeaseAndFutureSkew()
    {
        var stale = HealthyStatus();
        stale.HeartbeatUtc = BaseUtc.AddSeconds(-4);
        Assert(GuardIndicatorHealthPolicy.Evaluate(stale, BaseUtc, true) == SmartLockGuardVisualState.Unknown,
            "心跳超过 3 秒未更新必须判定状态未知");

        var exactBoundary = HealthyStatus();
        exactBoundary.HeartbeatUtc = BaseUtc.AddSeconds(-3);
        Assert(GuardIndicatorHealthPolicy.Evaluate(exactBoundary, BaseUtc, true) == SmartLockGuardVisualState.Guarding,
            "心跳恰好 3 秒整仍在租约内，不应误报未知");

        var futureTampered = HealthyStatus();
        futureTampered.HeartbeatUtc = BaseUtc.AddSeconds(5);
        Assert(GuardIndicatorHealthPolicy.Evaluate(futureTampered, BaseUtc, true) == SmartLockGuardVisualState.Unknown,
            "心跳时间异常跳到未来超过允许偏移时必须视为不可信快照");
    }

    private static void H05_MonitorLoopStallIsNotHealthy()
    {
        var stalled = HealthyStatus();
        stalled.MonitorLoopLastTickUtc = BaseUtc.AddSeconds(-6);
        Assert(GuardIndicatorHealthPolicy.IsHeartbeatFresh(stalled, BaseUtc), "前置条件：进程心跳仍然新鲜（假活场景）");
        Assert(!GuardIndicatorHealthPolicy.IsMonitorLoopFresh(stalled, BaseUtc), "主循环超过 5 秒未推进必须识别为假活");
        Assert(GuardIndicatorHealthPolicy.Evaluate(stalled, BaseUtc, true) == SmartLockGuardVisualState.Unknown,
            "进程存在但主循环假活时绝不显示健康绿色");
    }

    private static void H06_SelfCheckGatePreventsGreen()
    {
        var status = HealthyStatus();
        status.SelfCheckPassed = false;
        Assert(GuardIndicatorHealthPolicy.Evaluate(status, BaseUtc, true) == SmartLockGuardVisualState.Starting,
            "自检未通过必须停留在启动/自检语义，等待恢复完成");
        Assert(GuardIndicatorHealthPolicy.Evaluate(status, BaseUtc, true, isRecovering: true) == SmartLockGuardVisualState.Recovering,
            "正在重启核心且自检未通过时必须显示恢复中");
    }

    private static void H07_PausedDeadlineTransitions()
    {
        var paused = HealthyStatus(SmartLockProtectionState.Paused);
        paused.PauseUntilUtc = BaseUtc.AddMinutes(15);
        Assert(GuardIndicatorHealthPolicy.Evaluate(paused, BaseUtc, true) == SmartLockGuardVisualState.Paused,
            "暂停截止在未来时必须显示已暂停");
        TimeSpan remaining = paused.PauseUntilUtc.Value - BaseUtc;
        Assert(remaining == TimeSpan.FromMinutes(15), "暂停剩余时间必须由截止时刻与当前 UTC 精确计算");

        Assert(GuardIndicatorHealthPolicy.Evaluate(paused, BaseUtc.AddMinutes(16), true) == SmartLockGuardVisualState.Unknown,
            "暂停截止已过但主进程尚未迁移时必须为状态未知，而不是继续显示暂停或擅自变绿");

        var migrated = HealthyStatus(SmartLockProtectionState.Guarding, sequence: 11);
        migrated.HeartbeatUtc = BaseUtc.AddMinutes(16);
        migrated.MonitorLoopLastTickUtc = BaseUtc.AddMinutes(16);
        Assert(GuardIndicatorHealthPolicy.Evaluate(migrated, BaseUtc.AddMinutes(16), true) == SmartLockGuardVisualState.Guarding,
            "主进程到期恢复并发布新快照后才允许回到守护绿色");

        var missingDeadline = HealthyStatus(SmartLockProtectionState.Paused);
        Assert(GuardIndicatorHealthPolicy.Evaluate(missingDeadline, BaseUtc, true) == SmartLockGuardVisualState.Unknown,
            "Paused 却缺失截止时刻属于非法快照，必须按未知处理");
    }

    private static void H08_DegradedReasonAndPausedPrecedence()
    {
        var degraded = HealthyStatus();
        degraded.DegradedReason = "摄像头权限被拒绝";
        Assert(GuardIndicatorHealthPolicy.Evaluate(degraded, BaseUtc, true) == SmartLockGuardVisualState.Degraded,
            "摄像头权限/设备异常必须呈现保护退化");

        var pausedDegraded = HealthyStatus(SmartLockProtectionState.Paused);
        pausedDegraded.PauseUntilUtc = BaseUtc.AddMinutes(5);
        pausedDegraded.DegradedReason = "摄像头被占用";
        Assert(GuardIndicatorHealthPolicy.Evaluate(pausedDegraded, BaseUtc, true) == SmartLockGuardVisualState.Paused,
            "用户主动限时暂停的语义必须优先于退化展示，避免误导为保护失效");
    }

    private static void H09_RecoveringAndFailedPrecedence()
    {
        var status = HealthyStatus();
        Assert(GuardIndicatorHealthPolicy.Evaluate(status, BaseUtc, true, isRecovering: true) == SmartLockGuardVisualState.Recovering,
            "恢复流程进行中必须显示恢复中而非直接绿色");
        Assert(GuardIndicatorHealthPolicy.Evaluate(status, BaseUtc, true, isRecovering: true, hasRecoveryFailed: true) == SmartLockGuardVisualState.Failed,
            "连续恢复失败必须红色常显，优先级高于恢复中");
        Assert(GuardIndicatorHealthPolicy.Evaluate(null, BaseUtc, false, isRecovering: true) == SmartLockGuardVisualState.Recovering,
            "重启等待期间主进程尚未就绪也应保持恢复中而非误报失效");
    }

    private static void H10_NormalizeUtcAndDefaultTimestamp()
    {
        var unspecified = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Unspecified);
        var normalized = GuardIndicatorHealthPolicy.NormalizeUtc(unspecified);
        Assert(normalized.Kind == DateTimeKind.Utc && normalized.Ticks == unspecified.Ticks,
            "未指定 Kind 的时间必须按 UTC 解释且不改写刻度");

        var utc = DateTime.SpecifyKind(unspecified, DateTimeKind.Utc);
        Assert(GuardIndicatorHealthPolicy.NormalizeUtc(utc) == utc, "UTC 时间归一化必须保持不变");

        var local = DateTime.SpecifyKind(unspecified, DateTimeKind.Local);
        Assert(GuardIndicatorHealthPolicy.NormalizeUtc(local) == local.ToUniversalTime(), "本地时间必须真正换算为 UTC");

        var status = HealthyStatus();
        status.HeartbeatUtc = default;
        Assert(!GuardIndicatorHealthPolicy.IsHeartbeatFresh(status, BaseUtc), "默认时间戳代表从未收到心跳，必须不新鲜");
        status.HeartbeatUtc = BaseUtc;
        status.MonitorLoopLastTickUtc = default;
        Assert(!GuardIndicatorHealthPolicy.IsMonitorLoopFresh(status, BaseUtc), "默认主循环时间戳代表主循环从未推进");
    }

    private static void H11_FreshnessBoundaries()
    {
        var status = HealthyStatus();
        Assert(GuardIndicatorHealthPolicy.IsHeartbeatFresh(status, BaseUtc.AddSeconds(3)), "心跳年龄等于超时阈值仍应新鲜");
        Assert(!GuardIndicatorHealthPolicy.IsHeartbeatFresh(status, BaseUtc.AddSeconds(3).AddMilliseconds(1)),
            "心跳年龄超过阈值 1 毫秒即必须过期");
        Assert(GuardIndicatorHealthPolicy.IsHeartbeatFresh(status, BaseUtc.AddSeconds(-1)),
            "未来 1 秒内的时钟偏移必须被容忍");
        Assert(!GuardIndicatorHealthPolicy.IsHeartbeatFresh(status, BaseUtc.AddSeconds(-1).AddMilliseconds(-1)),
            "未来偏移超过 1 秒必须判为不可信");

        Assert(GuardIndicatorHealthPolicy.IsMonitorLoopFresh(status, BaseUtc.AddSeconds(5)), "主循环年龄等于 5 秒阈值仍应新鲜");
        Assert(!GuardIndicatorHealthPolicy.IsMonitorLoopFresh(status, BaseUtc.AddSeconds(5).AddMilliseconds(1)),
            "主循环年龄超过 5 秒即必须判定假活");
    }

    private static void H12_SnapshotReductionRules()
    {
        var accepted = HealthyStatus(sequence: 10);

        var next = HealthyStatus(sequence: 11);
        Assert(GuardIndicatorHealthPolicy.EvaluateSnapshot(accepted, 10, 4242, next) == GuardSnapshotDecision.Accept,
            "同进程且序号递增的新快照必须被接受");

        var duplicated = HealthyStatus(sequence: 10);
        Assert(GuardIndicatorHealthPolicy.EvaluateSnapshot(accepted, 10, 4242, duplicated) == GuardSnapshotDecision.RejectStaleSnapshot,
            "重复序号快照必须丢弃，防止旧状态覆盖新状态");

        var outOfOrder = HealthyStatus(sequence: 9);
        Assert(GuardIndicatorHealthPolicy.EvaluateSnapshot(accepted, 10, 4242, outOfOrder) == GuardSnapshotDecision.RejectStaleSnapshot,
            "乱序旧快照必须丢弃");

        var invalidPid = HealthyStatus(sequence: 12, processId: 0);
        Assert(GuardIndicatorHealthPolicy.EvaluateSnapshot(accepted, 10, 4242, invalidPid) == GuardSnapshotDecision.RejectInvalidProcessId,
            "无效 PID 快照必须丢弃");

        var newParent = HealthyStatus(sequence: 1, processId: 9001);
        Assert(GuardIndicatorHealthPolicy.EvaluateSnapshot(accepted, 10, 4242, newParent) == GuardSnapshotDecision.AcceptNewParent,
            "主进程重启后 PID 变化必须被识别为切换，序号从头开始也不得被误丢");

        var firstEver = HealthyStatus(sequence: 1);
        Assert(GuardIndicatorHealthPolicy.EvaluateSnapshot(null, 0, 4242, firstEver) == GuardSnapshotDecision.Accept,
            "首个快照不存在旧状态，必须接受");

        var shutdown = HealthyStatus(sequence: 12);
        shutdown.ExplicitShutdown = true;
        Assert(GuardIndicatorHealthPolicy.EvaluateSnapshot(accepted, 10, 4242, shutdown) == GuardSnapshotDecision.ExplicitShutdown,
            "显式退出必须走独立决策分支，绝不进入重启恢复流程");
        shutdown.ProcessId = 0;
        Assert(GuardIndicatorHealthPolicy.EvaluateSnapshot(accepted, 10, 4242, shutdown) == GuardSnapshotDecision.ExplicitShutdown,
            "显式退出优先级最高，即使快照其它字段异常也不得转为崩溃恢复");
    }
}
#endif