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
            ("H12_快照缩减_显式退出_无效PID_乱序旧快照_主进程切换", H12_SnapshotReductionRules),
            ("H13_暂停倒计时环比例_满环半环归零与异常钳制", H13_PauseCountdownProgressRing),
            ("H14_视觉语义映射_7状态颜色符号外环与微胶囊触发策略", H14_VisualPolicyAndCapsuleToast),
            ("H15_静默复核盾牌翻转策略_仅Guarding且AttentionVerifying生效且不改绿不弹微胶囊", H15_ShieldFlipPolicyOnlyActiveInGuardingWithAttentionVerifying)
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

    private static void H13_PauseCountdownProgressRing()
    {
        DateTime start = BaseUtc;
        DateTime until = BaseUtc.AddMinutes(20);
        Assert(GuardIndicatorHealthPolicy.ComputePauseProgress(start, until, start) == 1,
            "刚暂停时倒计时环必须为满环");
        double half = GuardIndicatorHealthPolicy.ComputePauseProgress(start, until, BaseUtc.AddMinutes(10));
        Assert(Math.Abs(half - 0.5) < 0.000001, "暂停时间过半时倒计时环必须剩余半环");
        Assert(GuardIndicatorHealthPolicy.ComputePauseProgress(start, until, until) == 0,
            "到期时刻倒计时环必须精确归零");
        Assert(GuardIndicatorHealthPolicy.ComputePauseProgress(start, until, until.AddMinutes(1)) == 0,
            "到期后倒计时环必须保持归零，绝不出现负比例");
        Assert(GuardIndicatorHealthPolicy.ComputePauseProgress(start, until, start.AddSeconds(-5)) == 1,
            "当前时间早于暂停起点时必须钳制为满环");
        Assert(GuardIndicatorHealthPolicy.ComputePauseProgress(until, until, start) == 1,
            "起点不早于截止属于异常数据，未到期时按满环处理且不得除零");
        Assert(GuardIndicatorHealthPolicy.ComputePauseProgress(until, until, until) == 0,
            "起点异常且已到期仍必须归零");

        double localHalf = GuardIndicatorHealthPolicy.ComputePauseProgress(
            start.ToLocalTime(),
            until.ToLocalTime(),
            BaseUtc.AddMinutes(10).ToLocalTime());
        Assert(Math.Abs(localHalf - 0.5) < 0.000001, "本地时间 Kind 必须先归一化为 UTC 再计算比例");
    }

    private static void H14_VisualPolicyAndCapsuleToast()
    {
        var guarding = GuardIndicatorVisualPolicy.GetVisualSpec(SmartLockGuardVisualState.Guarding);
        Assert(guarding.Glyph == GuardShieldGlyph.Checkmark && guarding.RingMode == GuardRingAnimationMode.Static,
            "守护中必须显示对勾符号与静态外环");
        Assert(guarding.ShieldFillHex.Contains("22C55E", StringComparison.OrdinalIgnoreCase),
            "守护中盾牌必须为绿色语义");

        var paused = GuardIndicatorVisualPolicy.GetVisualSpec(SmartLockGuardVisualState.Paused);
        Assert(paused.Glyph == GuardShieldGlyph.Pause && paused.RingMode == GuardRingAnimationMode.PauseCountdown,
            "暂停中必须显示暂停符号与倒计时外环");
        Assert(paused.ShieldFillHex.Contains("F59E0B", StringComparison.OrdinalIgnoreCase),
            "暂停中盾牌必须为黄色语义");

        var degraded = GuardIndicatorVisualPolicy.GetVisualSpec(SmartLockGuardVisualState.Degraded);
        Assert(degraded.Glyph == GuardShieldGlyph.Exclamation && degraded.RingMode == GuardRingAnimationMode.Static,
            "保护退化必须显示感叹号符号与静态外环");

        var failed = GuardIndicatorVisualPolicy.GetVisualSpec(SmartLockGuardVisualState.Failed);
        Assert(failed.Glyph == GuardShieldGlyph.Exclamation && failed.RingMode == GuardRingAnimationMode.BreathingAlert,
            "保护失效必须显示感叹号符号与呼吸警报外环");
        Assert(failed.ShieldFillHex.Contains("EF4444", StringComparison.OrdinalIgnoreCase),
            "保护失效盾牌必须为红色语义");

        var starting = GuardIndicatorVisualPolicy.GetVisualSpec(SmartLockGuardVisualState.Starting);
        var recovering = GuardIndicatorVisualPolicy.GetVisualSpec(SmartLockGuardVisualState.Recovering);
        Assert(starting.RingMode == GuardRingAnimationMode.Spinning && recovering.RingMode == GuardRingAnimationMode.Spinning,
            "启动自检与恢复中必须使用旋转外环而非红色告警");
        Assert(!starting.ShieldFillHex.Contains("EF4444", StringComparison.OrdinalIgnoreCase),
            "启动自检中不得误报红色");

        var unknown = GuardIndicatorVisualPolicy.GetVisualSpec(SmartLockGuardVisualState.Unknown);
        Assert(unknown.Glyph == GuardShieldGlyph.Question && unknown.RingMode == GuardRingAnimationMode.Static,
            "未知状态必须显示问号符号");

        // 微胶囊文案验证
        Assert(GuardIndicatorVisualPolicy.BuildCapsuleText(SmartLockGuardVisualState.Guarding, null, BaseUtc) == "隐私守护中",
            "守护中微胶囊文案不符");
        Assert(GuardIndicatorVisualPolicy.BuildCapsuleText(SmartLockGuardVisualState.Failed, null, BaseUtc).Contains("点此重启"),
            "保护失效微胶囊文案必须提示可点击重启");
        var pausedStatus = HealthyStatus(SmartLockProtectionState.Paused);
        pausedStatus.PauseUntilUtc = BaseUtc.AddMinutes(15).AddSeconds(30);
        Assert(GuardIndicatorVisualPolicy.BuildCapsuleText(SmartLockGuardVisualState.Paused, pausedStatus, BaseUtc) == "已暂停 15:30",
            "暂停中 1 小时内微胶囊文案应显示 MM:SS");
        pausedStatus.PauseUntilUtc = BaseUtc.AddHours(2).AddMinutes(5);
        Assert(GuardIndicatorVisualPolicy.BuildCapsuleText(SmartLockGuardVisualState.Paused, pausedStatus, BaseUtc) == "已暂停 2小时05分",
            "暂停中超过 1 小时微胶囊文案应显示小时与分钟");

        // 微胶囊触发策略验证
        Assert(!GuardIndicatorVisualPolicy.ShouldTriggerCapsuleToast(false, SmartLockGuardVisualState.Starting, SmartLockGuardVisualState.Starting, null, null),
            "首次启动处于 Starting 应保持静默，避免闪烁打扰");
        Assert(GuardIndicatorVisualPolicy.ShouldTriggerCapsuleToast(true, SmartLockGuardVisualState.Starting, SmartLockGuardVisualState.Guarding, null, null),
            "从 Starting 进入 Guarding 必须展开微胶囊提示");
        Assert(!GuardIndicatorVisualPolicy.ShouldTriggerCapsuleToast(true, SmartLockGuardVisualState.Guarding, SmartLockGuardVisualState.Guarding, null, null),
            "同状态周期刷新绝不能重复展开微胶囊");
        Assert(!GuardIndicatorVisualPolicy.ShouldTriggerCapsuleToast(true, SmartLockGuardVisualState.Paused, SmartLockGuardVisualState.Paused, BaseUtc.AddMinutes(10), BaseUtc.AddMinutes(10)),
            "暂停倒计时正常心跳刷新不得重复触发微胶囊");
        Assert(GuardIndicatorVisualPolicy.ShouldTriggerCapsuleToast(true, SmartLockGuardVisualState.Paused, SmartLockGuardVisualState.Paused, BaseUtc.AddMinutes(10), BaseUtc.AddMinutes(30)),
            "用户修改暂停时长时应重新触发微胶囊提示");
        Assert(GuardIndicatorVisualPolicy.GetCapsuleDuration(SmartLockGuardVisualState.Failed) > GuardIndicatorVisualPolicy.GetCapsuleDuration(SmartLockGuardVisualState.Guarding),
            "保护失效提示停留时长应长于常规状态");
    }

    private static void H15_ShieldFlipPolicyOnlyActiveInGuardingWithAttentionVerifying()
    {
        var attentionStatus = HealthyStatus(SmartLockProtectionState.Guarding);
        attentionStatus.IsAttentionVerifying = true;

        var normalStatus = HealthyStatus(SmartLockProtectionState.Guarding);
        normalStatus.IsAttentionVerifying = false;

        Assert(GuardIndicatorVisualPolicy.ShouldAnimateShieldFlip(SmartLockGuardVisualState.Guarding, attentionStatus),
            "仅 Guarding 且 IsAttentionVerifying=true 时必须启用盾牌翻转动画");
        Assert(!GuardIndicatorVisualPolicy.ShouldAnimateShieldFlip(SmartLockGuardVisualState.Guarding, normalStatus),
            "IsAttentionVerifying=false 时绝不翻转盾牌");
        Assert(!GuardIndicatorVisualPolicy.ShouldAnimateShieldFlip(SmartLockGuardVisualState.Guarding, null),
            "空状态快照绝不翻转盾牌");

        SmartLockGuardVisualState[] nonGuardingStates =
        [
            SmartLockGuardVisualState.Starting,
            SmartLockGuardVisualState.Paused,
            SmartLockGuardVisualState.Recovering,
            SmartLockGuardVisualState.Degraded,
            SmartLockGuardVisualState.Failed,
            SmartLockGuardVisualState.Unknown
        ];
        foreach (var state in nonGuardingStates)
        {
            Assert(!GuardIndicatorVisualPolicy.ShouldAnimateShieldFlip(state, attentionStatus),
                $"非 Guarding 状态 ({state}) 即使携带 IsAttentionVerifying=true 也绝不得启用翻转动画");
        }

        // 严禁改变 Guarding 的绿色视觉语义或触发微胶囊
        var guardingSpec = GuardIndicatorVisualPolicy.GetVisualSpec(SmartLockGuardVisualState.Guarding);
        Assert(guardingSpec.ShieldFillHex.Contains("22C55E", StringComparison.OrdinalIgnoreCase) &&
               guardingSpec.Glyph == GuardShieldGlyph.Checkmark,
            "静默复核提示不得改变 Guarding 的绿色盾牌与对勾视觉语义");
        Assert(!GuardIndicatorVisualPolicy.ShouldTriggerCapsuleToast(
                hasPreviousState: true,
                previousState: SmartLockGuardVisualState.Guarding,
                currentState: SmartLockGuardVisualState.Guarding,
                previousPauseUntilUtc: null,
                currentPauseUntilUtc: null),
            "Guarding 期间开启/关闭盾牌翻转不得触发微胶囊弹窗");
    }
}
#endif