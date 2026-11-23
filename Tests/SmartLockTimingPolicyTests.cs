#if DEBUG
using System.Text;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 纯时间策略与状态转移内核单元测试（SmartLockTimingPolicy / SmartLockTimingConfig / SmartLockTimingTracker）：
/// 零 UI、零 Win32、零硬件依赖，全面验证硬不变量、平滑 ×1.5 退避曲线、参数关系校验、32 位 Tick 回绕及原子状态转移。
/// </summary>
internal static class SmartLockTimingPolicyTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("P01_配置值对象规范化与三套场景预设双向匹配", P01_ConfigNormalizationAndPresetMatching),
            ("P02_平滑退避曲线_多尺度×1.5步进单调收敛与上限封顶", P02_SmoothMultiplicativeBackoffCurves),
            ("P03_退避硬不变量_关闭退避_不缩短默认间隔_基础模式禁用_自定义触发次数", P03_BackoffHardInvariants),
            ("P04_警戒与信任窗单一真值判定_抗无穷与NaN防溢出", P04_AlertWindowEvaluationAndOverflowSafety),
            ("P05_跨参数关系校验器_四类联动提示与三套官方预设零警告", P05_RelationValidatorCoversAllNotices),
            ("P06_32位系统Tick49.7天回绕与时钟微倒退免疫", P06_TickWrapAroundAndJitterSafety),
            ("P07_毫秒级下次巡检ETA无抖动精度校验", P07_NextCheckEtaMillisecondPrecision),
            ("P08_TimingTracker原子状态转移与动态调整上限重排逻辑", P08_TimingTrackerAtomicTransitions)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"SmartLockTimingPolicy 纯策略内核单元测试报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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
        sb.AppendLine($"纯策略测试总计: {tests.Length} 项 | 通过: {passed} | 失败: {failed}");
        sb.AppendLine("============================================================");
        return (passed, failed, sb.ToString());
    }

    private static void P01_ConfigNormalizationAndPresetMatching()
    {
        // 极端值边界夹紧
        var low = new SmartLockTimingConfig(idleThresholdSeconds: -10, recheckIntervalSeconds: 0, maxRecheckBackoffSeconds: -5, inputAlertIdleSeconds: 1, backoffTriggerConfirmations: 0);
        Assert(low.IdleThresholdSeconds == SmartLockTimingConfig.MinIdleThresholdSeconds, "首检下界应为 10s");
        Assert(low.RecheckIntervalSeconds == SmartLockTimingConfig.MinRecheckIntervalSeconds, "复检下界应为 10s");
        Assert(low.MaxRecheckBackoffSeconds == SmartLockTimingConfig.DisabledBackoffCapSeconds, "负退避上限应归 0（关闭退避）");
        Assert(low.InputAlertIdleSeconds == SmartLockTimingConfig.MinInputAlertIdleSeconds, "警戒下界应为 5s");
        Assert(low.BackoffTriggerConfirmations == SmartLockTimingConfig.MinBackoffTriggerConfirmations, "触发次数下界应为 1");

        var tinyNonZeroCap = new SmartLockTimingConfig(60, 60, maxRecheckBackoffSeconds: 5, 20);
        Assert(tinyNonZeroCap.MaxRecheckBackoffSeconds == SmartLockTimingConfig.MinEnabledBackoffCapSeconds,
            "1~14s 的非零退避上限应夹紧至最小有效上限 15s");

        var high = new SmartLockTimingConfig(99999, 99999, 99999, 99999, 99);
        Assert(high.IdleThresholdSeconds == SmartLockTimingConfig.MaxIdleThresholdSeconds, "首检上界应为 7200s");
        Assert(high.RecheckIntervalSeconds == SmartLockTimingConfig.MaxRecheckIntervalSeconds, "复检上界应为 3600s");
        Assert(high.MaxRecheckBackoffSeconds == SmartLockTimingConfig.MaxAllowedBackoffCapSeconds, "退避上界应为 3600s");
        Assert(high.InputAlertIdleSeconds == SmartLockTimingConfig.MaxInputAlertIdleSeconds, "警戒上界应为 300s");
        Assert(high.BackoffTriggerConfirmations == SmartLockTimingConfig.MaxBackoffTriggerConfirmations, "触发次数上界应为 10");

        // 三套预设往返匹配 + 改任意一项自动落入 Custom
        foreach (var preset in new[] { SmartLockTimingPreset.OfficeBalanced, SmartLockTimingPreset.HighSecurity, SmartLockTimingPreset.MediaRelaxed })
        {
            var cfg = SmartLockTimingConfig.FromPreset(preset);
            Assert(cfg.MatchPreset() == preset, $"预设 {preset} 应精确匹配自身");
            Assert(cfg.WithIdleThreshold(cfg.IdleThresholdSeconds + 15).MatchPreset() == SmartLockTimingPreset.Custom, "修改首检后应切为 Custom");
            Assert(cfg.WithRecheckInterval(cfg.RecheckIntervalSeconds + 15).MatchPreset() == SmartLockTimingPreset.Custom, "修改复检后应切为 Custom");
            Assert(cfg.WithMaxRecheckBackoff(cfg.MaxRecheckBackoffSeconds + 30).MatchPreset() == SmartLockTimingPreset.Custom, "修改退避上限后应切为 Custom");
            Assert(cfg.WithInputAlertIdle(cfg.InputAlertIdleSeconds + 5).MatchPreset() == SmartLockTimingPreset.Custom, "修改警戒后应切为 Custom");
        }
    }

    private static void P02_SmoothMultiplicativeBackoffCurves()
    {
        static void AssertCurve(int baseSec, int capSec, int[] expectedSequence)
        {
            var cfg = new SmartLockTimingConfig(60, baseSec, capSec, 20, backoffTriggerConfirmations: 2);
            for (int i = 0; i < expectedSequence.Length; i++)
            {
                int actual = SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(cfg, isOwnerVerificationActive: true, consecutiveSoloConfirmations: i + 1);
                Assert(actual == expectedSequence[i],
                    $"曲线 base={baseSec}, cap={capSec} 第 {i + 1} 次独处确认期望 {expectedSequence[i]}s，实际 {actual}s");
            }
        }

        // 核心常用曲线
        AssertCurve(120, 240, [120, 180, 240, 240]);
        AssertCurve(60, 240, [60, 90, 135, 205, 240, 240]);
        AssertCurve(30, 120, [30, 45, 70, 105, 120, 120]);
        AssertCurve(120, 600, [120, 180, 270, 405, 600, 600]);
        AssertCurve(15, 240, [15, 25, 40, 60, 90, 135, 205, 240, 240]);

        // 非 5 倍自定义基值与窄区间严格单调性检验（最小非零退避上限为 15s）
        AssertCurve(11, 15, [11, 15, 15]);
        AssertCurve(14, 17, [14, 17, 17]);
        AssertCurve(10, 12, [10, 15, 15]); // cap=12 会被规范化夹紧到 MinEnabledBackoffCapSeconds=15s

        // 极限大跨度 (10s -> 3600s) 必须在 <= 20 步内严格单调并收敛至 3600s
        var extreme = new SmartLockTimingConfig(60, 10, 3600, 20, backoffTriggerConfirmations: 2);
        int prev = 10;
        bool reachedCap = false;
        for (int confirm = 2; confirm <= 25; confirm++)
        {
            int val = SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(extreme, true, confirm);
            Assert(val >= prev && val <= 3600, $"极限曲线第 {confirm} 次不得回退或超限: prev={prev}, val={val}");
            if (prev < 3600)
            {
                Assert(val > prev, $"未达上限前每步必须严格递增: confirm={confirm}, prev={prev}, val={val}");
            }
            if (val == 3600)
            {
                reachedCap = true;
                break;
            }
            prev = val;
        }
        Assert(reachedCap, "10s -> 3600s 平滑乘性退避必须在有限步内到达上限");
    }

    private static void P03_BackoffHardInvariants()
    {
        // 1. 显式关闭退避 (cap = 0)
        var disabled = new SmartLockTimingConfig(60, 60, maxRecheckBackoffSeconds: 0, 20);
        Assert(!disabled.IsBackoffConfiguredActive, "cap=0 时退避不应生效");
        Assert(SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(disabled, true, 10) == 60, "cap=0 时始终返回默认 60s");

        // 2. cap <= base 绝不反向缩短默认间隔
        var capBelowBase = new SmartLockTimingConfig(60, 300, maxRecheckBackoffSeconds: 180, 20);
        Assert(!capBelowBase.IsBackoffConfiguredActive, "cap <= base 时退避不应生效");
        Assert(SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(capBelowBase, true, 5) == 300, "cap < base 时绝不能压缩默认 300s");

        // 3. 基础模式禁用退避
        var normal = SmartLockTimingConfig.FromPreset(SmartLockTimingPreset.OfficeBalanced);
        Assert(SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(normal, isOwnerVerificationActive: false, consecutiveSoloConfirmations: 8) == 60,
            "非认主基础模式必须固定返回默认复检间隔");

        // 4. 自定义触发次数 (例如第 3 次确认后才启动退避)
        var trigger3 = normal.WithBackoffTriggerConfirmations(3);
        Assert(SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(trigger3, true, 1) == 60, "trigger=3 第 1 次应保持 60s");
        Assert(SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(trigger3, true, 2) == 60, "trigger=3 第 2 次应保持 60s");
        Assert(SmartLockTimingPolicy.ComputeBackedOffRecheckSeconds(trigger3, true, 3) == 90, "trigger=3 第 3 次应步进至 90s");
    }

    private static void P04_AlertWindowEvaluationAndOverflowSafety()
    {
        var cfg = SmartLockTimingConfig.FromPreset(SmartLockTimingPreset.OfficeBalanced); // alert=20s

        // 活跃未满 20s，且从未摄像头认主 (since = +Infinity) -> effective = 10s, 余 10s 警戒（绝不溢出成 1s！）
        var e1 = SmartLockTimingPolicy.EvaluateAlertWindow(cfg, true, true, idleSeconds: 10, secondsSinceLastOwnerVerified: double.PositiveInfinity);
        Assert(!e1.IsAlertArmed && !e1.IsInPostCameraVerifyTrustWindow && e1.SecondsUntilAlert == 10,
            $"since=+Inf 且 idle=10s 时剩余警戒应为 10s，实际 {e1.SecondsUntilAlert}s");

        // NaN 容错
        var eNan = SmartLockTimingPolicy.EvaluateAlertWindow(cfg, true, true, idleSeconds: 12, secondsSinceLastOwnerVerified: double.NaN);
        Assert(!eNan.IsAlertArmed && eNan.SecondsUntilAlert == 8, $"since=NaN 且 idle=12s 时剩余警戒应为 8s，实际 {eNan.SecondsUntilAlert}s");

        // 刚独处认主 5s，尽管总空闲 180s -> 处于 20s 信任窗，余 15s 重入警戒
        var eTrust = SmartLockTimingPolicy.EvaluateAlertWindow(cfg, true, true, idleSeconds: 180, secondsSinceLastOwnerVerified: 5.0);
        Assert(!eTrust.IsAlertArmed && eTrust.IsInPostCameraVerifyTrustWindow && eTrust.SecondsUntilAlert == 15,
            $"刚认主 5s 时应处于信任窗且余 15s，实际 armed={eTrust.IsAlertArmed}, trust={eTrust.IsInPostCameraVerifyTrustWindow}, sec={eTrust.SecondsUntilAlert}");

        // 距认主满 20s 且总空闲满 20s -> 警戒武装（不受退避 240s 影响）
        var eArmed = SmartLockTimingPolicy.EvaluateAlertWindow(cfg, true, true, idleSeconds: 240, secondsSinceLastOwnerVerified: 20.0);
        Assert(eArmed.IsAlertArmed && !eArmed.IsInPostCameraVerifyTrustWindow && eArmed.SecondsUntilAlert == 0,
            "距认主与空闲均满 20s 时必须武装警戒");

        // 关闭动键鼠验主或非认主模式 -> 永远不武装
        var eOff = SmartLockTimingPolicy.EvaluateAlertWindow(cfg, true, verifyOnInputAfterIdle: false, idleSeconds: 500, secondsSinceLastOwnerVerified: double.PositiveInfinity);
        Assert(!eOff.IsWakeVerifyEnabled && !eOff.IsAlertArmed && eOff.SecondsUntilAlert == 0, "关闭动键鼠验主时不应武装警戒");
    }

    private static void P05_RelationValidatorCoversAllNotices()
    {
        // 三套官方预设在认主模式下均应零警告零异常
        foreach (var preset in new[] { SmartLockTimingPreset.OfficeBalanced, SmartLockTimingPreset.HighSecurity, SmartLockTimingPreset.MediaRelaxed })
        {
            var cfg = SmartLockTimingConfig.FromPreset(preset);
            var notices = SmartLockTimingPolicy.ValidateRelations(cfg, ownerVerifyEnabled: true, verifyOnInputAfterIdle: true);
            Assert(notices.Count == 0, $"官方预设 {preset} 不应产生任何冲突提醒，实际 {notices.Count} 条");
        }

        // 1. 警戒 >= 首检
        var c1 = new SmartLockTimingConfig(idleThresholdSeconds: 30, recheckIntervalSeconds: 60, maxRecheckBackoffSeconds: 240, inputAlertIdleSeconds: 30);
        var n1 = SmartLockTimingPolicy.ValidateRelations(c1, true, true);
        Assert(n1.Any(x => x.Code == SmartLockTimingNoticeCode.AlertNotShorterThanIdle && x.Severity == SmartLockTimingNoticeSeverity.Warning),
            "警戒>=首检应产出 Warning");

        // 2. 退避显式关闭 (0s)
        var c2 = new SmartLockTimingConfig(60, 60, maxRecheckBackoffSeconds: 0, 20);
        var n2 = SmartLockTimingPolicy.ValidateRelations(c2, true, true);
        Assert(n2.Any(x => x.Code == SmartLockTimingNoticeCode.BackoffDisabledByUser && x.Severity == SmartLockTimingNoticeSeverity.Info),
            "cap=0 应产出 BackoffDisabledByUser Info");

        // 3. 退避上限 <= 默认复检
        var c3 = new SmartLockTimingConfig(60, 180, maxRecheckBackoffSeconds: 120, 20);
        var n3 = SmartLockTimingPolicy.ValidateRelations(c3, true, true);
        Assert(n3.Any(x => x.Code == SmartLockTimingNoticeCode.BackoffCapNotGreaterThanRecheck && x.Severity == SmartLockTimingNoticeSeverity.Warning),
            "cap<=base 应产出 Warning");

        // 4. 默认首检 > 最大退避上限
        var c4 = new SmartLockTimingConfig(600, 120, maxRecheckBackoffSeconds: 240, 20);
        var n4 = SmartLockTimingPolicy.ValidateRelations(c4, true, true);
        Assert(n4.Any(x => x.Code == SmartLockTimingNoticeCode.IdleLongerThanMaxBackoff && x.Severity == SmartLockTimingNoticeSeverity.Info),
            "首检>最大退避上限应产出 Info 说明");

        // 基础模式关闭认主时不应产生认主专属校验提示
        var nBasic = SmartLockTimingPolicy.ValidateRelations(c1, ownerVerifyEnabled: false, verifyOnInputAfterIdle: true);
        Assert(nBasic.Count == 0, "未开启认主模式时不应产生认主参数冲突提示");
    }

    private static void P06_TickWrapAroundAndJitterSafety()
    {
        uint startNearWrap = 0xFFFFF000u; // 距回绕 4096ms
        uint curAfterWrap = 0x00001000u;  // 回绕后 4096ms -> 总计 8192ms
        uint elapsedMs = SmartLockTimingPolicy.ComputeSafeElapsedMilliseconds(curAfterWrap, startNearWrap);
        Assert(elapsedMs == 8192u, $"32 位 Tick 回绕差值期望 8192ms，实际 {elapsedMs}ms");
        Assert(SmartLockTimingPolicy.ComputeSafeElapsedSeconds(curAfterWrap, startNearWrap) == 8u, "回绕秒数应为 8s");

        // 轻微时钟回退保护（start 比 cur 大 200ms -> 应归 0 而不是 49.7 天）
        uint jitterMs = SmartLockTimingPolicy.ComputeSafeElapsedMilliseconds(10_000u, 10_200u);
        Assert(jitterMs == 0u, $"轻微回退应钳制为 0ms，实际 {jitterMs}ms");
    }

    private static void P07_NextCheckEtaMillisecondPrecision()
    {
        var baseUtc = new DateTime(2026, 11, 23, 14, 0, 0, DateTimeKind.Utc);
        var eta1 = SmartLockTimingPolicy.ComputeNextCheckEta(60, effectiveIdleMilliseconds: 10_250, nowUtc: baseUtc.AddMilliseconds(10_250), isScheduleActive: true);
        var eta2 = SmartLockTimingPolicy.ComputeNextCheckEta(60, effectiveIdleMilliseconds: 10_750, nowUtc: baseUtc.AddMilliseconds(10_750), isScheduleActive: true);

        Assert(eta1.RemainingSeconds == 50 && eta2.RemainingSeconds == 50, "剩余秒数应一致为 50s");
        Assert(eta1.EstimatedNextUtc == baseUtc.AddSeconds(60) && eta2.EstimatedNextUtc == baseUtc.AddSeconds(60),
            "毫秒级预计触发时刻在同一空闲周期内应完全稳定无 ±1s 抖动");

        var paused = SmartLockTimingPolicy.ComputeNextCheckEta(60, effectiveIdleMilliseconds: 10_000, nowUtc: baseUtc, isScheduleActive: false);
        Assert(paused.EstimatedNextUtc == null, "暂停态不应返回预计时刻");
    }

    private static void P08_TimingTrackerAtomicTransitions()
    {
        var tracker = new SmartLockTimingTracker();
        var now = new DateTime(2026, 11, 23, 14, 0, 0, DateTimeKind.Utc);
        var cfg = new SmartLockTimingConfig(60, 60, maxRecheckBackoffSeconds: 240, 20);
        tracker.ResetAll(cfg, currentTick: 1000, latestInputTick: 1000);

        // 1. 第 1 次独处 -> 60s，第 2 次独处 -> 90s，第 3 次独处 -> 135s
        var r1 = tracker.OnSoloOwnerPresenceConfirmed(now.AddSeconds(60), currentIdleSeconds: 60, isOwnerVerificationActive: true);
        Assert(r1.EffectiveIntervalSeconds == 60 && !r1.IsBackoffActive && tracker.NextCameraCheckAtIdleSeconds == 120, "第 1 次独处应排 120s");

        var r2 = tracker.OnSoloOwnerPresenceConfirmed(now.AddSeconds(120), currentIdleSeconds: 120, isOwnerVerificationActive: true);
        Assert(r2.EffectiveIntervalSeconds == 90 && r2.IsBackoffActive && r2.NextStepIntervalSeconds == 135 && tracker.NextCameraCheckAtIdleSeconds == 210,
            "第 2 次独处应退避至 90s 并预告下步 135s");

        // 2. 在岗保持中拉高上限 (240 -> 600)：当前有效 90s 未变，不应无故推迟既有 210s 的下次复检点
        tracker.ApplyConfig(cfg.WithMaxRecheckBackoff(600), 130_000, 1000, currentIdleSeconds: 130, isOwnerVerificationActive: true, resetBaseline: false);
        Assert(tracker.NextCameraCheckAtIdleSeconds == 210, "提高上限未改变当前有效间隔时不应扰动当前待复检时刻");

        // 3. 在岗保持中关闭退避 (cap = 0)：有效间隔立刻回落 60s 并按当前空闲 130s 重排至 190s
        tracker.ApplyConfig(cfg.WithMaxRecheckBackoff(0), 130_000, 1000, currentIdleSeconds: 130, isOwnerVerificationActive: true, resetBaseline: false);
        Assert(tracker.CurrentEffectiveRecheckIntervalSeconds == 60 && tracker.NextCameraCheckAtIdleSeconds == 190,
            $"关闭退避后应立即回落 60s 并重排至 190s，实际 eff={tracker.CurrentEffectiveRecheckIntervalSeconds}, next={tracker.NextCameraCheckAtIdleSeconds}");

        // 4. 多脸暂停退避并清空信任时间戳
        tracker.OnMultiFaceOwnerPresenceConfirmed(currentIdleSeconds: 190);
        Assert(tracker.LastPresenceHadMultiNearFaces && tracker.LastOwnerVerifiedUtc == DateTime.MinValue && tracker.ConsecutiveSoloOwnerConfirmations == 0,
            "多脸转移必须原子清空信任窗与连击并标记多脸");

        // 5. 合法新输入提交 -> 归零回 IdleWaiting
        var (idleAfterInput, wasHolding) = tracker.CommitUserInput(inputTick: 200_000, currentTick: 200_000, isOwnerVerificationActive: true);
        Assert(idleAfterInput == 0 && wasHolding && tracker.Phase == SmartLockMonitorPhase.IdleWaiting && !tracker.LastPresenceHadMultiNearFaces,
            "合法新输入提交后必须原子切回 IdleWaiting 并清除多脸标记");
    }
}
#endif
