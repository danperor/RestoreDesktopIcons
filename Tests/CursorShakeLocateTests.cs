#if DEBUG
using System.Runtime.Versioning;
using System.Text;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 晃动鼠标放大定位光标（Shake-to-Locate Cursor）单元测试：
/// 覆盖纯晃动算法、三档单调区分度、保活/缩回/冷却、点击快收、混合 DPI Hotspot 对齐及绝对坐标过滤。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
internal static class CursorShakeLocateTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void AssertNear(double actual, double expected, string message, double eps = 0.001)
    {
        if (Math.Abs(actual - expected) > eps)
            throw new InvalidOperationException($"{message} (expected={expected:F4}, actual={actual:F4})");
    }

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("C01_单向高速跨屏甩动绝不误触发", C01_HighSpeedUnidirectionalFlingNeverTriggers),
            ("C02_微小手抖多次反转绝不误触发", C02_MicroJitterNeverTriggers),
            ("C03_标准左右与上下及斜向快速晃动精准触发", C03_HorizontalVerticalAndDiagonalShakesTrigger),
            ("C04_三档灵敏度参数严格单调且具清晰区分度", C04_SensitivityTiersAreMonotonicAndDistinct),
            ("C05_持续晃动保活续期_停晃平滑缩回隐藏并进入冷却", C05_KeepAliveSmoothShrinkAndCooldown),
            ("C06_放大与保持期间点击鼠标立即快收且无跳变不卡死", C06_ClickTriggersFastShrinkWithoutJumpOrStuck),
            ("C07_混合DPI与负坐标副屏Hotspot对齐物理坐标精确性", C07_MixedDpiHotspotAlignmentMath),
            ("C08_绝对坐标输入标记安全过滤且不触发晃动", C08_AbsoluteCoordinateFramesFilteredSafely),
            ("C09_最大化普通窗口不被误判全屏_真无边框全屏准确拦截", C09_MaximizedStandardWindowNotFullscreenAndTrueFullscreenBlocked),
            ("C10_缩回期与点击快收后轻微移动绝不二次反弹", C10_NoStaleReTriggerDuringShrinkOrAfterClickShrink),
            ("C11_缩回中途重新晃动反向弹起透明度连续无归零闪烁", C11_ReBounceDuringShrinkPreservesSmoothOpacityAndScale),
            ("C12_拖拽丢弃样本防止松手误触发且不破坏冷却期", C12_DiscardSamplesPreventsDragReleaseFalseTriggerAndKeepsCooldown),
            ("C13_高敏副轴弧度微抖绝不顶掉已达标主轴", T_MinorAxisWobbleNeverHijacksPassingPrimaryAxis),
            ("C14_高敏正常平移加微调与停顿办公操作绝不误触", T_HighSensitivityRejectsGlidePlusJitterAndPausedWork),
            ("C15_低敏自然人手节奏大幅晃动稳定触发且拒绝轻晃", T_LowSensitivityTriggersAtNaturalHumanPace),
            ("C16_画圈与斜向轻晃精准触发", T_CircularAndDiagonalShakesTriggerSmoothly),
            ("C17_高频8000Hz采样4ms合桶控长且检出一致", T_HighPollingRateCoalescingCapsBucketsAndDetects),
            ("C18_4ms合桶不跨反向折返抵消波峰", C18_CoalescingNeverCancelsOppositeReversalPeaks),
            ("C19_真实连续正弦波人手自然节奏115ms每段稳定触发", C19_ContinuousSinusoidalHumanPaceTriggersReliably),
            ("C20_晃动前慢速寻标平移绝不稀释后续晃动速度", C20_PreShakeSlowGlideNeverDilutesBurstSpeed),
            ("C21_在线DPI增益校准器_低高DPI自适应_顶边与瞬移免疫", C21_DeltaCalibratorAdaptsDpiAndIgnoresEdgeAndWarp),
            ("C22_多屏全屏避让仅拦截光标所在同屏_跨屏不误杀", C22_MultiMonitorFullscreenOnlyBlocksCursorMonitor),
            ("C23_连续能量比例放大与解析临界阻尼弹簧平滑追随", C23_ProportionalEnergyScaleAndCriticallyDampedSpring),
            ("C24_平稳瞄准判定与NotifyCalmMotion提前让路_晃动波峰绝不误缩", C24_CalmAimingShortensHoldWithoutInterruptingShake),
            ("C25_瞬时光标隐藏回滚消费标记_下帧恢复立即可触发", C25_RollbackLastConsumeAllowsImmediateTriggerAfterTransientHide),
            ("C26_常规缩回尾段点击快收缩放连续且透明度不闪回1", C26_ClickUpgradeDuringShrinkPreservesScaleAndOpacity),
            ("C27_平稳瞄准拒绝短时高速起滑误判", C27_CalmAimingRejectsShortFastFlick),
            ("C28_高频4000Hz伴随副轴微颤仍稳定合桶检出", C28_HighPollingWithOrthogonalJitterKeepsBucketsBounded),
            ("C29_冷起会话首帧重锚不跳过生长动画_反弹不重置", C29_AnchorSessionStartPreventsPopInWithoutBreakingReBounce),
            ("C30_在线增益校准器忽略慢速EPP办公移动_增益不塌陷", C30_DeltaCalibratorIgnoresSlowEppAiming),
            ("C31_在线增益校准器忽略贴边半截断高速移动_增益不受污染", C31_DeltaCalibratorIgnoresPartialMonitorEdgeClip),
            ("C32_在线增益校准器按混合DPI分桶隔离_切屏互不串扰且瞬间还原", C32_DeltaCalibratorSeparatesMixedDpiMonitorGains),
            ("C33_桌面自然轻晃125Hz连续正弦稳定触发标准档且拦截更慢晃动", C33_NaturalGentleDesktopContinuousShakeTriggersNormal),
            ("C34_在线增益校准器忽略高CPI鼠标桌面中慢速浏览_增益不被拉塌", C34_DeltaCalibratorIgnoresMediumHighCpiDesktopBrowse),
            ("C35_全屏避让排除Win11壳层浮窗与非最大化带标题栏窗口_保留真UWP全屏拦截", C35_FullscreenAvoidanceExcludesShellHostsAndNonMaximizedCaptionWindow),
            ("C36_晃前短暂停顿与微颤不稀释firstPeakMs爆发速度且仍拦截慢速晃动", C36_PreShakeShortPauseDoesNotDiluteFirstPeakSpeed),
            ("C37_低噪音准触发诊断峰值追踪_过滤日常轻移与成功中途噪音并捕获按键清样", C37_NearMissDiagnosticsTracksPeakAndSuppressesMidShakeNoise),
            ("C38_标准档高能量2来回快晃首晃即出_日常3折返与2折返强防误触及低噪过滤", C38_HighEnergyTwoRoundTripShakeTriggersNormalWithoutFalseOfficeTriggers),
            ("C39_正常缩回衔接连续4次同节奏晃动全触发绝不奇偶交替漏触发", C39_ConsecutiveShakesAcrossNormalShrinkNeverAlternateFail)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"CursorShakeLocate 晃动放大定位光标单元测试报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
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
        sb.AppendLine($"晃动定位光标测试总计: {tests.Length} 项 | 通过: {passed} | 失败: {failed}");
        sb.AppendLine("============================================================");
        return (passed, failed, sb.ToString());
    }

    private static bool FeedStrokes(
        CursorShakeDetector detector,
        long startMs,
        int stepMs,
        IReadOnlyList<(int Dx, int Dy)> strokes)
    {
        bool triggered = false;
        long t = startMs;
        foreach (var (dx, dy) in strokes)
        {
            if (detector.RecordMove(t, dx, dy, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
            {
                triggered = true;
            }
            t += stepMs;
        }
        return triggered;
    }

    private static void C01_HighSpeedUnidirectionalFlingNeverTriggers()
    {
        foreach (var sens in new[] { CursorShakeSensitivity.Low, CursorShakeSensitivity.Normal, CursorShakeSensitivity.High })
        {
            var detector = new CursorShakeDetector(sens);
            // 250ms 内持续向右高速跨屏甩动 2000px（20 帧 × 100px）
            long t = 1000;
            for (int i = 0; i < 20; i++)
            {
                var evt = detector.RecordMove(t, 100, 0, isCurrentlyActive: false);
                Assert(evt == CursorShakeEvent.None, $"[{sens}] 纯直线高速右甩第 {i} 帧不应触发");
                t += 12;
            }

            // 带 2px 传感器噪点的单向高速斜甩也不得误触发
            detector.Reset();
            t = 2000;
            for (int i = 0; i < 25; i++)
            {
                int noise = (i % 2 == 0) ? 2 : -2;
                var evt = detector.RecordMove(t, 90, noise, isCurrentlyActive: false);
                Assert(evt == CursorShakeEvent.None, $"[{sens}] 带微噪单向甩动第 {i} 帧不应触发");
                t += 10;
            }

            // 大幅甩动后夹杂小幅反回弹（小于 MinSegmentDistance）仍不得误触发
            detector.Reset();
            t = 3000;
            for (int i = 0; i < 12; i++)
            {
                Assert(detector.RecordMove(t, 200, 0, false) == CursorShakeEvent.None, $"[{sens}] 前向段不应触发");
                t += 15;
                Assert(detector.RecordMove(t, -10, 0, false) == CursorShakeEvent.None, $"[{sens}] 微弱回弹不应触发");
                t += 15;
            }
        }
    }

    private static void C02_MicroJitterNeverTriggers()
    {
        foreach (var sens in new[] { CursorShakeSensitivity.Low, CursorShakeSensitivity.Normal, CursorShakeSensitivity.High })
        {
            var detector = new CursorShakeDetector(sens);
            int jitterAmp = detector.Parameters.MinSegmentDistance - 2; // 严格小于当前档位最小折返行程
            long t = 1000;

            for (int i = 0; i < 20; i++)
            {
                int dx = (i % 2 == 0) ? jitterAmp : -jitterAmp;
                int dy = (i % 2 == 0) ? -jitterAmp / 2 : jitterAmp / 2;
                var evt = detector.RecordMove(t, dx, dy, isCurrentlyActive: false);
                Assert(evt == CursorShakeEvent.None, $"[{sens}] 单段 {jitterAmp}px 手部微抖不应触发");
                t += 18;
            }
        }
    }

    private static void C03_HorizontalVerticalAndDiagonalShakesTrigger()
    {
        // 标准水平晃动：5 段 × 100px = 4 次折返、500px 行程
        var horizDetector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool horiz = FeedStrokes(horizDetector, 1000, 60,
        [
            (100, 0), (-100, 0), (100, 0), (-100, 0), (100, 0)
        ]);
        Assert(horiz, "标准水平快速晃动应精准触发");

        // 标准垂直晃动：拆分成多帧 1000Hz 级别小包模拟真实鼠标采样
        var vertDetector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool vertTriggered = false;
        long t = 1000;
        for (int seg = 0; seg < 5; seg++)
        {
            int dir = (seg % 2 == 0) ? 1 : -1;
            for (int sub = 0; sub < 5; sub++)
            {
                if (vertDetector.RecordMove(t, 0, dir * 20, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
                {
                    vertTriggered = true;
                }
                t += 10;
            }
        }
        Assert(vertTriggered, "标准垂直快速晃动（多帧细分采样）应精准触发");

        // 斜向晃动
        var diagDetector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool diag = FeedStrokes(diagDetector, 1000, 65,
        [
            (100, 100), (-100, -100), (100, 100), (-100, -100), (100, 100)
        ]);
        Assert(diag, "标准斜向快速晃动应精准触发");
    }

    private static void C04_SensitivityTiersAreMonotonicAndDistinct()
    {
        var high = CursorShakeParameters.ForSensitivity(CursorShakeSensitivity.High);
        var normal = CursorShakeParameters.ForSensitivity(CursorShakeSensitivity.Normal);
        var low = CursorShakeParameters.ForSensitivity(CursorShakeSensitivity.Low);

        Assert(high.RequiredReversals < normal.RequiredReversals && normal.RequiredReversals < low.RequiredReversals,
            "折返次数阈值应满足 High < Normal < Low");
        Assert(high.WindowMs < normal.WindowMs && normal.WindowMs < low.WindowMs,
            "时间窗应随所需折返段数按人体工学节奏匹配满足 High < Normal < Low");
        Assert(high.MinSegmentDistance < normal.MinSegmentDistance && normal.MinSegmentDistance < low.MinSegmentDistance,
            "单段最小位移应满足 High < Normal < Low");
        Assert(high.MinOscillationDistance < normal.MinOscillationDistance && normal.MinOscillationDistance < low.MinOscillationDistance,
            "真实往返振荡距离应满足 High < Normal < Low");
        Assert(high.MinTotalDistance < normal.MinTotalDistance && normal.MinTotalDistance < low.MinTotalDistance,
            "累计有效位移应满足 High < Normal < Low");
        Assert(high.MinOscillationSpeed < normal.MinOscillationSpeed && normal.MinOscillationSpeed < low.MinOscillationSpeed,
            "最低振荡速度门槛应满足 High < Normal < Low");

        // 序列 A：4 段 × 90px（3 次折返，360px）-> 仅 High 触发
        (int Dx, int Dy)[] seqA = [(90, 0), (-90, 0), (90, 0), (-90, 0)];
        Assert(FeedStrokes(new CursorShakeDetector(CursorShakeSensitivity.High), 1000, 60, seqA),
            "序列 A 应触发 High");
        Assert(!FeedStrokes(new CursorShakeDetector(CursorShakeSensitivity.Normal), 1000, 60, seqA),
            "序列 A 不应触发 Normal");
        Assert(!FeedStrokes(new CursorShakeDetector(CursorShakeSensitivity.Low), 1000, 60, seqA),
            "序列 A 不应触发 Low");

        // 序列 B：5 段 × 100px（4 次折返，500px）-> High 与 Normal 触发，Low 不触发
        (int Dx, int Dy)[] seqB = [(100, 0), (-100, 0), (100, 0), (-100, 0), (100, 0)];
        Assert(FeedStrokes(new CursorShakeDetector(CursorShakeSensitivity.High), 1000, 60, seqB),
            "序列 B 应触发 High");
        Assert(FeedStrokes(new CursorShakeDetector(CursorShakeSensitivity.Normal), 1000, 60, seqB),
            "序列 B 应触发 Normal");
        Assert(!FeedStrokes(new CursorShakeDetector(CursorShakeSensitivity.Low), 1000, 60, seqB),
            "序列 B 不应触发 Low");

        // 序列 C：6 段 × 120px（5 次折返，720px）-> 三档全部触发
        (int Dx, int Dy)[] seqC = [(120, 0), (-120, 0), (120, 0), (-120, 0), (120, 0), (-120, 0)];
        Assert(FeedStrokes(new CursorShakeDetector(CursorShakeSensitivity.High), 1000, 50, seqC),
            "序列 C 应触发 High");
        Assert(FeedStrokes(new CursorShakeDetector(CursorShakeSensitivity.Normal), 1000, 50, seqC),
            "序列 C 应触发 Normal");
        Assert(FeedStrokes(new CursorShakeDetector(CursorShakeSensitivity.Low), 1000, 50, seqC),
            "序列 C 应触发 Low");
    }

    private static void C05_KeepAliveSmoothShrinkAndCooldown()
    {
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        var animator = new CursorMagnifierAnimator { TargetScale = 4.0 };

        // 验证倍数安全夹紧 [2.0, 6.0]
        AssertNear(CursorMagnifierAnimator.ClampScale(0.5), 2.0, "低于下限应夹紧至 2.0");
        AssertNear(CursorMagnifierAnimator.ClampScale(9.9), 6.0, "高于上限应夹紧至 6.0");
        AssertNear(CursorMagnifierAnimator.ClampScale(double.NaN), 4.0, "NaN 应回落至 4.0");

        // 1. t=1000..1240 触发标准晃动
        long t = 1000;
        CursorShakeEvent last = CursorShakeEvent.None;
        foreach (int dx in new[] { 100, -100, 100, -100, 100 })
        {
            last = detector.RecordMove(t, dx, 0, isCurrentlyActive: false);
            t += 60;
        }
        Assert(last == CursorShakeEvent.Triggered, "初始晃动应触发 Triggered");
        long triggerAt = 1240;
        animator.TriggerShake(triggerAt);
        long initialHoldUntil = animator.HoldUntilMs;
        AssertNear(initialHoldUntil, triggerAt + CursorMagnifierAnimator.HoldDurationMs, "初始保活期应为 300ms");

        var expanding = animator.Update(triggerAt + 75);
        Assert(expanding.Phase == CursorMagnifierPhase.Expanding && expanding.Scale > 1.5,
            "放大中段应处于 Expanding 且比例显著大于 1.0");

        // 2. 停顿 180ms 后继续晃动 -> 触发 KeepAlive 并延长 HoldUntilMs
        long keepAliveAt = triggerAt + 180;
        var ka = detector.RecordMove(keepAliveAt, -100, 0, isCurrentlyActive: true);
        Assert(ka == CursorShakeEvent.KeepAlive, "放大期间新有效折返应产生 KeepAlive");
        animator.ExtendHold(keepAliveAt);
        Assert(animator.HoldUntilMs > initialHoldUntil, "KeepAlive 必须刷新延长 HoldUntilMs");
        AssertNear(animator.HoldUntilMs, keepAliveAt + CursorMagnifierAnimator.HoldDurationMs, "延长后保活截止时间精确");

        // 3. 停手后的轻微 2px 漂移不得继续延长保活
        var drift = detector.RecordMove(keepAliveAt + 120, 2, 0, isCurrentlyActive: true);
        Assert(drift == CursorShakeEvent.None, "停手后的 2px 微漂移不应续期保活");

        // 4. 在 HoldUntilMs - 10ms 仍应保持 Holding @ 4.0x
        var holding = animator.Update(animator.HoldUntilMs - 10);
        Assert(holding.Phase == CursorMagnifierPhase.Holding, "未过保活期应处于 Holding");
        AssertNear(holding.Scale, 4.0, "Holding 期间缩放应稳居目标倍数 4.0x");

        // 5. 超过保活期进入 Shrinking (220ms)，结束后回到 1.0x 并 Hidden
        long shrinkStart = animator.HoldUntilMs;
        var shrinkMid = animator.Update(shrinkStart + 110);
        Assert(shrinkMid.Phase == CursorMagnifierPhase.Shrinking && shrinkMid.Scale > 1.0 && shrinkMid.Scale < 4.0,
            "常规缩回中段应平滑过渡于 (1.0, 4.0)");

        var hidden = animator.Update(shrinkStart + CursorMagnifierAnimator.NormalShrinkDurationMs);
        Assert(hidden.Phase == CursorMagnifierPhase.Hidden && hidden.JustHidden, "缩回完成后必须立即返回 Hidden 且标记 JustHidden");
        AssertNear(hidden.Scale, 1.0, "隐藏态缩放必须复位至 1.0");
        AssertNear(hidden.Opacity, 0.0, "隐藏态透明度必须为 0.0");

        // 6. 缩回完成启动 180ms 冷却期，冷却期内猛烈尾震不得二次弹起
        long finishAt = shrinkStart + CursorMagnifierAnimator.NormalShrinkDurationMs;
        detector.NotifyShrinkCompleted(finishAt);
        Assert(detector.IsInCooldown(finishAt + 100), "完成后 100ms 应仍在冷却期");
        bool reTriggeredInCooldown = FeedStrokes(detector, finishAt + 10, 20,
            [(150, 0), (-150, 0), (150, 0), (-150, 0), (150, 0)]);
        Assert(!reTriggeredInCooldown, "冷却期内惯性尾震绝不能二次弹起");
    }

    private static void C06_ClickTriggersFastShrinkWithoutJumpOrStuck()
    {
        // 场景 A：Expanding 中途点击（t=60ms）立即从当前缩放比例平滑快收（110ms），绝不跳变或卡死
        var animExpand = new CursorMagnifierAnimator { TargetScale = 5.0 };
        animExpand.TriggerShake(1000);
        var beforeClick = animExpand.Update(1060);
        Assert(beforeClick.Phase == CursorMagnifierPhase.Expanding, "点击前应处于 Expanding");

        animExpand.TriggerClickShrink(1060);
        var rightAfterClick = animExpand.Update(1060);
        Assert(rightAfterClick.Phase == CursorMagnifierPhase.Shrinking, "点击后应立即转入 Shrinking");
        AssertNear(rightAfterClick.Scale, beforeClick.Scale, "点击瞬间缩放必须连续无跳变", eps: 0.05);

        var midClick = animExpand.Update(1060 + 55);
        Assert(midClick.Phase == CursorMagnifierPhase.Shrinking && midClick.Scale < beforeClick.Scale && midClick.Scale > 1.0,
            "快收中段应平滑下降");

        var doneExpand = animExpand.Update(1060 + CursorMagnifierAnimator.ClickShrinkDurationMs);
        Assert(doneExpand.Phase == CursorMagnifierPhase.Hidden && doneExpand.JustHidden,
            "Expanding 点击快收 110ms 后应彻底隐藏不卡死");

        // 场景 B：Holding 稳定期点击立即 110ms 快收（远快于常规 220ms）
        var animHold = new CursorMagnifierAnimator { TargetScale = 4.0 };
        animHold.TriggerShake(2000);
        var holding = animHold.Update(2200);
        Assert(holding.Phase == CursorMagnifierPhase.Holding, "应处于 Holding 态");

        animHold.TriggerClickShrink(2200);
        var stillShrinking = animHold.Update(2250);
        Assert(stillShrinking.Phase == CursorMagnifierPhase.Shrinking, "50ms 时应仍在快速缩回");
        var doneHold = animHold.Update(2200 + CursorMagnifierAnimator.ClickShrinkDurationMs);
        Assert(doneHold.Phase == CursorMagnifierPhase.Hidden && doneHold.JustHidden,
            "Holding 点击快收 110ms 后应立即回到 Hidden");
    }

    private static void C07_MixedDpiHotspotAlignmentMath()
    {
        // 100% DPI (96): Anchor 130 DIP -> 130 px
        var (x100, y100) = CursorMagnifierGeometry.ComputeWindowTopLeftPhysical(500, 400, 1.0, 1.0);
        Assert(x100 == 370 && y100 == 270, $"100% DPI 计算错误: ({x100},{y100})");

        // 125% DPI (120): Anchor 130 * 1.25 = 162.5 -> Round(162.5)=162 (banker's rounding)
        var (x125, y125) = CursorMagnifierGeometry.ComputeWindowTopLeftPhysical(1000, 600, 1.25, 1.25);
        int expectedOffset125 = (int)Math.Round(CursorMagnifierGeometry.AnchorDipX * 1.25);
        Assert(x125 == 1000 - expectedOffset125 && y125 == 600 - expectedOffset125,
            $"125% DPI 计算错误: ({x125},{y125})");

        // 150% DPI (144): Anchor 130 * 1.5 = 195 px
        var (x150, y150) = CursorMagnifierGeometry.ComputeWindowTopLeftPhysical(1200, 800, 1.5, 1.5);
        Assert(x150 == 1005 && y150 == 605, $"150% DPI 计算错误: ({x150},{y150})");

        // 负坐标副屏（左侧扩展屏 100% DPI）
        var (xNeg, yNeg) = CursorMagnifierGeometry.ComputeWindowTopLeftPhysical(-500, 200, 1.0, 1.0);
        Assert(xNeg == -630 && yNeg == 70, $"负坐标副屏计算错误: ({xNeg},{yNeg})");

        // 异常 DPI 保护（0 或 NaN 回退至 1.0）
        var (xFallback, yFallback) = CursorMagnifierGeometry.ComputeWindowTopLeftPhysical(300, 300, 0.0, double.NaN);
        Assert(xFallback == 170 && yFallback == 170, $"异常 DPI 兜底计算错误: ({xFallback},{yFallback})");
    }

    private static void C08_AbsoluteCoordinateFramesFilteredSafely()
    {
        var detector = new CursorShakeDetector(CursorShakeSensitivity.High);

        // 模拟远程桌面/数位板连续送入超大绝对坐标帧（MOUSE_MOVE_ABSOLUTE = 0x0001）
        long t = 1000;
        int[] absCoords = [1000, 64000, 1200, 62000, 800, 65000];
        foreach (int coord in absCoords)
        {
            bool accepted = RawMouseInputWatcher.TryParseRawMouseSample(
                RawMouseInputWatcher.RimTypeMouse,
                RawMouseInputWatcher.MouseMoveAbsolute,
                buttonFlags: 0,
                lastX: coord,
                lastY: coord,
                out int dx,
                out int dy,
                out bool buttonDown);

            Assert(!accepted, "MOUSE_MOVE_ABSOLUTE 帧必须被过滤丢弃");
            Assert(!buttonDown && dx == 0 && dy == 0, "被过滤帧输出必须归零");
            t += 30;
        }

        // 同时验证 MOUSE_MOVE_ABSOLUTE | MOUSE_VIRTUAL_DESKTOP (0x0003) 组合标记同样被过滤
        Assert(!RawMouseInputWatcher.TryParseRawMouseSample(
                RawMouseInputWatcher.RimTypeMouse,
                0x0003,
                buttonFlags: RawMouseInputWatcher.RiMouseLeftButtonDown,
                lastX: 32768,
                lastY: 32768,
                out _,
                out _,
                out _),
            "含 MOUSE_MOVE_ABSOLUTE 组合标记的帧必须被过滤");

        // 验证非鼠标设备类型（RIM_TYPEKEYBOARD = 1）被过滤
        Assert(!RawMouseInputWatcher.TryParseRawMouseSample(
                headerType: 1,
                usFlags: 0,
                buttonFlags: 0,
                lastX: 100,
                lastY: 100,
                out _,
                out _,
                out _),
            "非鼠标 Raw Input 设备帧必须被过滤");

        // 验证正常相对位移帧与按键标志被准确放行
        Assert(RawMouseInputWatcher.TryParseRawMouseSample(
                RawMouseInputWatcher.RimTypeMouse,
                usFlags: 0,
                buttonFlags: RawMouseInputWatcher.RiMouseLeftButtonDown,
                lastX: 45,
                lastY: -12,
                out int validDx,
                out int validDy,
                out bool validDown),
            "正常相对位移鼠标帧应被放行");
        Assert(validDx == 45 && validDy == -12 && validDown, "相对位移与左键按下标志解析必须精确");

        // 确认过滤后检测器未产生任何误触发
        Assert(detector.RecordMove(t, 0, 0, false) == CursorShakeEvent.None, "绝对坐标过滤后绝不应误触发");
    }

    private static void C09_MaximizedStandardWindowNotFullscreenAndTrueFullscreenBlocked()
    {
        const long WsMaximize = 0x01000000L;
        const long WsCaption = 0x00C00000L;
        const long WsThickFrame = 0x00040000L;
        const long WsPopup = 0x80000000L;

        // 1. 副屏无任务栏上最大化 Chrome / VS Code（带 8px 隐形缩放边框）-> 绝不能误判为全屏
        Assert(!DesktopLayoutProfileManager.IsFullscreenWindowMetrics(
                WsMaximize | WsCaption | WsThickFrame,
                winLeft: 1912, winTop: -8, winRight: 3848, winBottom: 1088,
                monLeft: 1920, monTop: 0, monRight: 3840, monBottom: 1080),
            "副屏无任务栏上的最大化普通窗口不应被误判为全屏应用");

        // 2. 自动隐藏任务栏主屏上的最大化普通窗口 -> 绝不能误判为全屏
        Assert(!DesktopLayoutProfileManager.IsFullscreenWindowMetrics(
                WsMaximize | WsCaption,
                winLeft: -8, winTop: -8, winRight: 1928, winBottom: 1088,
                monLeft: 0, monTop: 0, monRight: 1920, monBottom: 1080),
            "自动隐藏任务栏屏幕上的最大化普通窗口不应被误判为全屏应用");

        // 3. 无标题栏但带可调边框的最大化窗口（如自定义标题栏客户端）-> 绝不能误判为全屏
        Assert(!DesktopLayoutProfileManager.IsFullscreenWindowMetrics(
                WsMaximize | WsThickFrame,
                winLeft: -8, winTop: -8, winRight: 1928, winBottom: 1088,
                monLeft: 0, monTop: 0, monRight: 1920, monBottom: 1080),
            "带 WS_THICKFRAME 的最大化普通客户端不应被误判为全屏应用");

        // 4. 无边框全屏游戏（WS_POPUP 铺满显示器）-> 必须准确拦截
        Assert(DesktopLayoutProfileManager.IsFullscreenWindowMetrics(
                WsPopup,
                winLeft: 0, winTop: 0, winRight: 2560, winBottom: 1440,
                monLeft: 0, monTop: 0, monRight: 2560, monBottom: 1440),
            "无边框全屏游戏必须被准确识别为全屏应用");

        // 5. 浏览器 F11 / 全屏视频（无标题栏无缩放边框铺满副屏）-> 必须准确拦截
        Assert(DesktopLayoutProfileManager.IsFullscreenWindowMetrics(
                0L,
                winLeft: 1920, winTop: 0, winRight: 3840, winBottom: 1080,
                monLeft: 1920, monTop: 0, monRight: 3840, monBottom: 1080),
            "浏览器 F11 / 全屏视频必须被准确识别为全屏应用");

        // 6. 无标题栏无边框且带 WS_MAXIMIZE 的真全屏播放器 -> 必须准确拦截
        Assert(DesktopLayoutProfileManager.IsFullscreenWindowMetrics(
                WsMaximize,
                winLeft: 0, winTop: 0, winRight: 1920, winBottom: 1080,
                monLeft: 0, monTop: 0, monRight: 1920, monBottom: 1080),
            "无标题栏无边框的全屏播放器应被识别为全屏应用");

        // 7. 未铺满屏幕的无边框浮窗 -> 不应误判为全屏
        Assert(!DesktopLayoutProfileManager.IsFullscreenWindowMetrics(
                WsPopup,
                winLeft: 100, winTop: 100, winRight: 1200, winBottom: 800,
                monLeft: 0, monTop: 0, monRight: 1920, monBottom: 1080),
            "未铺满屏幕的普通无边框窗口不应被误判为全屏应用");
    }

    private static void C10_NoStaleReTriggerDuringShrinkOrAfterClickShrink()
    {
        // 场景 A：已消费过的历史折返在 isCurrentlyActive 变为 false 后，微移 1px 绝不能二次触发
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        long t = 1000;
        CursorShakeEvent last = CursorShakeEvent.None;
        foreach (int dx in new[] { 100, -100, 100, -100, 100 })
        {
            last = detector.RecordMove(t, dx, 0, isCurrentlyActive: false);
            t += 30; // 仅耗时 120ms，窗口 420ms 远未过期
        }
        Assert(last == CursorShakeEvent.Triggered, "初始标准晃动应触发");

        // 模拟刚进入 Shrinking（isCurrentlyActive 变为 false）后微移 1px / 2px / 5px
        Assert(detector.RecordMove(t + 10, 1, 0, isCurrentlyActive: false) == CursorShakeEvent.None,
            "已消费折返在转入缩回后微移 1px 绝不能二次触发");
        Assert(detector.RecordMove(t + 20, -2, 1, isCurrentlyActive: false) == CursorShakeEvent.None,
            "已消费折返在转入缩回后微移 -2px 绝不能二次触发");
        Assert(detector.RecordMove(t + 30, 5, 0, isCurrentlyActive: false) == CursorShakeEvent.None,
            "已消费折返在转入缩回后同向移动 5px 绝不能二次触发");

        // 场景 B：进入缩回期调用 DiscardSamples 后，用户单次反向大位移去瞄准按钮也不得反弹
        detector.DiscardSamples();
        Assert(detector.RecordMove(t + 40, -120, 0, isCurrentlyActive: false) == CursorShakeEvent.None,
            "进入缩回期清样后，单次反向瞄准移动绝不能触发反弹");

        // 场景 C：点击快收调用 NotifyShrinkCompleted 后，松手 20ms 内微移与晃动均被拦截
        var clickDetector = new CursorShakeDetector(CursorShakeSensitivity.High);
        Assert(FeedStrokes(clickDetector, 2000, 30, [(90, 0), (-90, 0), (90, 0), (-90, 0)]),
            "高灵敏初始晃动应触发");
        clickDetector.NotifyShrinkCompleted(2120);
        Assert(clickDetector.RecordMove(2140, 1, 0, isCurrentlyActive: false) == CursorShakeEvent.None,
            "点击快收后松手微移 1px 绝不能反弹");
        Assert(!FeedStrokes(clickDetector, 2150, 20, [(120, 0), (-120, 0), (120, 0), (-120, 0)]),
            "点击快收冷却期内绝不能二次弹起");
    }

    private static void C11_ReBounceDuringShrinkPreservesSmoothOpacityAndScale()
    {
        // 场景 A：Shrinking 中段（Opacity == 1.0）反向弹起，透明度必须保持 1.0 绝不归零闪灭 1 帧
        var anim = new CursorMagnifierAnimator { TargetScale = 4.0 };
        anim.TriggerShake(1000);
        var holding = anim.Update(1200);
        Assert(holding.Phase == CursorMagnifierPhase.Holding, "t=1200 应处于 Holding");

        // HoldUntilMs = 1300，t=1360 处于 Shrinking 前半段（t=60/220 < 0.65，Opacity 应为 1.0）
        var shrinkingMid = anim.Update(1360);
        Assert(shrinkingMid.Phase == CursorMagnifierPhase.Shrinking, "t=1360 应处于 Shrinking");
        AssertNear(shrinkingMid.Opacity, 1.0, "Shrinking 前半段透明度应为 1.0");

        anim.TriggerShake(1360);
        var bounce0 = anim.Update(1360);
        Assert(bounce0.Phase == CursorMagnifierPhase.Expanding, "反向弹起后应进入 Expanding");
        AssertNear(bounce0.Opacity, 1.0, "缩回中段反向弹起首帧透明度必须保持 1.0，绝不能归零闪烁");
        AssertNear(bounce0.Scale, shrinkingMid.Scale, "反向弹起首帧缩放必须连续无跳变", eps: 0.05);

        // 场景 B：Shrinking 尾段淡出期（t=1490，处于尾段 35% 淡出中）反向弹起，透明度从当前半透明平滑回升
        var animTail = new CursorMagnifierAnimator { TargetScale = 4.0 };
        animTail.TriggerShake(2000);
        _ = animTail.Update(2200); // Holding, HoldUntilMs = 2300
        // 2300 + 185 = 2485 -> t = 185/220 = 0.8409 -> Opacity 约 0.45
        var shrinkingTail = animTail.Update(2485);
        Assert(shrinkingTail.Phase == CursorMagnifierPhase.Shrinking && shrinkingTail.Opacity > 0.2 && shrinkingTail.Opacity < 0.8,
            $"Shrinking 尾段应处于半透明状态，实际 Opacity={shrinkingTail.Opacity:F3}");

        animTail.TriggerShake(2485);
        var tailBounce0 = animTail.Update(2485);
        Assert(tailBounce0.Phase == CursorMagnifierPhase.Expanding, "尾段反向弹起应进入 Expanding");
        AssertNear(tailBounce0.Opacity, shrinkingTail.Opacity, "尾段反向弹起首帧透明度必须精确承接当前值而非归零", eps: 0.02);

        var tailBounceDone = animTail.Update(2485 + CursorMagnifierAnimator.ExpandDurationMs);
        AssertNear(tailBounceDone.Opacity, 1.0, "反向弹起完成后透明度必须平滑回升至 1.0");
    }

    private static void C12_DiscardSamplesPreventsDragReleaseFalseTriggerAndKeepsCooldown()
    {
        // 1. 模拟画图/拖拽期间清样后，松手微移或单段移动绝不误触发
        var detector = new CursorShakeDetector(CursorShakeSensitivity.High);
        long t = 1000;
        foreach (int dx in new[] { 90, -90, 90 })
        {
            Assert(detector.RecordMove(t, dx, 0, isCurrentlyActive: false) == CursorShakeEvent.None, "未达阈值前不应触发");
            t += 30;
        }
        // 拖拽拦截清空脏样本
        detector.DiscardSamples();
        // 若未清样，下一段 (-90, 0) 会凑满 3 次折返立刻误触发；清样后必须为 None
        Assert(detector.RecordMove(t, -90, 0, isCurrentlyActive: false) == CursorShakeEvent.None,
            "DiscardSamples 清空拖拽脏样本后，松手单次移动绝不能误触发");
        Assert(detector.RecordMove(t + 15, 2, -1, isCurrentlyActive: false) == CursorShakeEvent.None,
            "松手微移绝不能误触发");

        // 2. 验证 DiscardSamples 不会破坏已激活的冷却期
        detector.NotifyShrinkCompleted(2000);
        Assert(detector.IsInCooldown(2050), "前置条件：应处于冷却期");
        detector.DiscardSamples();
        Assert(detector.IsInCooldown(2100), "DiscardSamples 绝不能清除已生效的冷却期");
        Assert(!FeedStrokes(detector, 2060, 20, [(100, 0), (-100, 0), (100, 0), (-100, 0)]),
            "DiscardSamples 后冷却期内依然必须拦截误触发");
    }

    private static void T_MinorAxisWobbleNeverHijacksPassingPrimaryAxis()
    {
        // 复现旧高灵敏度“该出不出”根因：
        // X 轴 4 段 × 95px（3 次折返、振荡 380 >= 300）已完全达标；
        // 但 Y 轴带有 5 段 × 38px 的弧度微抖（4 次折返 > X 的 3 次，但总距离/振荡距离远不足 300）。
        // 新算法 4 轴独立判定，绝不能让不合格的 Y 轴顶掉已达标的 X 轴！
        var detector = new CursorShakeDetector(CursorShakeSensitivity.High);
        long t = 1000;
        bool triggered = false;
        (int Dx, int Dy)[] strokes =
        [
            (95, 38),
            (0, -38),
            (-95, 38),
            (95, -38),
            (-95, 38)
        ];
        foreach (var (dx, dy) in strokes)
        {
            if (detector.RecordMove(t, dx, dy, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
            {
                triggered = true;
            }
            t += 45;
        }
        Assert(triggered, "高灵敏度下 X 轴已达标时，Y 轴更多次的小幅弧度抖动绝不能顶掉 X 轴导致漏触发");
    }

    private static void T_HighSensitivityRejectsGlidePlusJitterAndPausedWork()
    {
        // 场景 A：正常平移 240px 后在按钮附近微抖 3 下（-38, +38, -38）-> 往返振荡距离仅 152 < 300，绝不误触发
        var d1 = new CursorShakeDetector(CursorShakeSensitivity.High);
        Assert(!FeedStrokes(d1, 1000, 50, [(240, 0), (-38, 0), (38, 0), (-38, 0)]),
            "高灵敏度下正常平移 240px + 3 次小幅微抖绝不能凑单误触发");

        // 场景 B：瞄准超调修正（+180, -42, +160, -40）-> 往返振荡距离仅 164 < 300，绝不误触发
        var d2 = new CursorShakeDetector(CursorShakeSensitivity.High);
        Assert(!FeedStrokes(d2, 1000, 55, [(180, 0), (-42, 0), (160, 0), (-40, 0)]),
            "高灵敏度下日常超调修正移动绝不能误触发");

        // 场景 C：带停顿的办公移动（每段之间停顿 150ms > MaxGapMs=135ms）-> 自动断链绝不误触发
        var d3 = new CursorShakeDetector(CursorShakeSensitivity.High);
        Assert(!FeedStrokes(d3, 1000, 150, [(100, 0), (-100, 0), (100, 0), (-100, 0)]),
            "高灵敏度下停顿超过 135ms 的分段办公操作必须断链，绝不能拼接误触发");

        // 场景 D：慢速来回扫视（340ms 内缓慢来回，速度 < 950/s）-> 速度门控拦截
        var d4 = new CursorShakeDetector(CursorShakeSensitivity.High);
        Assert(!FeedStrokes(d4, 1000, 115, [(80, 0), (-80, 0), (80, 0), (-80, 0)]),
            "高灵敏度下慢速来回移动应被速度门控拦截");
    }

    private static void T_LowSensitivityTriggersAtNaturalHumanPace()
    {
        // 模拟自然人手大幅快晃：每段 80ms（6 段共 400ms <= 500ms），每段 120px
        // 旧低灵敏度因为窗口仅 380ms 会在第 6 段淘汰第 1 段导致无法触发；新算法必须稳定触发！
        var lowDetector = new CursorShakeDetector(CursorShakeSensitivity.Low);
        bool triggered = FeedStrokes(lowDetector, 1000, 80,
        [
            (120, 0), (-120, 0), (120, 0), (-120, 0), (120, 0), (-120, 0)
        ]);
        Assert(triggered, "低灵敏度在自然人手节奏（80ms/段、6 段大幅晃动）下必须稳定触发");

        // 对比：5 段普通晃动在低灵敏度下仍应被严格拦截
        var lowReject = new CursorShakeDetector(CursorShakeSensitivity.Low);
        bool falseHit = FeedStrokes(lowReject, 1000, 70,
        [
            (100, 0), (-100, 0), (100, 0), (-100, 0), (100, 0)
        ]);
        Assert(!falseHit, "低灵敏度应拦截普通 5 段晃动以保持强防误触区分度");
    }

    private static void T_CircularAndDiagonalShakesTriggerSmoothly()
    {
        // 1. MacBook 风格画圈晃动（半径 65px，2 圈共 16 个采样点，每点间隔 20ms，总耗时 300ms）
        var circleDetector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool circleTriggered = false;
        long t = 1000;
        double prevX = 65.0;
        double prevY = 0.0;
        for (int step = 1; step <= 16; step++)
        {
            double angle = step * (Math.PI / 4.0); // 每圈 8 点，共 2 圈
            double x = 65.0 * Math.Cos(angle);
            double y = 65.0 * Math.Sin(angle);
            int dx = (int)Math.Round(x - prevX);
            int dy = (int)Math.Round(y - prevY);
            prevX = x;
            prevY = y;
            if (circleDetector.RecordMove(t, dx, dy, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
            {
                circleTriggered = true;
            }
            t += 20;
        }
        Assert(circleTriggered, "标准档快速画 2 圈晃动应顺畅触发定位");

        // 2. 高灵敏 45° 斜向轻晃（单轴每段仅 65px，45° 合成段长 92px，4 段共 368px）
        var diagHigh = new CursorShakeDetector(CursorShakeSensitivity.High);
        bool diagTriggered = FeedStrokes(diagHigh, 1000, 55,
        [
            (65, 65), (-65, -65), (65, 65), (-65, -65)
        ]);
        Assert(diagTriggered, "高灵敏 45° 斜向轻晃应通过 4 轴检测精准触发");
    }

    private static void T_HighPollingRateCoalescingCapsBucketsAndDetects()
    {
        // 模拟 4000Hz 高回报率鼠标：在 240ms 内连续送入 960 条微包（每毫秒 4 条），完成 5 段 × 100px 标准晃动
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool triggered = false;
        long baseMs = 5000;

        for (int seg = 0; seg < 5; seg++)
        {
            int dir = (seg % 2 == 0) ? 1 : -1;
            // 每段 48ms、共 48 毫秒 × 2 包 = 96 包，总位移 96 * 1 + 4 = 100px
            for (int ms = 0; ms < 48; ms++)
            {
                long ts = baseMs + seg * 48 + ms;
                for (int sub = 0; sub < 2; sub++)
                {
                    int delta = (ms < 4 && sub == 0) ? 2 : 1;
                    if (detector.RecordMove(ts, dir * delta, 0, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
                    {
                        triggered = true;
                    }
                }
            }
        }

        Assert(triggered, "高频微包采样下的标准晃动应精准触发");
        Assert(detector.SampleBucketCount <= 120,
            $"4ms 合桶后滑动窗口桶数量应受控在 <= 120，实际={detector.SampleBucketCount}");
    }

    private static void C18_CoalescingNeverCancelsOppositeReversalPeaks()
    {
        // 复现 15.6ms/4ms 同桶反向抵消 Bug：相邻 1ms 内立刻反向折返，绝不能被正负相加抵消归零
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool triggered = false;
        (int Dx, int Dy)[] rapidReversals = [(100, 0), (-100, 0), (100, 0), (-100, 0), (100, 0)];
        long t = 1000;
        foreach (var (dx, dy) in rapidReversals)
        {
            if (detector.RecordMove(t, dx, dy, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
            {
                triggered = true;
            }
            t += 1; // 仅隔 1ms (< 4ms 合桶窗)，验证同向才合桶、反向必分桶
        }
        Assert(triggered, "4ms 合桶窗内快速反向折返绝不能互相抵消导致漏触发");
    }

    private static void C19_ContinuousSinusoidalHumanPaceTriggersReliably()
    {
        // 真实人手自然连续正弦晃动：5 段 × 115ms/段、单段振幅 130px、按 8ms (125Hz) 连续采样
        // 旧 430ms 窗口会在第 5 段淘汰第 1 段导致永远凑不够 4 次折返；升级后必须稳定触发
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool triggered = false;
        double prevX = -65.0;
        long baseMs = 2000;

        for (int ms = 8; ms <= 575; ms += 8)
        {
            double x = -65.0 * Math.Cos(Math.PI * ms / 115.0);
            int dx = (int)Math.Round(x - prevX);
            prevX += dx;
            if (dx != 0 && detector.RecordMove(baseMs + ms, dx, 0, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
            {
                triggered = true;
            }
        }

        Assert(triggered, "115ms/段真实连续正弦晃动在标准档必须稳定触发，不得被窗口提前裁切第 1 段");
    }

    private static void C20_PreShakeSlowGlideNeverDilutesBurstSpeed()
    {
        // 复现“先慢移寻标 252ms，没停顿直接猛晃”：全链均速约 847/s < 1000/s，但首次反转峰值后爆发速度 1818/s
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        long t = 1000;

        // 阶段 1：慢速右滑寻标（10 步 × 15px = 150px，耗时 252ms，速度仅 595/s）
        for (int i = 0; i < 10; i++)
        {
            Assert(detector.RecordMove(t, 15, 0, isCurrentlyActive: false) == CursorShakeEvent.None, "慢速寻标阶段不应触发");
            t += 28;
        }

        // 阶段 2：无停顿直接猛晃 4 段（每段 55ms）
        bool triggered = false;
        foreach (int dx in new[] { -100, 100, -100, 100 })
        {
            if (detector.RecordMove(t, dx, 0, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
            {
                triggered = true;
            }
            t += 55;
        }

        Assert(triggered, "晃动前的慢速寻标平移绝不能拉低均速导致后续猛晃漏触发");
    }

    private static void C21_DeltaCalibratorAdaptsDpiAndIgnoresEdgeAndWarp()
    {
        // 1. 低 DPI 办公鼠（raw=40 移动 screen=80 DIP）-> 增益收敛靠近 2.0
        var lowDpiCal = new CursorDeltaCalibrator();
        long t = 1000;
        int curX = 100;
        lowDpiCal.ObserveScreenSample(t, curX, 100, 1.0, 1.0);
        for (int i = 0; i < 8; i++)
        {
            t += 40;
            _ = lowDpiCal.NormalizeRawDelta(40, 0);
            curX += 80;
            lowDpiCal.ObserveScreenSample(t, curX, 100, 1.0, 1.0);
        }
        Assert(lowDpiCal.HasCalibrated && lowDpiCal.CurrentGain > 1.75 && lowDpiCal.CurrentGain <= 2.05,
            $"低 DPI 鼠标增益应平滑收敛接近 2.0，实际={lowDpiCal.CurrentGain:F3}");

        // 2. 光标顶住屏幕边缘（raw=60 但 screen 位移=0）-> 必须保持已学增益不下降
        double gainBeforeEdge = lowDpiCal.CurrentGain;
        t += 40;
        var (edgeNormDx, _) = lowDpiCal.NormalizeRawDelta(60, 0);
        lowDpiCal.ObserveScreenSample(t, curX, 100, 1.0, 1.0);
        AssertNear(lowDpiCal.CurrentGain, gainBeforeEdge, "光标顶边时绝不能污染拉低已学增益");
        Assert(edgeNormDx >= 100, $"顶边时仍应按已学增益放大原始位移，实际={edgeNormDx}");

        // 3. SetCursorPos 光标瞬移 900px 或反向瞬移 -> 必须被离群与方向校验过滤，绝不污染增益
        t += 40;
        _ = lowDpiCal.NormalizeRawDelta(30, 0);
        lowDpiCal.ObserveScreenSample(t, curX + 900, 100, 1.0, 1.0);
        AssertNear(lowDpiCal.CurrentGain, gainBeforeEdge, "光标瞬移 900px 必须被过滤，绝不能污染增益");

        t += 40;
        _ = lowDpiCal.NormalizeRawDelta(40, 0);
        lowDpiCal.ObserveScreenSample(t, curX + 820, 100, 1.0, 1.0);
        AssertNear(lowDpiCal.CurrentGain, gainBeforeEdge, "与原始位移反向的屏幕跳变必须被过滤");

        // 4. 高 DPI 游戏鼠降速（raw=100 移动 screen=50 DIP）-> 增益收敛靠近 0.5
        var highDpiCal = new CursorDeltaCalibrator();
        t = 5000;
        curX = 200;
        highDpiCal.ObserveScreenSample(t, curX, 200, 1.0, 1.0);
        for (int i = 0; i < 8; i++)
        {
            t += 40;
            _ = highDpiCal.NormalizeRawDelta(100, 0);
            curX += 50;
            highDpiCal.ObserveScreenSample(t, curX, 200, 1.0, 1.0);
        }
        Assert(highDpiCal.HasCalibrated && highDpiCal.CurrentGain < 0.65 && highDpiCal.CurrentGain >= 0.45,
            $"高 DPI 降速鼠标增益应平滑收敛接近 0.5，实际={highDpiCal.CurrentGain:F3}");
    }

    private static void C22_MultiMonitorFullscreenOnlyBlocksCursorMonitor()
    {
        var mon1 = new IntPtr(0x1001);
        var mon2 = new IntPtr(0x2002);

        Assert(DesktopLayoutProfileManager.ShouldBlockCursorOnMonitor(true, mon1, mon1),
            "前台全屏应用与光标在同一显示器时必须避让拦截");
        Assert(!DesktopLayoutProfileManager.ShouldBlockCursorOnMonitor(true, mon2, mon1),
            "副屏全屏看视频而光标在主屏办公时绝不能误杀主屏定位");
        Assert(!DesktopLayoutProfileManager.ShouldBlockCursorOnMonitor(false, mon1, mon1),
            "非全屏前台窗口不应拦截");
    }

    private static void C23_ProportionalEnergyScaleAndCriticallyDampedSpring()
    {
        var anim = new CursorMagnifierAnimator { TargetScale = 4.0 };

        // 1. 轻晃（intensity = 0.4）-> 动态目标应在 [2.65, 3.6]，严格小于满额 4.0x
        anim.TriggerShake(1000, intensity: 0.4);
        Assert(anim.ActiveTargetScale > 2.65 && anim.ActiveTargetScale < 3.6,
            $"轻晃目标倍数应按比例介于 (2.65, 3.6)，实际={anim.ActiveTargetScale:F3}");

        // 模拟 120Hz（8ms/帧）连续步进 160ms，验证解析弹簧单调平滑无发散
        double prevScale = 1.0;
        for (long ts = 1008; ts <= 1160; ts += 8)
        {
            var f = anim.Update(ts);
            Assert(double.IsFinite(f.Scale) && f.Scale >= prevScale - 0.001 && f.Scale <= anim.ActiveTargetScale + 0.01,
                $"120Hz 弹簧步进必须单调平滑无超调爆炸: ts={ts}, prev={prevScale:F3}, cur={f.Scale:F3}");
            prevScale = f.Scale;
        }
        Assert(prevScale > 2.8 && prevScale < 3.5, $"轻晃稳态缩放应停在比例目标附近，实际={prevScale:F3}");

        // 2. 继续猛晃（ExtendHold intensity = 1.0）-> 目标抬升至 4.0x，弹簧平滑追随直至满额
        anim.ExtendHold(1168, intensity: 1.0);
        AssertNear(anim.ActiveTargetScale, 4.0, "猛晃后动态目标倍数应推满至 TargetScale 4.0x");

        for (long ts = 1176; ts <= 1360; ts += 8)
        {
            var f = anim.Update(ts);
            Assert(double.IsFinite(f.Scale) && f.Scale >= prevScale - 0.001 && f.Scale <= 4.005,
                $"持续猛晃弹簧抬升必须平滑无跳变: ts={ts}, cur={f.Scale:F3}");
            prevScale = f.Scale;
        }
        Assert(prevScale > 3.95, $"持续猛晃后弹簧应平滑追随收敛至接近 4.0x，实际={prevScale:F3}");
    }

    private static void C24_CalmAimingShortensHoldWithoutInterruptingShake()
    {
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        long t = 1000;
        foreach (int dx in new[] { 100, -100, 100, -100, 100 })
        {
            _ = detector.EvaluateMove(t, dx, 0, isCurrentlyActive: false);
            t += 50;
        }
        long triggerAt = t - 50; // 1200

        // 1. 刚折返后 40ms（模拟仍在晃动波峰）-> 绝不能误判为平稳瞄准
        _ = detector.EvaluateMove(triggerAt + 40, 2, 0, isCurrentlyActive: true);
        Assert(!detector.IsRecentMotionCalm(triggerAt + 40), "晃动折返后 140ms 内绝不能误判为平稳瞄准");

        // 2. 停晃 150ms 后低速平稳单向滑向目标按钮（每 20ms 移 5px = 250 DIP/s）-> 准确识别平稳瞄准
        long calmStart = triggerAt + 150;
        for (int i = 0; i < 5; i++)
        {
            _ = detector.EvaluateMove(calmStart + i * 20, 5, 1, isCurrentlyActive: true);
        }
        Assert(detector.IsRecentMotionCalm(calmStart + 80), "停晃后低速单向瞄准移动应被识别为平稳瞄准");

        // 3. 验证 NotifyCalmMotion 保护最短 160ms 可视时长，超过后将 HoldUntilMs 收缩至 now + 90ms
        var anim = new CursorMagnifierAnimator { TargetScale = 4.0 };
        anim.TriggerShake(2000, intensity: 1.0);
        _ = anim.Update(2080); // Expanding (80ms < 160ms)
        long origHold = anim.HoldUntilMs; // 2300
        anim.NotifyCalmMotion(2080);
        Assert(anim.HoldUntilMs == origHold, "未满最短可视时长时 NotifyCalmMotion 不得提前缩回");

        _ = anim.Update(2180); // Holding (180ms >= 160ms)
        anim.ExtendHold(2180, intensity: 1.0); // HoldUntilMs = 2480
        anim.NotifyCalmMotion(2180);
        Assert(anim.HoldUntilMs == 2180 + CursorMagnifierAnimator.CalmMotionGraceMs,
            $"平稳瞄准应将保活期柔和收缩至 now+90ms，实际={anim.HoldUntilMs}");
    }

    private static void C25_RollbackLastConsumeAllowsImmediateTriggerAfterTransientHide()
    {
        var detector = new CursorShakeDetector(CursorShakeSensitivity.High);
        long t = 1000;
        CursorShakeSample sample = default;
        foreach (int dx in new[] { 90, -90, 90, -90 })
        {
            sample = detector.EvaluateMove(t, dx, 0, isCurrentlyActive: false);
            t += 50;
        }
        Assert(sample.Event == CursorShakeEvent.Triggered && sample.Intensity >= 0.35, "前置条件：高灵敏晃动应触发且带有效强度");

        // 模拟触发瞬间因打字隐藏指针（CURSOR_SHOWING==0）暂缓弹出并回滚消费标记
        detector.RollbackLastConsume();

        // 4ms 后指针显现，轻微继续移动 1px 必须立刻触发而无需重晃一整轮
        var retrySample = detector.EvaluateMove(t, 1, 0, isCurrentlyActive: false);
        Assert(retrySample.Event == CursorShakeEvent.Triggered, "RollbackLastConsume 后指针恢复显现的下一帧必须立即触发");

        // 真正消费后，再微移 1px 绝不再二次触发
        var afterAccept = detector.EvaluateMove(t + 4, 1, 0, isCurrentlyActive: false);
        Assert(afterAccept.Event == CursorShakeEvent.None, "正式消费后微移绝不能二次触发");
    }

    private static void C26_ClickUpgradeDuringShrinkPreservesScaleAndOpacity()
    {
        var anim = new CursorMagnifierAnimator { TargetScale = 5.0 };
        anim.TriggerShake(1000, intensity: 1.0);
        _ = anim.Update(1200); // Holding @ 5.0x
        long shrinkStart = anim.HoldUntilMs; // 1300

        // 先推进到缩回尾段（t=185/220 ≈ 0.84，半透明）
        var tailFrame = anim.Update(shrinkStart + 185);
        Assert(tailFrame.Phase == CursorMagnifierPhase.Shrinking && tailFrame.Opacity < 0.6 && tailFrame.Opacity > 0.2,
            $"前置条件：应处于缩回尾段半透明，实际 Opacity={tailFrame.Opacity:F3}");

        // 在尾段点击快收，缩放不得回弹、透明度不得闪回 1.0
        anim.TriggerClickShrink(shrinkStart + 185);
        var upgraded0 = anim.Update(shrinkStart + 185);
        AssertNear(upgraded0.Scale, tailFrame.Scale, "点击升级瞬间缩放必须精确连续", eps: 0.02);
        AssertNear(upgraded0.Opacity, tailFrame.Opacity, "点击升级瞬间透明度绝不能闪回 1.0", eps: 0.02);

        var upgradedMid = anim.Update(shrinkStart + 200);
        Assert(upgradedMid.Scale <= upgraded0.Scale + 0.001 && upgradedMid.Opacity <= upgraded0.Opacity + 0.001,
            "点击升级后缩放与透明度应单调继续收敛");
    }

    private static void C27_CalmAimingRejectsShortFastFlick()
    {
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        long t = 1000;
        foreach (int dx in new[] { 100, -100, 100, -100, 100 })
        {
            _ = detector.EvaluateMove(t, dx, 0, isCurrentlyActive: false);
            t += 50;
        }
        long triggerAt = t - 50; // 1200

        // 停晃 150ms 后突然 10ms 内猛滑 24px（真实速度 2400 DIP/s）-> 绝不能误判为平稳瞄准
        long flickAt = triggerAt + 150;
        _ = detector.EvaluateMove(flickAt, 12, 0, isCurrentlyActive: true);
        _ = detector.EvaluateMove(flickAt + 10, 12, 0, isCurrentlyActive: true);
        Assert(!detector.IsRecentMotionCalm(flickAt + 10), "短时高速起滑（2400 DIP/s）绝不能被误判为平稳瞄准");
    }

    private static void C28_HighPollingWithOrthogonalJitterKeepsBucketsBounded()
    {
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool triggered = false;
        long baseMs = 5000;

        for (int seg = 0; seg < 5; seg++)
        {
            int dir = (seg % 2 == 0) ? 1 : -1;
            for (int ms = 0; ms < 48; ms++)
            {
                long ts = baseMs + seg * 48 + ms;
                for (int sub = 0; sub < 2; sub++)
                {
                    int dx = dir * ((ms < 4 && sub == 0) ? 2 : 1);
                    int dy = ((ms + sub) % 2 == 0) ? 1 : -1; // 副轴持续 ±1px 传感器微颤
                    if (detector.RecordMove(ts, dx, dy, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
                    {
                        triggered = true;
                    }
                }
            }
        }

        Assert(triggered, "副轴带 ±1px 微颤的高频鼠标晃动仍应精准触发");
        Assert(detector.SampleBucketCount <= 120,
            $"副轴 ±1px 微颤不得打碎 4ms 合桶，桶数应 <= 120，实际={detector.SampleBucketCount}");
    }

    private static void C29_AnchorSessionStartPreventsPopInWithoutBreakingReBounce()
    {
        // 1. 冷起会话延迟 45ms 后在渲染线程首帧重锚 -> 首帧必须仍从 1.0x 平滑启动
        var anim = new CursorMagnifierAnimator { TargetScale = 5.0 };
        anim.TriggerShake(1000, intensity: 1.0);
        anim.AnchorSessionStart(1045);
        var frame0 = anim.Update(1045);
        Assert(frame0.Phase == CursorMagnifierPhase.Expanding, "重锚后首帧应处于 Expanding");
        AssertNear(frame0.Scale, 1.0, "重锚后首帧必须从 1.0x 丝滑起跳，不得瞬移弹爆");

        // 2. Shrinking 中途反向弹起（transitionStartScale > 1.0）-> 不得重置起始时间
        _ = anim.Update(1245); // Holding
        long shrinkAt = anim.HoldUntilMs; // 1345
        var shrinkMid = anim.Update(shrinkAt + 60);
        anim.TriggerShake(shrinkAt + 60, intensity: 1.0);
        anim.AnchorSessionStart(shrinkAt + 95);
        var bounceFrame = anim.Update(shrinkAt + 95);
        Assert(bounceFrame.Scale > shrinkMid.Scale, "缩回反向弹起会话应保留原连续进度而非重锚停滞");
    }

    private static void C30_DeltaCalibratorIgnoresSlowEppAiming()
    {
        var cal = new CursorDeltaCalibrator();
        long t = 1000;
        int curX = 300;
        cal.ObserveScreenSample(t, curX, 300, 1.0, 1.0);

        // 连续输入慢速 EPP 移动（30 raw / 100ms -> 12 DIP，速度 300 raw/s < 600、120 DIP/s < 250）
        for (int i = 0; i < 12; i++)
        {
            t += 100;
            _ = cal.NormalizeRawDelta(30, 0);
            curX += 12;
            cal.ObserveScreenSample(t, curX, 300, 1.0, 1.0);
        }

        AssertNear(cal.CurrentGain, 1.0, "慢速 EPP 办公移动绝不能拉塌校准增益");
        Assert(!cal.HasCalibrated, "仅慢速 EPP 移动不应标记为已校准");
    }

    private static void C31_DeltaCalibratorIgnoresPartialMonitorEdgeClip()
    {
        var cal = new CursorDeltaCalibrator();
        long t = 2000;
        int curX = 200;
        cal.ObserveScreenSample(t, curX, 200, 1.0, 1.0, isNearMonitorEdge: false);

        // 先正常高速校准收敛接近 2.0
        for (int i = 0; i < 8; i++)
        {
            t += 40;
            _ = cal.NormalizeRawDelta(40, 0);
            curX += 80;
            cal.ObserveScreenSample(t, curX, 200, 1.0, 1.0, isNearMonitorEdge: false);
        }
        double learnedGain = cal.CurrentGain;
        Assert(cal.HasCalibrated && learnedGain > 1.75, $"前置条件：已学增益应接近 2.0，实际={learnedGain:F3}");

        // 连续输入贴边半截断的高速移动（raw=80 / 40ms = 2000 raw/s，但被屏边半截断只移动 20 DIP = 500 DIP/s）
        for (int i = 0; i < 6; i++)
        {
            t += 40;
            _ = cal.NormalizeRawDelta(80, 0);
            curX += 20;
            cal.ObserveScreenSample(t, curX, 200, 1.0, 1.0, isNearMonitorEdge: true);
        }

        AssertNear(cal.CurrentGain, learnedGain, "贴边半截断的高速移动绝不能污染已学增益");
    }

    private static void C32_DeltaCalibratorSeparatesMixedDpiMonitorGains()
    {
        var cal = new CursorDeltaCalibrator();
        long t = 3000;
        int curX = 100;

        // 1. 在 100% DPI (1.0) 显示器校准至 ~2.0（raw=40 / 40ms -> 80 phys = 80 DIP）
        cal.ObserveScreenSample(t, curX, 200, 1.0, 1.0);
        for (int i = 0; i < 8; i++)
        {
            t += 40;
            _ = cal.NormalizeRawDelta(40, 0);
            curX += 80;
            cal.ObserveScreenSample(t, curX, 200, 1.0, 1.0);
        }
        double gain100 = cal.CurrentGain;
        Assert(cal.HasCalibrated && gain100 > 1.75 && gain100 <= 2.05, $"100% 屏增益应接近 2.0，实际={gain100:F3}");

        // 2. 切到 150% DPI (1.5) 显示器：初次切入即切至未校准的 150 桶 (1.0)，且跨屏接缝帧不污染 100 桶
        t += 40;
        _ = cal.NormalizeRawDelta(80, 0);
        curX = 2100;
        cal.ObserveScreenSample(t, curX, 200, 1.5, 1.5);
        AssertNear(cal.CurrentGain, 1.0, "初次切入 150% 屏应独立使用 150 桶默认增益 1.0");
        Assert(!cal.HasCalibrated, "初次切入 150% 屏接缝不应误学");

        // 在 150% 屏校准至 ~0.55（raw=100 / 40ms -> 83 phys = 55.3 DIP）
        for (int i = 0; i < 8; i++)
        {
            t += 40;
            _ = cal.NormalizeRawDelta(100, 0);
            curX += 83;
            cal.ObserveScreenSample(t, curX, 200, 1.5, 1.5);
        }
        double gain150 = cal.CurrentGain;
        Assert(cal.HasCalibrated && gain150 < 0.70 && gain150 >= 0.48, $"150% 屏增益应收敛至 ~0.55，实际={gain150:F3}");

        // 3. 切回 100% DPI (1.0) 显示器：瞬间恢复原 100 桶增益，且不受 150 屏学习串扰
        t += 40;
        cal.ObserveScreenSample(t, 500, 200, 1.0, 1.0);
        AssertNear(cal.CurrentGain, gain100, "切回 100% DPI 显示器必须瞬间恢复原已学增益且互不串扰");
        Assert(cal.HasCalibrated, "切回已校准的 100% 桶后 HasCalibrated 应保持 true");
    }

    private static void C33_NaturalGentleDesktopContinuousShakeTriggersNormal()
    {
        // 1. 真实桌面 125Hz 连续正弦自然轻晃：5 段 × 90 DIP/段、115ms/段 -> 标准档必须稳定触发
        var gentleDetector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool gentleTriggered = false;
        double prevX = -45.0;
        long baseMs = 2000;
        for (int ms = 8; ms <= 576; ms += 8)
        {
            double x = -45.0 * Math.Cos(Math.PI * ms / 115.0);
            int dx = (int)Math.Round(x - prevX);
            prevX += dx;
            if (dx != 0 && gentleDetector.RecordMove(baseMs + ms, dx, 0, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
            {
                gentleTriggered = true;
            }
        }
        Assert(gentleTriggered, "桌面自然轻晃（5 段 × 90 DIP/段 @ 115ms/段, 125Hz 正弦）在标准档必须稳定触发");

        // 2. 更慢的 5 段 × 75 DIP/段 @ 135ms/段（~555 DIP/s）-> 必须仍被拦截防误触
        var slowDetector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool slowTriggered = false;
        double slowPrevX = -37.5;
        long slowBaseMs = 5000;
        for (int ms = 8; ms <= 680; ms += 8)
        {
            double x = -37.5 * Math.Cos(Math.PI * ms / 135.0);
            int dx = (int)Math.Round(x - slowPrevX);
            slowPrevX += dx;
            if (dx != 0 && slowDetector.RecordMove(slowBaseMs + ms, dx, 0, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
            {
                slowTriggered = true;
            }
        }
        Assert(!slowTriggered, "更慢晃动（5 段 × 75 DIP/段 @ 135ms/段, ~555 DIP/s）在标准档必须仍被拦截防误触");
    }

    private static void C34_DeltaCalibratorIgnoresMediumHighCpiDesktopBrowse()
    {
        // 模拟 1600 DPI 鼠标在 150% 缩放屏以中慢速浏览：raw=36 / 40ms = 900 raw/s，
        // 屏幕位移 24 phys = 16 DIP（400 DIP/s < 500 DIP/s），连续 10 次增益仍保持 1.0 不被拉塌
        var cal = new CursorDeltaCalibrator();
        long t = 1000;
        int curX = 300;
        cal.ObserveScreenSample(t, curX, 300, 1.5, 1.5);

        for (int i = 0; i < 10; i++)
        {
            t += 40;
            _ = cal.NormalizeRawDelta(36, 0);
            curX += 24;
            cal.ObserveScreenSample(t, curX, 300, 1.5, 1.5);
        }

        AssertNear(cal.CurrentGain, 1.0, "1600 DPI 鼠标在 150% 缩放屏中慢速桌面浏览（400 DIP/s）绝不能拉塌增益");
        Assert(!cal.HasCalibrated, "中慢速桌面浏览不应标记为已校准");
    }

    private static void C35_FullscreenAvoidanceExcludesShellHostsAndNonMaximizedCaptionWindow()
    {
        // 1. IsShellHostWindow 必须排除 Windows 11 壳层宿主窗口与壳层进程的 CoreWindow / ApplicationFrameWindow
        Assert(DesktopLayoutProfileManager.IsShellHostWindow("PopupWindowSiteBridge", null),
            "PopupWindowSiteBridge 应被识别为系统壳层宿主窗口");
        Assert(DesktopLayoutProfileManager.IsShellHostWindow("XamlExplorerHostIslandWindow", null),
            "XamlExplorerHostIslandWindow 应被识别为系统壳层宿主窗口");
        Assert(DesktopLayoutProfileManager.IsShellHostWindow("Windows.UI.Core.CoreWindow", "SearchHost"),
            "SearchHost 的 CoreWindow 应被识别为系统壳层宿主窗口");
        Assert(DesktopLayoutProfileManager.IsShellHostWindow("Windows.UI.Core.CoreWindow", "StartMenuExperienceHost"),
            "StartMenuExperienceHost 的 CoreWindow 应被识别为系统壳层宿主窗口");
        Assert(DesktopLayoutProfileManager.IsShellHostWindow("ApplicationFrameWindow", "explorer"),
            "explorer 的 ApplicationFrameWindow 应被识别为系统壳层宿主窗口");

        // 绝不误放行真正的 UWP 全屏游戏 / 全屏播放器
        Assert(!DesktopLayoutProfileManager.IsShellHostWindow("Windows.UI.Core.CoreWindow", "Minecraft.Windows"),
            "真 UWP 全屏游戏（Minecraft.Windows）绝不能被误排除为系统壳层");
        Assert(!DesktopLayoutProfileManager.IsShellHostWindow("ApplicationFrameWindow", "Video.UI"),
            "真 UWP 全屏视频播放器（Video.UI）绝不能被误排除为系统壳层");

        // 2. 非最大化但带 WS_CAPTION 铺满显示器的普通窗口（如资源管理器贴满屏幕）不被误判全屏；无标题栏 WS_POPUP 铺满仍拦截
        const long WsCaption = 0x00C00000L;
        const long WsPopup = 0x80000000L;

        Assert(!DesktopLayoutProfileManager.IsFullscreenWindowMetrics(
                WsCaption,
                winLeft: 0, winTop: 0, winRight: 1920, winBottom: 1080,
                monLeft: 0, monTop: 0, monRight: 1920, monBottom: 1080),
            "非最大化但带 WS_CAPTION 铺满显示器的普通窗口（如贴满屏幕的资源管理器）不应误判为全屏应用");

        Assert(DesktopLayoutProfileManager.IsFullscreenWindowMetrics(
                WsPopup,
                winLeft: 0, winTop: 0, winRight: 1920, winBottom: 1080,
                monLeft: 0, monTop: 0, monRight: 1920, monBottom: 1080),
            "无标题栏 WS_POPUP 铺满显示器仍必须准确拦截为全屏应用");
    }

    private static void C36_PreShakeShortPauseDoesNotDiluteFirstPeakSpeed()
    {
        // 场景 A：向右移到窗口上方(+60 DIP) -> 静止停顿 150ms(<= MaxGapMs=175ms) -> 反向 125Hz 连续晃动 4 段(每段 85 DIP, 90ms/段, 真实速度 ~944 DIP/s)
        // 旧逻辑因 firstPeakMs 锚在停顿前的 extremeMs，会把 150ms 停顿计入分母，把速度稀释到 ~667 DIP/s < 760 导致漏触发；修复后必须稳定触发
        var detectorA = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        long t = 1000;
        for (int i = 0; i < 10; i++)
        {
            Assert(detectorA.RecordMove(t, 6, 0, isCurrentlyActive: false) == CursorShakeEvent.None, "晃前平移不应触发");
            t += 8;
        }
        // 最后一帧在 t=1072；停顿 150ms 至 t=1222
        long shakeStartA = (t - 8) + 150;
        bool triggeredA = FeedContinuousSegmentedShake(detectorA, shakeStartA, segmentMs: 90, stepMs: 8, segmentLengths: [-85, 85, -85, 85]);
        Assert(triggeredA,
            $"晃前右移并短停 150ms 后反向 944 DIP/s 晃动必须触发（实际诊断: {detectorA.LastDiagnostics.FormatFailureReasons()}, 速度={detectorA.LastDiagnostics.SpeedPerSecond:F0}）");

        // 场景 B：对称方向(左移 -60 DIP) + 手部停稳微颤(+2px) + 停顿 150ms -> 反向 125Hz 连续晃动，验证微颤后停顿也能重锚离峰时刻
        var detectorB = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        t = 3000;
        for (int i = 0; i < 10; i++)
        {
            Assert(detectorB.RecordMove(t, -6, 0, isCurrentlyActive: false) == CursorShakeEvent.None, "晃前左移不应触发");
            t += 8;
        }
        // 停稳瞬间 2px 反向微颤（t=3080），随后静止 150ms 至 t=3230 再起晃
        Assert(detectorB.RecordMove(t, 2, 0, isCurrentlyActive: false) == CursorShakeEvent.None, "停稳 2px 微颤不应触发");
        long shakeStartB = t + 150;
        bool triggeredB = FeedContinuousSegmentedShake(detectorB, shakeStartB, segmentMs: 90, stepMs: 8, segmentLengths: [85, -85, 85, -85]);
        Assert(triggeredB,
            $"晃前左移+2px停稳微颤+短停 150ms 后反向晃动必须触发（实际诊断: {detectorB.LastDiagnostics.FormatFailureReasons()}, 速度={detectorB.LastDiagnostics.SpeedPerSecond:F0}）");

        // 场景 C：防误触护栏——晃前短停 150ms 后若执行真正的慢速往返（每段 75 DIP / 140ms ≈ 535 DIP/s < 760），必须仍被速度门控拦截
        var detectorC = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        t = 6000;
        for (int i = 0; i < 10; i++)
        {
            _ = detectorC.RecordMove(t, 6, 0, isCurrentlyActive: false);
            t += 8;
        }
        long shakeStartC = (t - 8) + 150;
        bool slowTriggered = FeedContinuousSegmentedShake(detectorC, shakeStartC, segmentMs: 140, stepMs: 8, segmentLengths: [-75, 75, -75, 75]);
        Assert(!slowTriggered, "晃前短停后慢速往返 (~535 DIP/s) 绝不能误触发");
        Assert((detectorC.LastDiagnostics.FailureFlags & CursorShakeFailureFlags.SpeedTooLow) != 0,
            $"慢速往返诊断应明确标记速度不足，实际={detectorC.LastDiagnostics.FormatFailureReasons()}");
    }

    private static bool FeedContinuousSegmentedShake(
        CursorShakeDetector detector,
        long startMs,
        int segmentMs,
        int stepMs,
        IReadOnlyList<int> segmentLengths)
    {
        bool triggered = false;
        long t = startMs;
        int stepsPerSeg = Math.Max(2, segmentMs / stepMs);
        foreach (int totalDx in segmentLengths)
        {
            double emitted = 0.0;
            for (int step = 1; step <= stepsPerSeg; step++)
            {
                double target = totalDx * (0.5 - 0.5 * Math.Cos(Math.PI * step / stepsPerSeg));
                int dx = (int)Math.Round(target - emitted);
                emitted += dx;
                if (dx != 0 && detector.RecordMove(t, dx, 0, isCurrentlyActive: false) == CursorShakeEvent.Triggered)
                {
                    triggered = true;
                }
                t += stepMs;
            }
        }
        return triggered;
    }

    private static void C37_NearMissDiagnosticsTracksPeakAndSuppressesMidShakeNoise()
    {
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        var tracker = new CursorShakeNearMissTracker();
        int maxGapMs = detector.Parameters.MaxGapMs;

        // 1. 日常单向移动与仅 1 次折返（Reversals < 2）绝不进入准触发追踪，按键清样也返回 false（零噪音）
        _ = detector.EvaluateMove(1000, 90, 0, isCurrentlyActive: false);
        Assert(!tracker.ObserveNonTrigger(1000, detector.LastDiagnostics, maxGapMs, out _, out bool expired0) && !expired0,
            "0 次折返单向移动不应触发准触发追踪");
        _ = detector.EvaluateMove(1060, -90, 0, isCurrentlyActive: false);
        Assert(detector.LastDiagnostics.Reversals == 1, $"1 次折返计数错误，实际={detector.LastDiagnostics.Reversals}");
        Assert(!tracker.ObserveNonTrigger(1060, detector.LastDiagnostics, maxGapMs, out _, out bool expired1) && !expired1,
            "1 次折返日常瞄准不应进入准触发追踪");
        Assert(!tracker.TryConsumeOnButtonDiscard(detector.LastDiagnostics, out _),
            "Reversals < 2 时按键清样不应输出诊断日志");

        // 2. 3 次折返未触发（Normal 需 4 次）：精确记录最高峰值 Reversals=3 与原因 "折返不足"，延时满后一次性冲刷并清空
        detector.Reset();
        tracker.Clear();
        long t = 2000;
        foreach (int dx in new[] { 90, -90, 90, -90 })
        {
            var s = detector.EvaluateMove(t, dx, 0, isCurrentlyActive: false);
            Assert(s.Event == CursorShakeEvent.None, "3 次折返在 Normal 档不应触发");
            _ = tracker.ObserveNonTrigger(t, detector.LastDiagnostics, maxGapMs, out _, out bool exp);
            Assert(!exp, "连续晃动中途不应提前过期冲刷");
            t += 60;
        }
        long lastMoveMs = t - 60;
        Assert(tracker.HasPending && tracker.PendingPeak.Reversals == 3,
            $"应暂存最高折返峰值 3，实际 HasPending={tracker.HasPending}, Reversals={tracker.PendingPeak.Reversals}");
        Assert(tracker.PendingPeak.FormatFailureReasons() == "折返不足",
            $"未达标原因应为『折返不足』，实际={tracker.PendingPeak.FormatFailureReasons()}");
        Assert(!tracker.TryFlushIfIdle(lastMoveMs + 100, flushDelayMs: 240, out _),
            "未达冲刷延时前不得提前吐出准触发日志");
        Assert(tracker.TryFlushIfIdle(lastMoveMs + 240, flushDelayMs: 240, out var flushedPeak),
            "停晃满冲刷延时后应一次性吐出准触发峰值");
        Assert(flushedPeak.Reversals == 3 && flushedPeak.AxisName == "X",
            $"冲刷峰值字段错误: Axis={flushedPeak.AxisName}, Reversals={flushedPeak.Reversals}");
        Assert(!tracker.TryFlushIfIdle(lastMoveMs + 500, flushDelayMs: 240, out _),
            "冲刷后必须清空，绝不重复刷日志");

        // 3. 完整 4 次折返成功触发时清除暂存峰值，确保不输出误导性“未触发”噪音
        detector.Reset();
        tracker.Clear();
        t = 4000;
        bool triggered = false;
        foreach (int dx in new[] { 100, -100, 100, -100, 100 })
        {
            var s = detector.EvaluateMove(t, dx, 0, isCurrentlyActive: false);
            if (s.Event == CursorShakeEvent.Triggered)
            {
                triggered = true;
                tracker.Clear();
                Assert(detector.LastDiagnostics.Passed && detector.LastDiagnostics.Reversals >= 4,
                    "触发成功时 LastDiagnostics 应标记 Passed 且保留精确折返数");
            }
            else
            {
                _ = tracker.ObserveNonTrigger(t, detector.LastDiagnostics, maxGapMs, out _, out _);
            }
            t += 55;
        }
        Assert(triggered, "完整 5 段标准晃动应触发成功");
        Assert(!tracker.HasPending && !tracker.TryFlushIfIdle(t + 500, flushDelayMs: 240, out _),
            "触发成功后绝不能再残留或冲刷出未触发噪音日志");

        // 4. 已消费折返(AlreadyConsumed)与冷却期(InCooldown)不得污染准触发追踪
        _ = detector.EvaluateMove(t, 1, 0, isCurrentlyActive: false);
        Assert((detector.LastDiagnostics.FailureFlags & CursorShakeFailureFlags.AlreadyConsumed) != 0,
            "已消费折返后微移应标记 AlreadyConsumed");
        Assert(!tracker.ObserveNonTrigger(t, detector.LastDiagnostics, maxGapMs, out _, out _),
            "AlreadyConsumed 不得进入准触发追踪");

        detector.NotifyShrinkCompleted(t + 50);
        _ = detector.EvaluateMove(t + 80, 120, 0, isCurrentlyActive: false);
        Assert((detector.LastDiagnostics.FailureFlags & CursorShakeFailureFlags.InCooldown) != 0,
            "冷却期内评估应标记 InCooldown");
        Assert(!tracker.ObserveNonTrigger(t + 80, detector.LastDiagnostics, maxGapMs, out _, out _),
            "InCooldown 不得进入准触发追踪");

        // 5. 晃动累计 >= 2 次折返时按键清样应精确吐出峰值并清空；若停顿超 MaxGapMs 再起新晃动应先吐出上一次失败峰值
        detector.Reset();
        tracker.Clear();
        _ = detector.EvaluateMove(6000, 95, 0, isCurrentlyActive: false);
        _ = tracker.ObserveNonTrigger(6000, detector.LastDiagnostics, maxGapMs, out _, out _);
        _ = detector.EvaluateMove(6055, -95, 0, isCurrentlyActive: false);
        _ = tracker.ObserveNonTrigger(6055, detector.LastDiagnostics, maxGapMs, out _, out _);
        _ = detector.EvaluateMove(6110, 95, 0, isCurrentlyActive: false);
        _ = tracker.ObserveNonTrigger(6110, detector.LastDiagnostics, maxGapMs, out _, out _);
        Assert(tracker.TryConsumeOnButtonDiscard(detector.LastDiagnostics, out var btnPeak) && btnPeak.Reversals == 2,
            $"按键清样应捕获 Reversals=2 的准触发峰值，实际={btnPeak.Reversals}");
        Assert(!tracker.HasPending, "按键清样消费后应立即清空缓存");

        detector.Reset();
        _ = detector.EvaluateMove(7000, 95, 0, isCurrentlyActive: false);
        _ = detector.EvaluateMove(7055, -95, 0, isCurrentlyActive: false);
        _ = detector.EvaluateMove(7110, 95, 0, isCurrentlyActive: false);
        _ = tracker.ObserveNonTrigger(7110, detector.LastDiagnostics, maxGapMs, out _, out _);
        // 间隔 200ms (> MaxGapMs=175ms) 启动新一轮移动 -> 应先吐出上一轮失败峰值
        _ = detector.EvaluateMove(7310, 50, 0, isCurrentlyActive: false);
        _ = tracker.ObserveNonTrigger(7310, detector.LastDiagnostics, maxGapMs, out var expiredAttempt, out bool hasExpired);
        Assert(hasExpired && expiredAttempt.Reversals == 2,
            $"跨 MaxGapMs 启动新一轮晃动前应先吐出上一轮未触发峰值，实际 hasExpired={hasExpired}, Reversals={expiredAttempt.Reversals}");
    }

    private static void C38_HighEnergyTwoRoundTripShakeTriggersNormalWithoutFalseOfficeTriggers()
    {
        // 场景 A：复现真实日志 09:52:40.127——“左右快晃两下”（4 段 = 3 次折返，每段 ±350 DIP，约 320ms 完成，振荡 1400 DIP，速度 > 3500 DIP/s）
        // 在 Normal 档必须首晃即触发，不再被 3/4 折返一刀切误拒
        var normalFast = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool fastTriggered = FeedContinuousSegmentedShake(
            normalFast,
            startMs: 1000,
            segmentMs: 80,
            stepMs: 8,
            segmentLengths: [350, -350, 350, -350]);
        Assert(fastTriggered,
            $"Normal 档高能量 2 来回快晃（3 折返、振荡>=600、速度>=1672）必须首晃即触发，实际={normalFast.LastDiagnostics.FormatFailureReasons()}");

        // 场景 B：真实日常办公 3 折返上限（振荡 ~420 DIP，速度 ~850 DIP/s）-> Normal 档仍严格拦截，绝不误触
        var normalOffice = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool officeTriggered = FeedContinuousSegmentedShake(
            normalOffice,
            startMs: 2000,
            segmentMs: 120,
            stepMs: 8,
            segmentLengths: [105, -105, 105, -105]);
        Assert(!officeTriggered, "Normal 档日常办公级别 3 折返（~420 DIP / ~875 DIP/s）绝不能误触发");

        // 场景 C：硬底线——任意速度的 2 次折返（仅 1 个来回，3 段 × 400 DIP）在三档均绝不误触
        foreach (var sens in new[] { CursorShakeSensitivity.High, CursorShakeSensitivity.Normal, CursorShakeSensitivity.Low })
        {
            var d = new CursorShakeDetector(sens);
            bool twoRevHit = FeedContinuousSegmentedShake(d, startMs: 3000, segmentMs: 50, stepMs: 8, segmentLengths: [400, -400, 400]);
            Assert(!twoRevHit, $"[{sens}] 仅 2 次折返无论多快都绝不能误触发");
        }

        // 场景 D：单向大甩 + 小幅回摆 3 折返（不对称）-> Normal 档绝不误触
        var normalAsym = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        bool asymTriggered = FeedContinuousSegmentedShake(
            normalAsym,
            startMs: 4000,
            segmentMs: 60,
            stepMs: 8,
            segmentLengths: [900, -100, 100, -100]);
        Assert(!asymTriggered, "单向大甩配小幅 3 折返回摆绝不能走高能量直通误触");

        // 场景 E：低噪音准触发过滤——慢速日常 2 折返（osc~140, speed~320）不进准触发追踪，避免刷屏 app.log
        var noiseDetector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        var tracker = new CursorShakeNearMissTracker();
        _ = FeedContinuousSegmentedShake(noiseDetector, startMs: 5000, segmentMs: 140, stepMs: 8, segmentLengths: [70, -70, 70]);
        Assert(noiseDetector.LastDiagnostics.Reversals == 2, $"前置条件应为 2 折返，实际={noiseDetector.LastDiagnostics.Reversals}");
        Assert(!tracker.ObserveNonTrigger(5420, noiseDetector.LastDiagnostics, noiseDetector.Parameters.MaxGapMs, out _, out _),
            "低速小幅日常 2 折返应被准触发噪音过滤器忽略");
    }

    private static void C39_ConsecutiveShakesAcrossNormalShrinkNeverAlternateFail()
    {
        // 复现真实用户 09:22:43~09:22:55 “第1次失败、第2次成功、第3次失败、第4次成功” 奇偶交替场景：
        // 模拟协调器完整状态机：触发 -> Holding(300ms) -> 进入 Shrinking 清旧样 -> 缩回尾段/刚缩回即开始下一次同等 5 段晃动
        var detector = new CursorShakeDetector(CursorShakeSensitivity.Normal);
        var animator = new CursorMagnifierAnimator { TargetScale = 5.0 };

        long nowMs = 1000;
        int successCount = 0;

        for (int round = 0; round < 4; round++)
        {
            bool roundTriggered = false;
            int[] strokes = [110, -110, 110, -110, 110];
            foreach (int totalDx in strokes)
            {
                double emitted = 0.0;
                const int steps = 8; // 8 * 8ms = 64ms/段
                for (int step = 1; step <= steps; step++)
                {
                    // 按新协调器逻辑推进动画：仅在进入 Shrinking 时清旧样，正常缩回结束(JustHidden)不清空新起样本也不叠加 180ms 冷却
                    if (animator.IsVisible)
                    {
                        bool wasAcceptingKeepAlive = animator.IsAcceptingKeepAlive;
                        var frame = animator.Update(nowMs);
                        if ((frame.JustHidden || frame.Phase == CursorMagnifierPhase.Hidden) && wasAcceptingKeepAlive)
                        {
                            detector.DiscardSamples();
                        }
                        else if (wasAcceptingKeepAlive && frame.Phase == CursorMagnifierPhase.Shrinking)
                        {
                            detector.DiscardSamples();
                        }
                    }

                    double target = totalDx * (0.5 - 0.5 * Math.Cos(Math.PI * step / steps));
                    int dx = (int)Math.Round(target - emitted);
                    emitted += dx;
                    if (dx != 0)
                    {
                        var sample = detector.EvaluateMove(nowMs, dx, 0, animator.IsAcceptingKeepAlive);
                        if (sample.Event == CursorShakeEvent.Triggered)
                        {
                            animator.TriggerShake(nowMs, sample.Intensity);
                            roundTriggered = true;
                        }
                        else if (sample.Event == CursorShakeEvent.KeepAlive)
                        {
                            animator.ExtendHold(nowMs, sample.Intensity);
                        }
                    }
                    nowMs += 8;
                }
            }

            Assert(roundTriggered, $"第 {round + 1} 轮同等幅度晃动必须稳定触发，绝不能出现奇偶交替漏触发");
            successCount++;

            // 模拟推进到正常缩回尾段（round=0 停在缩回完成前 64ms 立即开晃，round=1/2 停在刚缩回后 24ms/48ms 立即开晃）
            long holdEnd = animator.HoldUntilMs;
            long targetNextStart = round switch
            {
                0 => holdEnd + CursorMagnifierAnimator.NormalShrinkDurationMs - 64, // 缩回尾段起手，跨 JustHidden
                1 => holdEnd + CursorMagnifierAnimator.NormalShrinkDurationMs + 24, // 刚缩回 24ms 立即再晃（旧 180ms 冷却必吞首段）
                _ => holdEnd + CursorMagnifierAnimator.NormalShrinkDurationMs + 48
            };

            while (nowMs < targetNextStart)
            {
                if (animator.IsVisible)
                {
                    bool wasAcceptingKeepAlive = animator.IsAcceptingKeepAlive;
                    var frame = animator.Update(nowMs);
                    if ((frame.JustHidden || frame.Phase == CursorMagnifierPhase.Hidden) && wasAcceptingKeepAlive)
                    {
                        detector.DiscardSamples();
                    }
                    else if (wasAcceptingKeepAlive && frame.Phase == CursorMagnifierPhase.Shrinking)
                    {
                        detector.DiscardSamples();
                    }
                }
                nowMs += 8;
            }
        }

        Assert(successCount == 4, $"连续 4 轮同等晃动必须 4/4 全部触发，实际={successCount}");
    }
}
#endif
