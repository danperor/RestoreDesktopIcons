#if DEBUG
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using Windows.Win32.System.RemoteDesktop;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 智能离席锁屏 / 退避机制 / 20s 信任窗与警戒 / 毛玻璃每秒自动核验 / 防绕过安全逻辑 自动化自测套件。
/// 直接驱动生产态 SmartLockService.ProcessMonitorTickAsync 与真实状态机代码，仅替换时钟、键鼠 Tick 与摄像头回调边界，
/// 确保测试行为与真实运行时 100% 一致，且绝不触碰真实磁盘设置、历史记录、真实摄像头与真实系统锁屏。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
internal static class SmartLockStateMachineTests
{
    private sealed class FakeSmartLockHarness
    {
        public DateTime UtcNow { get; set; } = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
        public uint TickMs { get; set; } = 1_000_000;
        public uint LastInputTickMs { get; set; } = 1_000_000;

        public bool OwnerModelAvailable { get; set; } = true;
        public int EnrolledSampleCount { get; set; } = 3;
        public bool? SimulatedOsSessionLocked { get; set; }

        public bool CurtainActive { get; private set; }
        public bool CurtainHoldingForLock { get; private set; }
        public int CurtainShowCountdownCalls { get; private set; }
        public int ShowCurtainVerifyingCalls { get; private set; }
        public int CurtainUpdateCalls { get; private set; }
        public int CurtainDismissCalls { get; private set; }
        public string? LastCurtainHint { get; private set; }
        public int LastRequestedDelayMs { get; private set; }
        private TaskCompletionSource<bool>? _wakeDelayTcs;

        public int LockCallCount { get; private set; }
        public bool LockReturnValue { get; set; } = true;
        public int DetectPresenceCallCount { get; private set; }
        public int MonitorCountdownCallCount { get; private set; }
        public List<(string Scene, double Sim)> CapturedEvidence { get; } = [];

        public Func<bool, double, bool, CancellationToken, Task<FaceDetectionResult>>? OnDetectPresence { get; set; }
        public Func<DateTime, bool, double, bool, double, int, SemaphoreSlim?, Action<CountdownPollUpdate>?, CancellationToken, Task<CountdownMonitorResult>>? OnMonitorCountdown { get; set; }
        public Action<Action>? DispatchToUiOverride { get; set; }

        public SmartLockRuntimeHooks BuildHooks() => new()
        {
            UtcNow = () => UtcNow,
            TickCount = () => TickMs,
            DelayAsync = (ms, ct) =>
            {
                LastRequestedDelayMs = ms;
                var tcs = new TaskCompletionSource<bool>();
                _wakeDelayTcs = tcs;
                if (ct.CanBeCanceled)
                {
                    var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                    _ = tcs.Task.ContinueWith(
                        _ => reg.Dispose(),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                return tcs.Task;
            },
            TryGetLastInputTick = (out uint tick) =>
            {
                tick = LastInputTickMs;
                return true;
            },
            QueryIsSessionLocked = () => SimulatedOsSessionLocked,
            IsOwnerModelAvailable = () => OwnerModelAvailable,
            GetEnrolledSampleCount = () => EnrolledSampleCount,
            DetectPresenceAsync = (dev, preview, ct, verifyOwner, threshold, captureEv) =>
            {
                DetectPresenceCallCount++;
                if (OnDetectPresence != null)
                {
                    return OnDetectPresence(verifyOwner, threshold, captureEv, ct);
                }
                return Task.FromResult(MakeNoFaceResult(verifyOwner));
            },
            MonitorPresenceUntilDeadlineAsync = (deadline, dev, verifyOwner, threshold, captureEv, maxSim, pollMs, sig, onUpdate, ct) =>
            {
                MonitorCountdownCallCount++;
                if (OnMonitorCountdown != null)
                {
                    return OnMonitorCountdown(deadline, verifyOwner, threshold, captureEv, maxSim, pollMs, sig, onUpdate, ct);
                }
                return Task.FromResult(new CountdownMonitorResult
                {
                    CompletedByDeadline = true,
                    FinalResult = MakeNoFaceResult(verifyOwner)
                });
            },
            LockWorkStation = () =>
            {
                LockCallCount++;
                return LockReturnValue;
            },
            IsCurtainActive = () => CurtainActive,
            IsCurtainHoldingForLock = () => CurtainHoldingForLock,
            ShowCurtainCountdown = (_, _, _, hint) =>
            {
                CurtainActive = true;
                CurtainHoldingForLock = false;
                CurtainShowCountdownCalls++;
                LastCurtainHint = hint;
            },
            UpdateCurtainCountdown = (_, hint) =>
            {
                CurtainUpdateCalls++;
                if (!string.IsNullOrWhiteSpace(hint)) LastCurtainHint = hint;
            },
            ShowCurtainVerifying = (_, _, _) =>
            {
                CurtainActive = true;
                CurtainHoldingForLock = false;
                ShowCurtainVerifyingCalls++;
            },
            HoldCurtainUntilSystemLocked = () =>
            {
                if (CurtainActive) CurtainHoldingForLock = true;
            },
            DismissCurtainWithFade = () =>
            {
                if (CurtainActive)
                {
                    CurtainActive = false;
                    CurtainHoldingForLock = false;
                    CurtainDismissCalls++;
                }
            },
            ForceCloseCurtainImmediate = () =>
            {
                CurtainActive = false;
                CurtainHoldingForLock = false;
            },
            SuppressBannerWindow = true,
            DispatchToUi = action =>
            {
                if (DispatchToUiOverride != null) DispatchToUiOverride(action);
                else action();
            },
            PersistSettingsAndHistoryToDisk = false,
            CaptureIntruderEvidence = (_, scene, sim, _) => CapturedEvidence.Add((scene, sim))
        };

        public void AdvanceSeconds(double seconds)
        {
            UtcNow = UtcNow.AddSeconds(seconds);
            TickMs = unchecked(TickMs + (uint)Math.Round(seconds * 1000.0));
        }

        public void AdvanceMilliseconds(int ms)
        {
            UtcNow = UtcNow.AddMilliseconds(ms);
            TickMs = unchecked(TickMs + (uint)ms);
        }

        public void SimulateUserInputNow()
        {
            LastInputTickMs = TickMs;
        }

        public void TriggerWakeCurtainDelay()
        {
            var tcs = _wakeDelayTcs;
            if (tcs == null) return;
            // 在无 SynchronizationContext 的线程池线程完成 tcs，使 ShowWakeCurtainAfterDelayAsync 的 ConfigureAwait(false) 延续同步内联执行完毕，
            // 且主测试线程通过 GetResult 等待而不经由已被外层 RunAllAsync().GetResult() 阻塞的 WPF Dispatcher。
            Task.Run(() => tcs.TrySetResult(true)).GetAwaiter().GetResult();
        }
    }

    private static AppSettingsModel CreateOwnerSettings(
        int idleSec = 60,
        int recheckSec = 120,
        int alertSec = 20,
        int countdownSec = 5,
        bool ownerVerify = true,
        bool wakeVerify = true,
        bool privacyCurtain = true,
        bool strictNoFace = false,
        bool intruderCapture = true,
        int maxBackoffSec = 240) => new()
    {
        SmartLockEnabled = true,
        SmartLockIdleSeconds = idleSec,
        SmartLockRecheckSeconds = recheckSec,
        SmartLockMaxRecheckBackoffSeconds = maxBackoffSec,
        SmartLockInputAlertIdleSeconds = alertSec,
        SmartLockCountdownSeconds = countdownSec,
        SmartLockOwnerVerifyEnabled = ownerVerify,
        SmartLockVerifyOnInputAfterIdle = wakeVerify,
        SmartLockOwnerSimilarityThreshold = 0.45,
        SmartLockPrivacyCurtainEnabled = privacyCurtain,
        SmartLockStrictNoFaceOnInput = strictNoFace,
        SmartLockIntruderCaptureEnabled = intruderCapture
    };

    private static FaceDetectionResult MakeOwnerResult(double sim = 0.78, int faceCount = 1, long elapsedMs = 180) => new()
    {
        IsSuccess = true,
        UsedOwnerVerification = true,
        FaceCount = faceCount,
        IsOwnerMatched = true,
        IsStrangerDetected = false,
        BestOwnerSimilarity = sim,
        ElapsedMilliseconds = elapsedMs
    };

    private static FaceDetectionResult MakeStrangerResult(double sim = 0.09, bool withEvidence = true) => new()
    {
        IsSuccess = true,
        UsedOwnerVerification = true,
        FaceCount = 1,
        IsOwnerMatched = false,
        IsStrangerDetected = true,
        BestOwnerSimilarity = sim,
        ElapsedMilliseconds = 210,
        StrangerEvidence = withEvidence
            ? new StrangerEvidenceFrame(new byte[4 * 4 * 4], 4, 4, [])
            : null
    };

    private static FaceDetectionResult MakeNoFaceResult(bool ownerMode = true) => new()
    {
        IsSuccess = true,
        UsedOwnerVerification = ownerMode,
        FaceCount = 0,
        IsOwnerMatched = false,
        IsStrangerDetected = false,
        BestOwnerSimilarity = -1.0,
        ElapsedMilliseconds = 160
    };

    private static FaceDetectionResult MakeBasicFaceResult(int faceCount = 1) => new()
    {
        IsSuccess = true,
        UsedOwnerVerification = false,
        FaceCount = faceCount,
        ElapsedMilliseconds = 120
    };

    private static FaceDetectionResult MakeObstructedResult() => new()
    {
        IsSuccess = false,
        IsCameraObstructed = true,
        UsedOwnerVerification = true,
        AverageLuminance = 1,
        Message = "摄像头画面为纯黑/全遮挡"
    };

    private static FaceDetectionResult MakeDeviceErrorResult() => new()
    {
        IsSuccess = false,
        IsCameraObstructed = false,
        IsCameraHardwareMissing = false,
        UsedOwnerVerification = true,
        Message = "摄像头抽帧失败: 媒体类型不受支持"
    };

    private static FaceDetectionResult MakeCameraBusyResult() => new()
    {
        IsSuccess = false,
        IsCameraBusy = true,
        UsedOwnerVerification = true,
        Message = "摄像头正被其他应用独占占用"
    };

    private static FaceDetectionResult MakeHardwareMissingResult() => new()
    {
        IsSuccess = false,
        IsCameraObstructed = false,
        IsCameraHardwareMissing = true,
        UsedOwnerVerification = true,
        Message = "未检测到任何摄像头硬件（设备可能已拔出或禁用）。"
    };

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"断言失败: {message}");
        }
    }

    public static async Task<(int Passed, int Failed, string Report)> RunAllAsync()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("T01_退避步长_连续2次独处认主后启动并封顶240s", T01_BackoffProgression_120To180To240CapAsync),
            ("T02_退避边界_默认60s阶梯_默认300s不缩短_基础模式不退避", T02_BackoffEdgeCases_Base60_Base300_BasicModeAsync),
            ("T03_同框多脸_暂停退避重置默认且不授予20s信任窗", T03_MultiNearFaces_ResetsBackoff_AndKeepsAlertArmedAsync),
            ("T04_退避归零全覆盖_键鼠恢复_遮罩倒计时_锁屏解锁_睡眠唤醒_设备异常", T04_AllBackoffResetConditionsAsync),
            ("T05_20s统一信任窗_刚独处认主享同等20s免验_满20s即重入警戒", T05_Unified20sTrustWindow_AfterSoloOwnerVerifyAsync),
            ("T06_核心属性_警戒20s绝不退避_240s退避期间陌生人动键鼠瞬锁留证", T06_AlertNeverBacksOff_StrangerInstantLockedDuring240sBackoffAsync),
            ("T07_毛玻璃倒计时每秒自动核验_第2秒转头认主立即撤罩不等第5秒", T07_Curtain1sAutoVerify_OwnerRecoversAtSecond2Async),
            ("T08_防绕过与安全加固_倒计时期间陌生人晃鼠标不归零空闲_禁改配置_触发瞬锁", T08_CountdownSecurity_StrangerShakeNoIdleReset_NoConfigBypass_InstantLockAsync),
            ("T09_毛玻璃倒计时超时兜底_被动陌生人留证落盘_流不可用超时直锁_基础模式1秒回座", T09_CurtainDeadlineAndFallbackAndBasicModeAsync),
            ("T10_镜头遮挡防绕过_标准模式起5s遮罩核验_严格模式直接瞬锁", T10_CameraObstructedOnWakeInput_CannotBypassAsync),
            ("T11_实时运行态快照与时间轴状态一致性全流程校验", T11_RuntimeSnapshotConsistencyAcrossFullLifecycleAsync),
            ("T12_倒计时交互细节_按钮立即插队信号_450ms惯性排队不丢事件", T12_CountdownButtonClickAndHandInertiaQueueAsync),
            ("T13_安全加固_警戒态250ms抢点绕过全封堵_停用改阈值清日志立即拉起验主瞬锁", T13_AlertArmed250msRaceBypassBlockedAndVerifiedImmediatelyAsync),
            ("T14_安全加固_物理拔出USB摄像头防绕过_同时保持视频通话独占不误锁", T14_HardwareMissingBypassBlocked_VideoCallBusyPreservedAsync),
            ("T15_状态机边界_警戒验主未通过不提前归零空闲_清空样本自动归零退避", T15_WakeVerifyNoPrematureIdleReset_And_ProfileClearResetsBackoffAsync),
            ("T16_竞态修复_跨线程异步调度拦截警戒点击时不提前吞掉输入Tick防降级为普通巡检", T16_DeferredTriggerImmediateVerify_DoesNotEatInputTickBeforeMonitorTickAsync),
            ("T17_边界修复_留证元数据防错配_断流回退文案刷新_多脸信任倒数防负无穷溢出_基础模式取消发StateChanged", T17_EvidenceConsistency_StreamFallbackHint_MultiFaceStatusOverflow_BasicCancelEventAsync),
            ("T18_场景策略预设_三档原子切换_自定义自动识别_警戒待验防绕过拦截", T18_ScenePresets_AtomicApply_CustomDetect_AntiBypassAsync),
            ("T19_全可配置退避上限_关闭0s_高上限600s平滑×1.5_运行中收紧上限立即重排_首检大于上限无异常", T19_ConfigurableMaxBackoff_Zero_600s_DynamicTighten_IdleGtCapAsync),
            ("T20_自定义策略槽位_记忆保存_预设与自定义往返恢复_重启还原_警戒防绕过", T20_CustomPresetSlot_Memory_Restore_Reload_AntiBypassAsync),
            ("T21_锁屏幽灵循环修复_已锁屏启动禁巡检_锁屏输密码不抢镜头_事件漏发自愈", T21_SessionLockGhostLoopFix_StartLocked_NoUnlockCameraSteal_AutoHealAsync),
            ("T22_侧脸未确认与真陌生人分流_不污染留证相册_多脸唤醒不留免验窗_WTS接口校验", T22_SidePoseVsTrueStranger_NoFalseIntruderAlbum_MultiFaceWakeTrustAsync),
            ("T23_摄像头普通故障_持续异常进入倒计时并到期安全锁屏", T23_CameraFailureSafety_PersistentFailureLocksAsync),
            ("T24_摄像头普通故障_零倒计时立即锁屏与短暂故障恢复", T24_CameraFailureSafety_ZeroCountdownAndRecoveryAsync),
            ("T25_摄像头确认外部占用_保持退避复检且不误锁", T25_CameraFailureSafety_KnownBusyRetriesWithoutLockAsync),
            ("T26_定时巡检未预期异常_限时截止锁屏与零倒计时立即锁屏", T26_UnexpectedCameraException_SafetyDeadlineAsync),
            ("T27_手动拍照无框原图落盘_自动建目录_防重名覆盖与无标注像素校验", T27_ManualCleanPhotoSave_NoFaceBoxesAndUniqueFileNamesAsync),
            ("T28_启动规范化_旧配置永久关闭与配置损坏回退均强制进入Guarding", T28_StartupNormalization_LegacyDisabledOrCorruptedConfigAlwaysGuardingAsync),
            ("T29_限时暂停_暂停期间不巡检不拍照不自动锁屏_手动测试锁屏仍可用", T29_PausedStopsAllDetectionButManualLockStillWorksAsync),
            ("T30_到期必恢复_未到期不提前恢复_恢复后检测链路正常且不瞬间锁屏", T30_AutoExpiredResumesGuardingAndDetectionPipelineAsync),
            ("T31_重复暂停覆盖重新计时_手动恢复立即生效且重复恢复幂等", T31_RepeatedPauseOverridesDeadlineAndManualResumeIdempotentAsync),
            ("T32_认主待验拒绝暂停_警戒待验与在途认主巡检均拦截_验主通过后允许", T32_PauseRejectedDuringOwnerVerificationPendingAsync),
            ("T33_重启与崩溃重启语义_暂停只存内存绝不持久化_重启即Guarding", T33_RestartAndCrashRestartNeverRestorePauseAsync),
            ("T34_异常时间路径_休眠跨期首个有效Tick恢复_系统改时不篡改截止时刻", T34_SleepAcrossDeadlineAndSystemClockChangeAsync),
            ("T35_暂停时在途摄像头异步结果作废_不倒计时不锁屏_到期链路自愈", T35_InflightCameraResultInvalidatedByPauseAsync),
            ("T36_暂停时长边界钳制_无永久暂停_守护心跳快照契约与主循环假活自检", T36_PauseDurationClampingAndGuardStatusContractAsync),
            ("T37_摄像头占用与硬件失效只进入退化_绝不永久关闭_恢复后退化清除", T37_CameraDegradationNeverBecomesPermanentDisableAsync),
            ("T38_唯一迁移入口合法性矩阵_关闭中_非法状态_非法触发源_待验拦截_到期门控", T38_UniqueTransitionEntryValidationMatrixAsync),
            ("T39_离线守护暂停时长全档位到期恢复矩阵_精确截止_未到期不恢复_恰好到期即恢复_重设不累加", T39_PauseDurationDeadlineRecoveryMatrixAsync),
            ("T40_轨道一动键鼠自适应延迟遮罩_500至1500ms边界_快路径零遮罩_慢路径弹罩与防卡死", T40_WakeInput_AdaptiveDelayCurtain_Bounds500To1500_FastZeroCurtain_SlowShieldAndCleanupAsync),
            ("T41_轨道二没动键鼠定时巡检_真陌生人瞬罩瞬锁_疑似非主人弹罩_暗光侧脸静默与盾牌翻转", T41_ScheduledHandsOff_StrangerInstantCurtain_SidePoseSilentAndShieldFlipAsync),
            ("T42_静默复核期间升级路径_发现陌生人_有人动鼠标_超时锁屏前防闪屏遮罩", T42_SilentScheduledCountdown_EscalatesToCurtainOnStrangerOrInputOrDeadlineAsync),
            ("T43_跨轨即时升级_自适应500至1500ms硬封顶弹罩与暂停到期验主日志", T43_CrossTrackEscalation_MouseInputDuringSlowScheduledOwnerCheckShowsCurtainAsync),
            ("T44_严格模式动键鼠0人脸_开遮罩3秒遮屏复核绝不豁免_认主撤罩_超时必锁_无遮罩瞬锁", T44_StrictNoFaceOnWakeInput_CurtainEnabledShielded3sReview_NoCurtainInstantLockAsync),
            ("T45_摄像头异常死帧识别与冷启动独占重试策略_纯绿过曝冻结全覆盖且不抢占外部通话", T45_CameraAnomalyDetection_UniformDeadFrozenAndColdStartRetryPolicyAsync)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"SmartLock 状态机与安全逻辑自测报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine("============================================================");

        try
        {
            foreach (var (name, run) in tests)
            {
                try
                {
                    await run();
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
        }
        finally
        {
            SmartLockService.RestoreProductionHooks();
        }

        sb.AppendLine("------------------------------------------------------------");
        sb.AppendLine($"总计: {tests.Length} 项 | 通过: {passed} | 失败: {failed}");
        sb.AppendLine("============================================================");
        return (passed, failed, sb.ToString());
    }

    private static async Task T01_BackoffProgression_120To180To240CapAsync()
    {
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult(sim: 0.81, faceCount: 1))
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, alertSec: 20));

        // 59s 不触发首检
        h.AdvanceSeconds(59);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 0, "59s 不应触发首次巡检");

        // 60s -> 第 1 次独处认主：保持默认 120s，不退避
        h.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 1, "60s 应触发第 1 次定时巡检");
        var s1 = SmartLockService.GetRuntimeSnapshot();
        Assert(s1.Phase == SmartLockMonitorPhase.InPresenceHolding, "第 1 次认主后应进入 InPresenceHolding");
        Assert(s1.ConsecutiveSoloOwnerConfirmations == 1, $"期望连续确认 1 次，实际 {s1.ConsecutiveSoloOwnerConfirmations}");
        Assert(!s1.IsRecheckBackoffActive, "仅确认 1 次不应进入退避");
        Assert(s1.DefaultRecheckIntervalSeconds == 120 && s1.EffectiveRecheckIntervalSeconds == 120, "第 1 次确认后默认与生效间隔均应为 120s");
        Assert(s1.SecondsUntilNextScheduledCheck == 120, $"第 1 次确认后应 120s 后复检，实际 {s1.SecondsUntilNextScheduledCheck}s");

        // 179s 未到复检；180s -> 连续第 2 次独处认主：启动退避 120 -> 180s
        h.AdvanceSeconds(119);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 1, "179s 不应提前复检");
        h.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 2, "180s 应触发第 2 次定时复检");
        var s2 = SmartLockService.GetRuntimeSnapshot();
        Assert(s2.ConsecutiveSoloOwnerConfirmations == 2, "应记录连续第 2 次确认");
        Assert(s2.IsRecheckBackoffActive, "连续 2 次确认主人后应启用退避");
        Assert(s2.DefaultRecheckIntervalSeconds == 120, "默认复检间隔仍应保持 120s");
        Assert(s2.EffectiveRecheckIntervalSeconds == 180, $"第 2 次确认后退避步长应为 180s，实际 {s2.EffectiveRecheckIntervalSeconds}s");
        Assert(s2.SecondsUntilNextScheduledCheck == 180, $"下次复检应为 180s 后，实际 {s2.SecondsUntilNextScheduledCheck}s");

        // +180s (360s) -> 第 3 次独处认主：步进至 240s 封顶
        h.AdvanceSeconds(180);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 3, "360s 应触发第 3 次定时复检");
        var s3 = SmartLockService.GetRuntimeSnapshot();
        Assert(s3.EffectiveRecheckIntervalSeconds == 240, $"第 3 次确认后应封顶 240s，实际 {s3.EffectiveRecheckIntervalSeconds}s");
        Assert(s3.DefaultRecheckIntervalSeconds == 120, "默认间隔应始终与退避后间隔区分");

        // +240s (600s) -> 第 4 次独处认主：仍死守 240s 上限
        h.AdvanceSeconds(240);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 4, "600s 应触发第 4 次定时复检");
        var s4 = SmartLockService.GetRuntimeSnapshot();
        Assert(s4.EffectiveRecheckIntervalSeconds == 240, $"退避不得超过 240s 上限，实际 {s4.EffectiveRecheckIntervalSeconds}s");
        Assert(h.LockCallCount == 0, "主人全程在岗不应锁屏");
    }

    private static async Task T02_BackoffEdgeCases_Base60_Base300_BasicModeAsync()
    {
        // A. 默认 60s 平滑 ×1.5 -> 60 -> 90 -> 135 -> 205 -> 240 -> 240
        var h1 = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult()) };
        SmartLockService.InstallTestHooksAndReset(h1.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 60, maxBackoffSec: 240));
        int[] expected60 = [60, 90, 135, 205, 240, 240];
        uint nextStep = 60;
        for (int i = 0; i < expected60.Length; i++)
        {
            h1.AdvanceSeconds(nextStep);
            await SmartLockService.ProcessMonitorTickAsync();
            var snap = SmartLockService.GetRuntimeSnapshot();
            Assert(snap.EffectiveRecheckIntervalSeconds == expected60[i], $"60s 基值平滑×1.5 第 {i + 1} 次应为 {expected60[i]}s，实际 {snap.EffectiveRecheckIntervalSeconds}s");
            nextStep = (uint)expected60[i];
        }

        // B. 默认 300s (>=240s) -> 不缩短、不标退避
        var h2 = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult()) };
        SmartLockService.InstallTestHooksAndReset(h2.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 300));
        h2.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        h2.AdvanceSeconds(300);
        await SmartLockService.ProcessMonitorTickAsync();
        var s300 = SmartLockService.GetRuntimeSnapshot();
        Assert(s300.EffectiveRecheckIntervalSeconds == 300 && !s300.IsRecheckBackoffActive, "默认 300s 不应被压缩到 240s");

        // C. 基础模式（非认主）-> 固定不退避
        var h3 = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeBasicFaceResult()) };
        SmartLockService.InstallTestHooksAndReset(h3.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 60, ownerVerify: false));
        h3.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        h3.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        var sBasic = SmartLockService.GetRuntimeSnapshot();
        Assert(sBasic.EffectiveRecheckIntervalSeconds == 60 && !sBasic.IsRecheckBackoffActive, "基础模式不应启用在岗退避");
    }

    private static async Task T03_MultiNearFaces_ResetsBackoff_AndKeepsAlertArmedAsync()
    {
        var responses = new Queue<FaceDetectionResult>(
        [
            MakeOwnerResult(0.80, faceCount: 1), // 60s: 第1次独处 -> 120s
            MakeOwnerResult(0.82, faceCount: 1), // 180s: 第2次独处 -> 退避至 180s
            MakeOwnerResult(0.79, faceCount: 2), // 360s: 同框2张近距人脸 -> 暂停退避归零至 120s + 不授予20s信任窗
            MakeStrangerResult(0.08)             // 365s: 5秒后旁人动鼠标 -> 必须立刻验主并瞬锁！
        ]);

        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(responses.Dequeue())
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, alertSec: 20));

        h.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        h.AdvanceSeconds(120);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.GetRuntimeSnapshot().EffectiveRecheckIntervalSeconds == 180, "第 2 次独处后应已退避至 180s");

        // 第 3 次同框检测到 2 张近距人脸
        h.AdvanceSeconds(180);
        await SmartLockService.ProcessMonitorTickAsync();
        var snapMulti = SmartLockService.GetRuntimeSnapshot();
        Assert(!snapMulti.IsRecheckBackoffActive, "同框多脸必须暂停退避");
        Assert(snapMulti.ConsecutiveSoloOwnerConfirmations == 0, "同框多脸必须归零连续独处计数");
        Assert(snapMulti.EffectiveRecheckIntervalSeconds == 120, "同框多脸必须重置回默认 120s");
        Assert(snapMulti.LastPresenceHadMultiNearFaces, "应标记多脸暂停退避状态供 UI 展示");
        Assert(snapMulti.IsWakeInputAlertArmed, "安全加固：同框多脸绝不授予 20s 信任免验期，警戒必须保持武装");
        Assert(!snapMulti.IsInPostCameraVerifyTrustWindow, "同框多脸不应进入摄像头认主信任期");

        // 仅 5 秒后旁人动鼠标：必须立刻触发验主并直接瞬锁
        h.AdvanceSeconds(5);
        h.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 4, "同框多脸后 5 秒动鼠标必须立即触发验主");
        Assert(h.LockCallCount == 1, "识别为非主人必须立即瞬锁");
        Assert(h.CapturedEvidence.Count == 1, "应留存非主人入侵证据");
    }

    private static async Task T04_AllBackoffResetConditionsAsync()
    {
        // A. 退避后动键鼠并验主通过 -> 归零
        var h = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult()) };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, alertSec: 20));
        h.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync();
        h.AdvanceSeconds(120); await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsRecheckBackoffActive, "A前置：应已进入退避");
        h.AdvanceSeconds(25); // 超过 20s 信任窗进入警戒
        h.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync(); // 触发动键鼠验主 -> 主人通过
        var afterWake = SmartLockService.GetRuntimeSnapshot();
        Assert(!afterWake.IsRecheckBackoffActive && afterWake.ConsecutiveSoloOwnerConfirmations == 0 && afterWake.Phase == SmartLockMonitorPhase.IdleWaiting,
            "动键鼠验主通过后必须归零退避并回到 IdleWaiting");

        // B. 退避后巡检低相似度进遮罩缓冲 -> 归零（即便倒计时内主人恢复也不继承旧退避）
        int callIdx = 0;
        h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) =>
            {
                callIdx++;
                return Task.FromResult(callIdx <= 2 ? MakeOwnerResult() : MakeStrangerResult(sim: 0.30));
            },
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByMatch = true,
                FinalResult = MakeOwnerResult(sim: 0.80)
            })
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, alertSec: 20));
        h.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync();
        h.AdvanceSeconds(120); await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsRecheckBackoffActive, "B前置：应已退避");
        h.AdvanceSeconds(180); await SmartLockService.ProcessMonitorTickAsync(); // 相似度 0.30 进遮罩缓冲
        Assert(SmartLockService.IsCountingDown && !SmartLockService.IsRecheckBackoffActive && SmartLockService.ConsecutiveSoloOwnerConfirmations == 0,
            "进入遮罩缓冲瞬间退避必须归零");
        h.AdvanceMilliseconds(250); await SmartLockService.ProcessMonitorTickAsync(); // 倒计时恢复
        Assert(!SmartLockService.IsCountingDown && SmartLockService.CurrentEffectiveRecheckIntervalSeconds == 120,
            "遮罩复核恢复后退避仍应为归零态");

        // C. 退避后离席倒计时 -> 归零
        int callIdxC = 0;
        h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) =>
            {
                callIdxC++;
                return Task.FromResult(callIdxC <= 2 ? MakeOwnerResult() : MakeNoFaceResult());
            },
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByMatch = true,
                FinalResult = MakeOwnerResult(sim: 0.83)
            })
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120));
        h.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync();
        h.AdvanceSeconds(120); await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsRecheckBackoffActive, "C前置：应已退避");
        h.AdvanceSeconds(180); await SmartLockService.ProcessMonitorTickAsync(); // 无人 -> 进离席倒计时
        Assert(SmartLockService.IsCountingDown && SmartLockService.ConsecutiveSoloOwnerConfirmations == 0, "进入离席倒计时退避必须归零");
        h.AdvanceMilliseconds(250); await SmartLockService.ProcessMonitorTickAsync(); // 倒计时内回座取消
        Assert(SmartLockService.CurrentEffectiveRecheckIntervalSeconds == 120 && !SmartLockService.IsRecheckBackoffActive,
            "离席倒计时取消后下次复检必须按默认 120s");

        // D. 锁屏/解锁 & E. 睡眠/唤醒 -> 归零
        h = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult()) };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120));
        h.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync();
        h.AdvanceSeconds(120); await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsRecheckBackoffActive, "D前置：应已退避");
        SmartLockService.HandleSessionSwitchCore(SessionSwitchReason.SessionLock);
        Assert(!SmartLockService.IsRecheckBackoffActive && SmartLockService.ConsecutiveSoloOwnerConfirmations == 0, "SessionLock 必须归零退避");
        SmartLockService.HandleSessionSwitchCore(SessionSwitchReason.SessionUnlock);
        Assert(!SmartLockService.IsRecheckBackoffActive && SmartLockService.CurrentIdleSeconds == 0, "SessionUnlock 后退避与空闲均归零");

        h.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync();
        h.AdvanceSeconds(120); await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsRecheckBackoffActive, "E前置：应已退避");
        SmartLockService.HandlePowerModeChangedCore(PowerModes.Suspend);
        Assert(!SmartLockService.IsRecheckBackoffActive && SmartLockService.ConsecutiveSoloOwnerConfirmations == 0, "Suspend 必须归零退避");
        SmartLockService.HandlePowerModeChangedCore(PowerModes.Resume);
        Assert(!SmartLockService.IsRecheckBackoffActive && SmartLockService.CurrentIdleSeconds == 0, "Resume 后退避与空闲均归零");

        // F. 摄像头设备异常 -> 归零退避并按默认间隔重试
        int callIdxF = 0;
        h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) =>
            {
                callIdxF++;
                return Task.FromResult(callIdxF <= 2 ? MakeOwnerResult() : MakeCameraBusyResult());
            }
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120));
        h.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync();
        h.AdvanceSeconds(120); await SmartLockService.ProcessMonitorTickAsync();
        h.AdvanceSeconds(180); await SmartLockService.ProcessMonitorTickAsync();
        var sErr = SmartLockService.GetRuntimeSnapshot();
        Assert(sErr.Phase == SmartLockMonitorPhase.RetryBackoff && !sErr.IsRecheckBackoffActive && sErr.SecondsUntilNextScheduledCheck == 120,
            "设备异常时必须归零退避并按默认 120s 后重试");
    }

    private static async Task T05_Unified20sTrustWindow_AfterSoloOwnerVerifyAsync()
    {
        var h = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult()) };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, alertSec: 20));

        // 60s 独处认主通过 -> 开启 20s 信任窗
        h.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 1, "60s 应完成首检");

        // +10s（距上次独处认主 10s < 20s）：应处于刚认主信任期
        h.AdvanceSeconds(10);
        await SmartLockService.ProcessMonitorTickAsync();
        var sTrust = SmartLockService.GetRuntimeSnapshot();
        Assert(sTrust.IsInPostCameraVerifyTrustWindow && !sTrust.IsWakeInputAlertArmed && sTrust.SecondsUntilWakeInputAlert == 10,
            $"认主后 10s 应处于信任期且余 10s，实际 Armed={sTrust.IsWakeInputAlertArmed}, Remain={sTrust.SecondsUntilWakeInputAlert}");

        // 在第 15s 动鼠标：享有与刚动键鼠同等的 20s 信任窗口 -> 0 摄像头唤醒，且归零退避回到 IdleWaiting
        h.AdvanceSeconds(5);
        h.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 1, "刚认主 15s 内动鼠标不应重复唤醒摄像头");
        var sAfterMove = SmartLockService.GetRuntimeSnapshot();
        Assert(sAfterMove.Phase == SmartLockMonitorPhase.IdleWaiting && sAfterMove.CurrentIdleSeconds == 0,
            "信任期内动鼠标应平稳回到 IdleWaiting 并从 0s 重计");

        // 再次进入在岗保持，验证满 20s 边界精准重入警戒
        h.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync(); // 第 2 次首检
        h.AdvanceSeconds(19);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(!SmartLockService.GetRuntimeSnapshot().IsWakeInputAlertArmed, "认主后 19s 仍应在信任期内");
        h.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.GetRuntimeSnapshot().IsWakeInputAlertArmed, "认主后满 20s 必须立刻重入警戒状态");
    }

    private static async Task T06_AlertNeverBacksOff_StrangerInstantLockedDuring240sBackoffAsync()
    {
        int scheduledCount = 0;
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) =>
            {
                scheduledCount++;
                // 前 3 次定时巡检为原主人（推动退避到 240s 上限）；第 4 次为陌生人动键鼠
                return Task.FromResult(scheduledCount <= 3 ? MakeOwnerResult() : MakeStrangerResult(sim: 0.07));
            }
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, alertSec: 20));

        h.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync();  // 1st -> 120s
        h.AdvanceSeconds(120); await SmartLockService.ProcessMonitorTickAsync(); // 2nd -> 180s
        h.AdvanceSeconds(180); await SmartLockService.ProcessMonitorTickAsync(); // 3rd -> 240s (封顶)

        var sCap = SmartLockService.GetRuntimeSnapshot();
        Assert(sCap.EffectiveRecheckIntervalSeconds == 240 && sCap.SecondsUntilNextScheduledCheck == 240, "应已退避到 240s 上限");

        // 刚过去 25s（距下次定时复检还有 215s！），主人离开，陌生人摸了鼠标
        h.AdvanceSeconds(25);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.GetRuntimeSnapshot().IsWakeInputAlertArmed, "240s 退避期间，满 20s 后警戒必须武装且永不退避");

        h.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();

        Assert(h.DetectPresenceCallCount == 4, "240s 退避期间陌生人动键鼠必须立刻触发验主，不可等待 215s");
        Assert(h.LockCallCount == 1, "识别为明确陌生人 (<0.20) 必须跳过倒计时直接瞬锁");
        Assert(!SmartLockService.IsCountingDown, "真陌生人瞬锁不应进入倒计时");
        Assert(h.CapturedEvidence.Count == 1, "开启留证时必须记录非主人证据");
    }

    private static async Task T07_Curtain1sAutoVerify_OwnerRecoversAtSecond2Async()
    {
        int pollInvocations = 0;
        bool shieldFlipSeenAfterPoll1 = false;
        var h = new FakeSmartLockHarness
        {
            // 没动键鼠定时首检未见人脸 -> 进入无遮罩静默连续复核倒计时（不打断观影/阅读）
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult()),
            OnMonitorCountdown = (deadline, verifyOwner, threshold, captureEv, maxSim, pollMs, sig, onUpdate, ct) =>
            {
                Assert(pollMs == 1000, $"倒计时自动核验节拍应为 1000ms，实际 {pollMs}ms");
                Assert(verifyOwner, "认主模式下倒计时应开启 verifyOwner");

                // 模拟第 1 秒核验：未见正脸 -> 触发右下角绿色盾牌翻转提示，仍不弹全屏遮罩
                pollInvocations++;
                onUpdate?.Invoke(new CountdownPollUpdate
                {
                    PollAttempt = 1,
                    SampleResult = MakeNoFaceResult()
                });
                shieldFlipSeenAfterPoll1 = SmartLockService.GetGuardStatus().IsAttentionVerifying;

                // 模拟第 2 秒核验：主人转头正对镜头 -> 立刻返回命中，不等到第 5 秒！
                pollInvocations++;
                return Task.FromResult(new CountdownMonitorResult
                {
                    CompletedByMatch = true,
                    FinalResult = MakeOwnerResult(sim: 0.84, faceCount: 1)
                });
            }
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, countdownSec: 5, privacyCurtain: true));

        h.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync(); // 没动键鼠首检无人 -> 进入 5s 无遮罩静默复核
        Assert(SmartLockService.IsCountingDown && !h.CurtainActive, "没动键鼠定时首检无人应进入无遮罩静默复核");
        Assert(h.CurtainShowCountdownCalls == 0, "静默复核初始不应弹出全屏毛玻璃遮罩");
        Assert(!SmartLockService.GetGuardStatus().IsAttentionVerifying, "5s 静默复核初始 (>3s 且未首轮未命中) 盾牌应保持常绿不翻转");

        // 前进 1 秒启动每秒自动核验（无需等到 5s 截止）
        h.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();

        Assert(h.MonitorCountdownCallCount == 1, "静默复核同样必须启动每秒自动核验");
        Assert(pollInvocations == 2, "应在第 2 秒完成自动核验并立刻返回");
        Assert(shieldFlipSeenAfterPoll1, "首轮自动核验仍未认出主人时必须置 IsAttentionVerifying=true 触发盾牌翻转");
        Assert(!SmartLockService.IsCountingDown, "第 2 秒认主通过后应立即取消倒计时");
        Assert(h.CurtainShowCountdownCalls == 0 && !h.CurtainActive, "全程静默复核认主通过不得弹出任何全屏遮罩");
        Assert(!SmartLockService.GetGuardStatus().IsAttentionVerifying, "认主通过后盾牌必须立即停止翻转恢复常绿");
        Assert(h.LockCallCount == 0, "认主通过绝不应锁屏");
    }

    private static async Task T08_CountdownSecurity_StrangerShakeNoIdleReset_NoConfigBypass_InstantLockAsync()
    {
        var monitorTcs = new TaskCompletionSource<CountdownMonitorResult>();
        SemaphoreSlim? capturedSignal = null;

        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult()),
            OnMonitorCountdown = (deadline, verifyOwner, threshold, captureEv, maxSim, pollMs, sig, onUpdate, ct) =>
            {
                capturedSignal = sig;
                return monitorTcs.Task;
            }
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, countdownSec: 5, privacyCurtain: true));

        // 60s 首检无人 -> 启动 5s 认主毛玻璃倒计时
        h.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCountingDown, "应进入 5s 认主倒计时");

        // 启动异步连续核验（挂起在 monitorTcs 上，真实模拟摄像头连续核验进行中）
        h.AdvanceMilliseconds(250);
        Task autoVerifyTick = SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCheckingCamera && capturedSignal != null, "应已进入 CountdownAutoPollVerify 并持有信号量");

        // 防绕过测试 1：倒计时/认主核验进行中，陌生人试图暂停保护或调低阈值，必须全部拦截！
        bool pauseDuringCountdown = SmartLockService.PauseProtection(TimeSpan.FromMinutes(30));
        SmartLockService.OwnerVerifyEnabled = false;
        SmartLockService.PrivacyCurtainEnabled = false;
        SmartLockService.OwnerSimilarityThreshold = 0.25;
        Assert(!pauseDuringCountdown, "认主倒计时期间暂停守护命令必须被拒绝");
        Assert(SmartLockService.IsEnabled, "认主倒计时期间绝不允许停用守护");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding && SmartLockService.PauseUntilUtc is null,
            "认主倒计时期间不得产生任何暂停截止状态");
        Assert(SmartLockService.OwnerVerifyEnabled, "认主倒计时期间绝不允许关闭认主模式");
        Assert(SmartLockService.PrivacyCurtainEnabled, "认主倒计时期间绝不允许关闭毛玻璃罩");
        Assert(Math.Abs(SmartLockService.OwnerSimilarityThreshold - 0.45) < 0.001, "认主倒计时期间绝不允许篡改相似度阈值");

        // 安全修复 #1 验证：陌生人在倒计时内疯狂晃鼠标，绝不能把空闲秒数归零！且应精准触发手动插队信号量
        h.AdvanceSeconds(1);
        h.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.CurrentIdleSeconds >= 61, $"陌生人晃鼠标绝不能清零空闲计时，当前仅 {SmartLockService.CurrentIdleSeconds}s");
        Assert(capturedSignal!.CurrentCount == 1, "认主倒计时内动鼠标应唤醒信号量执行立即插队复核");

        // 插队复核识别到明确陌生人 (<0.20) -> 立即瞬锁并留证
        monitorTcs.SetResult(new CountdownMonitorResult
        {
            CompletedByManualStrangerLock = true,
            FinalResult = MakeStrangerResult(sim: 0.06, withEvidence: true)
        });
        await autoVerifyTick;

        Assert(h.LockCallCount == 1, "倒计时期间陌生人动键鼠试图取消必须立即锁屏");
        Assert(!SmartLockService.IsCountingDown, "锁屏后应退出倒计时");
        Assert(h.CapturedEvidence.Count == 1, "应保存非主人试图取消的留证");
    }

    private static async Task T09_CurtainDeadlineAndFallbackAndBasicModeAsync()
    {
        // A. 初检疑似侧脸 (0.28) 进 5s 毛玻璃 -> 对方躲开镜头 -> 到期锁屏且初检留证必须落盘
        var hA = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.28, withEvidence: true)),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeNoFaceResult()
            })
        };
        SmartLockService.InstallTestHooksAndReset(hA.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, privacyCurtain: true));
        hA.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync(); // 0.28 进遮罩并暂存留证
        hA.AdvanceSeconds(5); await SmartLockService.ProcessMonitorTickAsync();  // 到期仍无正脸
        Assert(hA.LockCallCount == 1, "A: 到期未通过复核必须锁屏");
        Assert(hA.CapturedEvidence.Count == 1, "A: 对方躲开镜头时必须将初检暂存的陌生人留证落盘");

        // B. 安全修复 #4：流不可用且已过截止时间 -> 立即锁屏，不再额外二次调用 DetectPresenceAsync 浪费冷启动时间
        var hB = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult()),
            OnMonitorCountdown = (deadline, _, _, _, _, _, _, _, _) =>
            {
                return Task.FromResult(new CountdownMonitorResult
                {
                    CameraStreamUnavailable = true,
                    Message = "模拟流打开耗时超截止时间"
                });
            }
        };
        SmartLockService.InstallTestHooksAndReset(hB.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, privacyCurtain: true));
        hB.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync(); // 进 5s 倒计时 (Detect=1)
        hB.AdvanceSeconds(4); // 剩余 1s 时启动 auto-verify
        // 模拟在 MonitorCountdown 返回前时间已走到 5.5s（超过 deadline）
        hB.OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) =>
        {
            hB.AdvanceSeconds(2);
            return Task.FromResult(new CountdownMonitorResult
            {
                CameraStreamUnavailable = true,
                Message = "摄像头驱动无帧"
            });
        };
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hB.LockCallCount == 1, "B: 流不可用且已过截止时间必须直接锁屏");
        Assert(hB.DetectPresenceCallCount == 1, "B: 不应再重复发起第二次冷启动 DetectPresenceAsync");

        // C. 基础模式 + 毛玻璃：第 2 秒回座自动取消，无需等第 5 秒
        var hC = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult(ownerMode: false)),
            OnMonitorCountdown = (_, verifyOwner, _, _, _, _, _, _, _) =>
            {
                Assert(!verifyOwner, "C: 基础模式不应开启 verifyOwner");
                return Task.FromResult(new CountdownMonitorResult
                {
                    CompletedByMatch = true,
                    FinalResult = MakeBasicFaceResult(faceCount: 1)
                });
            }
        };
        SmartLockService.InstallTestHooksAndReset(hC.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, ownerVerify: false, privacyCurtain: true));
        hC.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync();
        hC.AdvanceSeconds(1); await SmartLockService.ProcessMonitorTickAsync();
        Assert(!SmartLockService.IsCountingDown && hC.LockCallCount == 0 && !hC.CurtainActive, "C: 基础模式毛玻璃每秒自动检测回座后应立刻取消并撤罩");
    }

    private static async Task T10_CameraObstructedOnWakeInput_CannotBypassAsync()
    {
        // A. 标准模式：警戒后捂住镜头动鼠标 -> 绝不静默放行，必须弹出 5s 毛玻璃核验，到期锁屏
        var hStd = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeObstructedResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeObstructedResult()
            })
        };
        SmartLockService.InstallTestHooksAndReset(hStd.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: false));
        hStd.AdvanceSeconds(25);
        hStd.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCountingDown && hStd.CurtainActive, "标准模式下捂镜头动鼠标绝不能放行，必须起遮罩倒计时");
        hStd.AdvanceSeconds(5);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hStd.LockCallCount == 1, "未移开镜头遮挡超时后必须锁屏");

        // B. 严格模式：警戒后捂住镜头动鼠标 -> 0s 立即瞬锁
        var hStrict = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeObstructedResult())
        };
        SmartLockService.InstallTestHooksAndReset(hStrict.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: true));
        hStrict.AdvanceSeconds(25);
        hStrict.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hStrict.LockCallCount == 1 && !SmartLockService.IsCountingDown, "严格模式下捂镜头动鼠标必须直接瞬锁");
    }

    private static async Task T11_RuntimeSnapshotConsistencyAcrossFullLifecycleAsync()
    {
        var queue = new Queue<FaceDetectionResult>(
        [
            MakeOwnerResult(0.81, 1), // 60s -> 默认 120s
            MakeOwnerResult(0.83, 1), // 180s -> 退避 180s
            MakeOwnerResult(0.80, 2)  // 360s -> 同框多脸暂停退避恢复 120s
        ]);
        var h = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(queue.Dequeue()) };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, alertSec: 20));

        // 1. 活跃期 (10s)
        h.AdvanceSeconds(10);
        await SmartLockService.ProcessMonitorTickAsync();
        var sActive = SmartLockService.GetRuntimeSnapshot();
        Assert(sActive.Phase == SmartLockMonitorPhase.IdleWaiting && !sActive.IsWakeInputAlertArmed && sActive.SecondsUntilWakeInputAlert == 10,
            "10s 应为活跃信任期且剩余 10s 进警戒");
        Assert(sActive.SecondsUntilNextScheduledCheck == 50 &&
               sActive.EstimatedNextScheduledCheckUtc.HasValue &&
               Math.Abs((sActive.EstimatedNextScheduledCheckUtc.Value - h.UtcNow.AddSeconds(50)).TotalMilliseconds) < 5,
            "10s 时预计下次首检时刻应精确为当前时间 + 50s");

        // 2. 警戒期 (25s)
        h.AdvanceSeconds(15);
        await SmartLockService.ProcessMonitorTickAsync();
        var sAlert = SmartLockService.GetRuntimeSnapshot();
        Assert(sAlert.IsWakeInputAlertArmed && SmartLockService.LiveStatusText.Contains("认主警戒中"),
            "25s 应显示认主警戒中");

        // 3. 第 1 次独处认主 (60s) -> 信任期 + 默认 120s
        h.AdvanceSeconds(35);
        await SmartLockService.ProcessMonitorTickAsync();
        var sHold1 = SmartLockService.GetRuntimeSnapshot();
        Assert(sHold1.IsInPostCameraVerifyTrustWindow && !sHold1.IsRecheckBackoffActive && sHold1.EffectiveRecheckIntervalSeconds == 120,
            "第 1 次独处认主后应处于 20s 信任期且未退避");

        // 4. 25s 后 (85s) -> 在岗保持 + 警戒武装 + 默认 120s
        h.AdvanceSeconds(25);
        await SmartLockService.ProcessMonitorTickAsync();
        var sHold1Armed = SmartLockService.GetRuntimeSnapshot();
        Assert(sHold1Armed.IsWakeInputAlertArmed && SmartLockService.LiveStatusText.Contains("默认复检120s"),
            $"在岗保持满 20s 后状态应体现警戒与默认复检120s，实际: {SmartLockService.LiveStatusText}");

        // 5. 第 2 次独处认主 (180s) -> 退避至 180s（状态明确区分退避 180s / 默认 120s）
        h.AdvanceSeconds(95);
        await SmartLockService.ProcessMonitorTickAsync();
        var sHold2 = SmartLockService.GetRuntimeSnapshot();
        Assert(sHold2.IsRecheckBackoffActive && sHold2.EffectiveRecheckIntervalSeconds == 180 && sHold2.DefaultRecheckIntervalSeconds == 120,
            "第 2 次独处认主后快照必须明确区分退避 180s 与默认 120s");
        Assert(SmartLockService.LiveStatusText.Contains("已退避 180s/默认120s"),
            $"实时状态文案应区分退避后与默认时长，实际: {SmartLockService.LiveStatusText}");

        // 6. 第 3 次同框多脸 (360s) -> 多脸重置，警戒立刻武装
        h.AdvanceSeconds(180);
        await SmartLockService.ProcessMonitorTickAsync();
        var sMulti = SmartLockService.GetRuntimeSnapshot();
        Assert(!sMulti.IsRecheckBackoffActive && sMulti.LastPresenceHadMultiNearFaces && sMulti.IsWakeInputAlertArmed,
            "多脸快照必须同步反映暂停退避与警戒武装");
        Assert(SmartLockService.LiveStatusText.Contains("多脸暂停退避"),
            $"多脸状态文案应清晰提示，实际: {SmartLockService.LiveStatusText}");
    }

    private static async Task T12_CountdownButtonClickAndHandInertiaQueueAsync()
    {
        var monitorTcs = new TaskCompletionSource<CountdownMonitorResult>();
        SemaphoreSlim? capturedSignal = null;

        var h = new FakeSmartLockHarness
        {
            // 警戒后动键鼠未见正脸 -> 进 5s 唤醒核验倒计时（带 450ms 手部惯性过滤）
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, sig, _, _) =>
            {
                capturedSignal = sig;
                return monitorTcs.Task;
            }
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, countdownSec: 5, privacyCurtain: true));

        h.AdvanceSeconds(25);
        h.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync(); // 动键鼠未见正脸 -> 启动 5s 毛玻璃倒计时
        Assert(SmartLockService.IsCountingDown && h.CurtainActive, "应已弹出 5s 毛玻璃倒计时");

        // 启动连续自动核验
        h.AdvanceMilliseconds(200);
        Task autoTask = SmartLockService.ProcessMonitorTickAsync();
        Assert(capturedSignal != null && capturedSignal.CurrentCount == 0, "启动时信号量初始应为 0");

        // 在 200ms 惯性期内轻微碰鼠标：暂不立即打断，先排队
        h.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(capturedSignal!.CurrentCount == 0, "450ms 手部惯性期内不应立刻触发插队信号");

        // 再前进 300ms（累计 500ms >= 450ms 惯性期结束），即使不再动鼠标，排队请求也应自动补发信号（不丢事件！）
        h.AdvanceMilliseconds(300);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(capturedSignal.CurrentCount == 1, "惯性期结束后，先前排队的键鼠动作应自动补发插队信号而不丢失");

        // 消费该信号，模拟用户显式点击【立即核验主人】按钮 -> 无视 1s 节流立刻发信号
        await capturedSignal.WaitAsync(0);
        Assert(capturedSignal.CurrentCount == 0, "信号应已被消费");
        await SmartLockService.OnCountdownActionClickedCoreAsync();
        Assert(capturedSignal.CurrentCount == 1, "显式点击【立即核验主人】按钮应无视节流立刻发信号插队核验");
        Assert(h.LastCurtainHint != null && h.LastCurtainHint.Contains("立即核验"), "点击按钮后遮罩副文应即时反馈");

        // 主人核验通过 -> 撤罩并重置空闲基线
        monitorTcs.SetResult(new CountdownMonitorResult
        {
            CompletedByMatch = true,
            FinalResult = MakeOwnerResult(sim: 0.85)
        });
        await autoTask;
        Assert(!SmartLockService.IsCountingDown && !h.CurtainActive && h.LockCallCount == 0, "点击按钮认主通过后应立刻撤罩恢复桌面");
        Assert(SmartLockService.CurrentIdleSeconds == 0, "唤醒核验通过后应重置空闲计时为 0s");
    }

    private static async Task T13_AlertArmed250msRaceBypassBlockedAndVerifiedImmediatelyAsync()
    {
        // A. 陌生人在 250ms 定时器 Tick 尚未到来前，直接点击停用/关认主/降阈值/清日志 -> 全部拦截并立即拉起验主瞬锁！
        var hStranger = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.08, withEvidence: true))
        };
        SmartLockService.InstallTestHooksAndReset(hStranger.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20));
        SmartLockService.AddHistoryLog("测试日志", "#EFF6FF", "#1D4ED8", "前置审计日志");

        // 推进至 25s（警戒已武装），故意不跑 ProcessMonitorTickAsync，模拟 0~250ms 抢点窗口
        hStranger.AdvanceSeconds(25);
        Assert(SmartLockService.IsAlertArmedPendingVerification && SmartLockService.IsOwnerVerificationPending,
            "空闲满 20s 后即使定时器未 Tick，IsOwnerVerificationPending 也必须为 true");

        bool pauseInAlert = SmartLockService.PauseProtection(TimeSpan.FromMinutes(15));
        Assert(!pauseInAlert && SmartLockService.ProtectionState == SmartLockProtectionState.Guarding,
            "警戒武装态下抢点暂停必须被拒绝且保持守护");
        Assert(SmartLockService.IsEnabled, "警戒武装态下抢点停用必须被拦截");
        Assert(hStranger.DetectPresenceCallCount == 1, "拦截敏感操作后应立即触发验主，不等 250ms");
        Assert(hStranger.LockCallCount == 1, "识别到陌生人必须立即瞬锁");
        Assert(hStranger.CapturedEvidence.Count == 1, "应保存入侵抓拍证据");

        // B. 再次进入警戒态，验证清日志 / 降阈值 / 关认主均被拦截；若摄像头识别为原主人，则通过后恢复正常可改
        var hOwner = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult(sim: 0.86))
        };
        SmartLockService.InstallTestHooksAndReset(hOwner.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20));
        SmartLockService.AddHistoryLog("测试日志", "#EFF6FF", "#1D4ED8", "主人日志");

        hOwner.AdvanceSeconds(25);
        bool clearedBeforeVerify = SmartLockService.ClearHistoryLogs();
        Assert(!clearedBeforeVerify, "警戒待验期间首次清空日志必须先拦下并触发验主");
        Assert(hOwner.DetectPresenceCallCount == 1, "拦截清日志时应立即拉起验主");
        Assert(!SmartLockService.IsAlertArmedPendingVerification, "原主人静默验主通过后应解除警戒待验态");

        bool clearedAfterVerify = SmartLockService.ClearHistoryLogs();
        Assert(clearedAfterVerify && SmartLockService.GetHistoryLogs().Count == 0, "原主人通过验主后应正常允许清空日志");
        await Task.CompletedTask;
    }

    private static async Task T14_HardwareMissingBypassBlocked_VideoCallBusyPreservedAsync()
    {
        // A. 严格模式 + 物理拔出 USB 摄像头 -> 立即瞬锁
        var hStrict = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeHardwareMissingResult())
        };
        SmartLockService.InstallTestHooksAndReset(hStrict.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: true));
        hStrict.AdvanceSeconds(25);
        hStrict.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hStrict.LockCallCount == 1 && !SmartLockService.IsCountingDown, "严格模式下物理拔出摄像头再动鼠标必须直接瞬锁");

        // B. 标准模式 + 物理拔出 USB 摄像头 -> 绝不静默放行，必须起 5s 毛玻璃倒计时并超时锁屏
        var hStd = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeHardwareMissingResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeHardwareMissingResult()
            })
        };
        SmartLockService.InstallTestHooksAndReset(hStd.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: false));
        hStd.AdvanceSeconds(25);
        hStd.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCountingDown && hStd.CurtainActive, "标准模式下拔出摄像头动鼠标绝不能静默放行，必须起遮罩倒计时");
        hStd.AdvanceSeconds(5);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hStd.LockCallCount == 1, "拔出摄像头超时未恢复必须锁屏");

        // C. 微信/腾讯会议独占摄像头（非拔出、非黑帧遮挡）-> 保持兼容不误锁开会
        var hBusy = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeCameraBusyResult())
        };
        SmartLockService.InstallTestHooksAndReset(hBusy.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: true));
        hBusy.AdvanceSeconds(25);
        hBusy.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hBusy.LockCallCount == 0 && !SmartLockService.IsCountingDown, "视频通话应用独占占用摄像头时不应误锁用户会议");
    }

    private static async Task T15_WakeVerifyNoPrematureIdleReset_And_ProfileClearResetsBackoffAsync()
    {
        // A. 警戒后陌生人动鼠标未见正脸进入 5s 倒计时 -> 空闲基线绝不被提前归零成 0s
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult())
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, countdownSec: 5));
        h.AdvanceSeconds(35);
        h.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCountingDown, "应进入 5s 核验倒计时");
        Assert(SmartLockService.CurrentIdleSeconds >= 35, $"动键鼠验主未通过时绝不应提前把空闲基线归零，当前 {SmartLockService.CurrentIdleSeconds}s");

        // B. 退避生效态下清空全部主人样本 -> NotifyOwnerProfileChanged 必须立刻归零退避
        var h2 = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult())
        };
        SmartLockService.InstallTestHooksAndReset(h2.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, alertSec: 20));
        h2.AdvanceSeconds(60); await SmartLockService.ProcessMonitorTickAsync();
        h2.AdvanceSeconds(120); await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsRecheckBackoffActive && SmartLockService.CurrentEffectiveRecheckIntervalSeconds == 180, "前置：应已退避至 180s");

        h2.EnrolledSampleCount = 0;
        SmartLockService.NotifyOwnerProfileChanged();
        Assert(!SmartLockService.IsRecheckBackoffActive && SmartLockService.ConsecutiveSoloOwnerConfirmations == 0 && SmartLockService.CurrentEffectiveRecheckIntervalSeconds == 120,
            "清空主人样本后退避状态必须立即归零");
    }

    private static async Task T16_DeferredTriggerImmediateVerify_DoesNotEatInputTickBeforeMonitorTickAsync()
    {
        // 复现旧竞态：空闲已达首检阈值(60s)，陌生人拔出摄像头并点击关闭守护；
        // 若 TriggerImmediateVerificationIfAlertArmed 在跨线程异步派发前就提前改写了 _lastKnownInputTick，
        // 抢先运行的 ProcessMonitorTickAsync 会误判无键鼠输入并降级成普通定时巡检(RetryBackoff)，放跑陌生人！
        var queuedUiActions = new Queue<Action>();
        var h = new FakeSmartLockHarness
        {
            DispatchToUiOverride = act => queuedUiActions.Enqueue(act),
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeHardwareMissingResult())
        };
        SmartLockService.InstallTestHooksAndReset(
            h.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: true));

        h.AdvanceSeconds(60);
        h.SimulateUserInputNow();

        // 陌生人抢先点暂停守护（此时回调仅排队尚未执行）
        bool pauseBeforeCallback = SmartLockService.PauseProtection(TimeSpan.FromMinutes(15));
        Assert(!pauseBeforeCallback && SmartLockService.ProtectionState == SmartLockProtectionState.Guarding,
            "警戒态下暂停必须被拒绝");
        Assert(SmartLockService.IsEnabled, "警戒态下停用必须被拦截");
        Assert(queuedUiActions.Count == 1, "应已排队一条立即验主回调");

        // 在排队回调执行之前，定时 Tick 抢先跑了一次 -> 因为 _lastKnownInputTick 未被提前吞掉，必须直接走 WakeInput 严格瞬锁！
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.LockCallCount == 1, "抢先执行的定时 Tick 必须识别为动键鼠警戒验主并在拔摄像头时立即瞬锁，绝不能降级为 RetryBackoff");

        // 随后迟到的排队回调执行时应安全幂等退出，不重复触发检测或二次锁屏
        while (queuedUiActions.Count > 0)
        {
            queuedUiActions.Dequeue().Invoke();
        }
        Assert(h.DetectPresenceCallCount == 1 && h.LockCallCount == 1,
            $"迟到的排队回调应幂等忽略，当前 Detect={h.DetectPresenceCallCount}, Lock={h.LockCallCount}");
    }

    private static async Task T17_EvidenceConsistency_StreamFallbackHint_MultiFaceStatusOverflow_BasicCancelEventAsync()
    {
        // A. RememberPendingStrangerEvidence：已有带照片证据(0.22)时，后续无照片陌生人轮询(0.33)不得覆盖照片对应的相似度/场景元数据；
        //    同时校验 CameraStreamUnavailable 提前回退时文案正确切换为“标准倒计时”而非滞留“每秒自动核验中”。
        var hA = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.22, withEvidence: true)),
            OnMonitorCountdown = (_, _, _, _, _, _, _, onUpdate, _) =>
            {
                // 第 1 秒轮询：无照片的新帧(0.33) + 第 2 秒空帧中断
                onUpdate?.Invoke(new CountdownPollUpdate
                {
                    PollAttempt = 1,
                    SampleResult = MakeStrangerResult(sim: 0.33, withEvidence: false)
                });
                return Task.FromResult(new CountdownMonitorResult
                {
                    CameraStreamUnavailable = true,
                    Message = "模拟倒计时中途视频流中断"
                });
            }
        };
        SmartLockService.InstallTestHooksAndReset(hA.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, countdownSec: 5, privacyCurtain: true, intruderCapture: true));
        hA.AdvanceSeconds(25);
        hA.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync(); // 初检 0.22 (有图) -> 启动 5s 毛玻璃缓冲
        Assert(SmartLockService.IsCountingDown && hA.CurtainActive, "A: 应进入 5s 毛玻璃复核倒计时");

        hA.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync(); // 触发 auto-poll，回调 0.33 无图后返回 CameraStreamUnavailable（剩余 4s）
        Assert(SmartLockService.IsCountingDown, "A: 距截止仍有 4s，流中断应回退标准倒计时");
        Assert(hA.LastCurtainHint != null && hA.LastCurtainHint.Contains("标准倒计时"),
            $"A: 回退标准倒计时后遮罩提示应同步更新，避免继续误写每秒自动核验，实际: {hA.LastCurtainHint}");

        // 终检未见人脸 -> 落盘此前暂存的照片证据，其相似度必须仍为与照片匹配的 0.22 而非被无图帧篡改成的 0.33
        hA.OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult());
        hA.AdvanceSeconds(5);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hA.LockCallCount == 1, "A: 终检无人脸应锁屏");
        Assert(hA.CapturedEvidence.Count == 1 && Math.Abs(hA.CapturedEvidence[0].Sim - 0.22) < 0.001,
            $"A: 落盘证据相似度应与照片一致(0.22)，实际 Count={hA.CapturedEvidence.Count}, Sim={(hA.CapturedEvidence.Count > 0 ? hA.CapturedEvidence[0].Sim : -1)}");

        // B. UpdateLiveStatusText：当首检(10s) < 警戒(20s)且同框多脸清空 _lastOwnerVerifiedUtc 时，状态栏剩余警戒秒数不得负无穷溢出成“余 1s”
        var hB = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult(sim: 0.82, faceCount: 2))
        };
        SmartLockService.InstallTestHooksAndReset(hB.BuildHooks(), CreateOwnerSettings(idleSec: 10, recheckSec: 60, alertSec: 20));
        hB.AdvanceSeconds(10);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.LiveStatusText.Contains("余 10s 警戒"),
            $"B: 首检10s<警戒20s且多脸时，剩余警戒时长应为 10s 而非溢出成 1s，实际: {SmartLockService.LiveStatusText}");

        // C. 基础模式悬浮条倒计时期间动键鼠取消锁屏：必须触发 StateChanged 通知配置窗即时刷新日志
        int stateChangedCount = 0;
        void OnStateChanged() => stateChangedCount++;
        SmartLockService.StateChanged += OnStateChanged;
        try
        {
            var hC = new FakeSmartLockHarness
            {
                OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult(ownerMode: false))
            };
            SmartLockService.InstallTestHooksAndReset(hC.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, ownerVerify: false, privacyCurtain: false));
            hC.AdvanceSeconds(60);
            await SmartLockService.ProcessMonitorTickAsync(); // 进基础模式 5s 倒计时
            Assert(SmartLockService.IsCountingDown, "C: 应进入基础模式倒计时");

            stateChangedCount = 0;
            hC.AdvanceSeconds(1);
            hC.SimulateUserInputNow();
            await SmartLockService.ProcessMonitorTickAsync();
            Assert(!SmartLockService.IsCountingDown && stateChangedCount > 0,
                "C: 基础模式动键鼠取消倒计时后必须触发 StateChanged，确保日志列表即时刷新");
        }
        finally
        {
            SmartLockService.StateChanged -= OnStateChanged;
        }
    }

    private static async Task T18_ScenePresets_AtomicApply_CustomDetect_AntiBypassAsync()
    {
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.08, withEvidence: true))
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 60, alertSec: 20, maxBackoffSec: 240));
        Assert(SmartLockService.ActiveTimingPreset == SmartLockTimingPreset.OfficeBalanced, "初始默认应命中办公均衡预设");

        // 1. 切换高敏隐私 -> 30 / 30 / 120 / 10
        Assert(SmartLockService.ApplyTimingPreset(SmartLockTimingPreset.HighSecurity), "活跃期应允许切换高敏隐私预设");
        Assert(SmartLockService.ActiveTimingPreset == SmartLockTimingPreset.HighSecurity, "当前预设应为 HighSecurity");
        Assert(SmartLockService.IdleThresholdSeconds == 30 && SmartLockService.RecheckIntervalSeconds == 30 &&
               SmartLockService.MaxRecheckBackoffSeconds == 120 && SmartLockService.InputAlertIdleSeconds == 10,
            "高敏隐私预设 4 项参数应原子生效");

        // 2. 切换观影低打扰 -> 180 / 120 / 360 / 30
        Assert(SmartLockService.ApplyTimingPreset(SmartLockTimingPreset.MediaRelaxed), "应允许切换观影低打扰预设");
        Assert(SmartLockService.ActiveTimingPreset == SmartLockTimingPreset.MediaRelaxed &&
               SmartLockService.IdleThresholdSeconds == 180 && SmartLockService.RecheckIntervalSeconds == 120 &&
               SmartLockService.MaxRecheckBackoffSeconds == 360 && SmartLockService.InputAlertIdleSeconds == 30,
            "观影低打扰预设 4 项参数应原子生效");

        // 3. 手动改任意一项参数 -> 自动切为 Custom
        SmartLockService.MaxRecheckBackoffSeconds = 480;
        Assert(SmartLockService.ActiveTimingPreset == SmartLockTimingPreset.Custom &&
               SmartLockService.GetRuntimeSnapshot().ActivePreset == SmartLockTimingPreset.Custom,
            "修改退避上限后应自动切为 Custom 预设");

        // 4. 警戒武装态（满 30s）下陌生人试图一键切回宽松预设或调高退避上限 -> 必须拦截并立即拉起验主瞬锁！
        h.AdvanceSeconds(31);
        Assert(SmartLockService.IsAlertArmedPendingVerification, "31s 后应已进入警戒待验态");
        bool presetChanged = SmartLockService.ApplyTimingPreset(SmartLockTimingPreset.MediaRelaxed);
        Assert(!presetChanged, "警戒待验态下必须拦截场景预设切换");
        Assert(SmartLockService.MaxRecheckBackoffSeconds == 480, "被拦截后参数不应被篡改");
        Assert(h.LockCallCount == 1, "识别到陌生人篡改预设必须立即瞬锁");
        await Task.CompletedTask;
    }

    private static async Task T19_ConfigurableMaxBackoff_Zero_600s_DynamicTighten_IdleGtCapAsync()
    {
        // A. 关闭退避 (maxBackoffSec = 0) -> 连续 4 次独处仍死守默认 60s
        var hOff = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult()) };
        SmartLockService.InstallTestHooksAndReset(hOff.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 60, maxBackoffSec: 0));
        for (int i = 0; i < 4; i++)
        {
            hOff.AdvanceSeconds(60);
            await SmartLockService.ProcessMonitorTickAsync();
            var snap = SmartLockService.GetRuntimeSnapshot();
            Assert(snap.EffectiveRecheckIntervalSeconds == 60 && !snap.IsRecheckBackoffActive && !snap.IsBackoffConfiguredActive,
                $"A: 关闭退避后第 {i + 1} 次应始终保持 60s");
            Assert(snap.ValidationNotices.Any(n => n.Code == SmartLockTimingNoticeCode.BackoffDisabledByUser),
                "A: 快照应包含退避已关闭提示");
        }

        // B. 自由配置高上限 600s（默认复检 120s）-> 平滑 ×1.5：120 -> 180 -> 270 -> 405 -> 600
        var h600 = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult()) };
        SmartLockService.InstallTestHooksAndReset(h600.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120, maxBackoffSec: 600));
        int[] expected600 = [120, 180, 270, 405, 600, 600];
        uint step = 60;
        for (int i = 0; i < expected600.Length; i++)
        {
            h600.AdvanceSeconds(step);
            await SmartLockService.ProcessMonitorTickAsync();
            var snap = SmartLockService.GetRuntimeSnapshot();
            Assert(snap.EffectiveRecheckIntervalSeconds == expected600[i],
                $"B: 120->600s 第 {i + 1} 次期望 {expected600[i]}s，实际 {snap.EffectiveRecheckIntervalSeconds}s");
            step = (uint)expected600[i];
        }

        // C. 运行中已退避至 600s 且处于刚认主 20s 信任期内（非待验态），用户动态把退避上限收紧至 180s -> 立即生效并重排下次复检为 180s 后！
        h600.AdvanceSeconds(5); // 距上次认主仅 5s，在信任期内允许正常修改配置
        SmartLockService.MaxRecheckBackoffSeconds = 180;
        var snapTightened = SmartLockService.GetRuntimeSnapshot();
        Assert(snapTightened.EffectiveRecheckIntervalSeconds == 180 && snapTightened.SecondsUntilNextScheduledCheck == 180,
            $"C: 收紧退避上限至 180s 后应立刻生效重排，实际 eff={snapTightened.EffectiveRecheckIntervalSeconds}s, remain={snapTightened.SecondsUntilNextScheduledCheck}s");

        // D. 默认首检(600s) > 最大退避上限(240s)：首检严格等 600s，在岗复检按 120 -> 180 -> 240 正常运转，且快照带 IdleLongerThanMaxBackoff 信息提示
        var hLongIdle = new FakeSmartLockHarness { OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult()) };
        SmartLockService.InstallTestHooksAndReset(hLongIdle.BuildHooks(), CreateOwnerSettings(idleSec: 600, recheckSec: 120, maxBackoffSec: 240));
        var sInit = SmartLockService.GetRuntimeSnapshot();
        Assert(sInit.ValidationNotices.Any(n => n.Code == SmartLockTimingNoticeCode.IdleLongerThanMaxBackoff),
            "D: 首检 600s > 退避上限 240s 应输出语义提示");
        hLongIdle.AdvanceSeconds(599);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hLongIdle.DetectPresenceCallCount == 0, "D: 首检 600s 不应被 240s 退避上限提前截断");
        hLongIdle.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hLongIdle.DetectPresenceCallCount == 1 && SmartLockService.GetRuntimeSnapshot().SecondsUntilNextScheduledCheck == 120,
            "D: 满 600s 首检后应正常按 120s 排期下次在岗复检");
        hLongIdle.AdvanceSeconds(120);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.GetRuntimeSnapshot().EffectiveRecheckIntervalSeconds == 180, "D: 连续 2 次独处后正常平滑退避至 180s");
    }

    private static async Task T20_CustomPresetSlot_Memory_Restore_Reload_AntiBypassAsync()
    {
        // 1. 全新默认预设（办公均衡）初始无已保存自定义方案，直接 ApplyTimingPreset(Custom) 安全返回 false 不改变配置
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.06, withEvidence: true))
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 60, alertSec: 20, maxBackoffSec: 240));
        Assert(!SmartLockService.HasSavedCustomTiming, "全新内置预设初始不应有已保存自定义方案");
        Assert(!SmartLockService.ApplyTimingPreset(SmartLockTimingPreset.Custom), "尚未保存过自定义方案时切 Custom 应返回 false");

        // 2. 通过 ApplyCustomTiming 原子提交自定义参数 -> 立即生效并自动存入自定义槽位
        var customCfg = new SmartLockTimingConfig(idleThresholdSeconds: 45, recheckIntervalSeconds: 90, maxRecheckBackoffSeconds: 300, inputAlertIdleSeconds: 15);
        Assert(SmartLockService.ApplyCustomTiming(customCfg), "活跃期应允许原子应用自定义策略");
        Assert(SmartLockService.HasSavedCustomTiming && SmartLockService.SavedCustomTimingConfig == customCfg,
            "应用自定义组合后必须自动记忆至 SavedCustomTimingConfig");
        Assert(SmartLockService.ActiveTimingPreset == SmartLockTimingPreset.Custom &&
               SmartLockService.IdleThresholdSeconds == 45 &&
               SmartLockService.RecheckIntervalSeconds == 90 &&
               SmartLockService.MaxRecheckBackoffSeconds == 300 &&
               SmartLockService.InputAlertIdleSeconds == 15,
            "自定义 4 项参数应全部立即生效");

        // 3. 切到高敏隐私预设后，已保存的自定义槽位必须完好保留，且点击 Custom 可一键无损还原！
        Assert(SmartLockService.ApplyTimingPreset(SmartLockTimingPreset.HighSecurity), "切高敏隐私应成功");
        Assert(SmartLockService.ActiveTimingPreset == SmartLockTimingPreset.HighSecurity && SmartLockService.HasSavedCustomTiming,
            "切到内置预设不应抹掉已保存的自定义方案");
        Assert(SmartLockService.ApplyTimingPreset(SmartLockTimingPreset.Custom), "点击自定义按钮应一键还原已保存的自定义方案");
        Assert(SmartLockService.ActiveTimingPreset == SmartLockTimingPreset.Custom &&
               SmartLockService.IdleThresholdSeconds == 45 &&
               SmartLockService.RecheckIntervalSeconds == 90 &&
               SmartLockService.MaxRecheckBackoffSeconds == 300 &&
               SmartLockService.InputAlertIdleSeconds == 15,
            "切回自定义方案后 4 项参数必须完整还原");

        // 4. 模拟重启后从 AppSettingsModel 加载（当前生效为办公均衡，同时携带已持久化的自定义槽位）
        var persistedSettings = CreateOwnerSettings(idleSec: 60, recheckSec: 60, alertSec: 20, maxBackoffSec: 240);
        persistedSettings.SmartLockHasCustomTiming = true;
        persistedSettings.SmartLockCustomIdleSeconds = 75;
        persistedSettings.SmartLockCustomRecheckSeconds = 45;
        persistedSettings.SmartLockCustomMaxRecheckBackoffSeconds = 0; // 自定义关闭退避
        persistedSettings.SmartLockCustomInputAlertIdleSeconds = 12;

        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), persistedSettings);
        Assert(SmartLockService.ActiveTimingPreset == SmartLockTimingPreset.OfficeBalanced && SmartLockService.HasSavedCustomTiming,
            "重启加载后应保留已保存自定义方案");
        Assert(SmartLockService.ApplyTimingPreset(SmartLockTimingPreset.Custom), "重启后切回自定义应成功");
        Assert(SmartLockService.IdleThresholdSeconds == 75 &&
               SmartLockService.RecheckIntervalSeconds == 45 &&
               SmartLockService.MaxRecheckBackoffSeconds == 0 &&
               SmartLockService.InputAlertIdleSeconds == 12,
            "重启恢复的自定义方案（含关闭退避 0s）必须完全一致");

        // 5. 警戒待验态下陌生人试图应用自定义或切换预设 -> 严格拦截并拉起验主瞬锁
        h.AdvanceSeconds(13);
        Assert(SmartLockService.IsAlertArmedPendingVerification, "13s >= 12s 应已进入警戒待验态");
        Assert(!SmartLockService.ApplyCustomTiming(new SmartLockTimingConfig(300, 300, 600, 60)), "警戒待验态必须拦截 ApplyCustomTiming");
        Assert(SmartLockService.IdleThresholdSeconds == 75 && h.LockCallCount == 1, "被拦截后参数不变且陌生人立即瞬锁");
        await Task.CompletedTask;
    }

    private static async Task T21_SessionLockGhostLoopFix_StartLocked_NoUnlockCameraSteal_AutoHealAsync()
    {
        // A. 复现 11-23 18:38 真实日志故障：程序在系统已锁屏状态下启动时，必须立即进入暂停态，绝不循环唤醒摄像头或重复调用 LockWorkStation
        var hLockedStart = new FakeSmartLockHarness
        {
            SimulatedOsSessionLocked = true,
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult())
        };
        SmartLockService.InstallTestHooksAndReset(hLockedStart.BuildHooks(), CreateOwnerSettings(idleSec: 120, recheckSec: 30, alertSec: 10, countdownSec: 5));
        Assert(SmartLockService.GetRuntimeSnapshot().IsSessionLocked, "A: 启动时若系统已锁屏，快照 IsSessionLocked 必须立即为 true");

        for (int round = 0; round < 3; round++)
        {
            hLockedStart.AdvanceSeconds(130);
            await SmartLockService.ProcessMonitorTickAsync();
        }
        Assert(hLockedStart.DetectPresenceCallCount == 0 && hLockedStart.LockCallCount == 0,
            $"A: 已锁屏启动期间绝不能后台唤醒摄像头或重复锁屏，实际 Detect={hLockedStart.DetectPresenceCallCount}, Lock={hLockedStart.LockCallCount}");

        // B. 复现 11-23 18:55:13 故障：用户在 Windows 锁屏界面动键鼠输密码（SessionUnlock 尚未发出）时，绝不能抢占摄像头做 WakeInputOwnerVerify
        hLockedStart.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hLockedStart.DetectPresenceCallCount == 0, "B: 锁屏界面输密码动键鼠期间绝不应与系统解锁争抢摄像头");

        // C. 解锁后（即使 SystemEvents.SessionSwitch 漏发，WTS 实时状态变为已解锁）也应自动恢复从 0s 开始正常巡检
        hLockedStart.SimulatedOsSessionLocked = false;
        hLockedStart.AdvanceSeconds(3);
        await SmartLockService.ProcessMonitorTickAsync();
        var afterAutoUnlock = SmartLockService.GetRuntimeSnapshot();
        Assert(!afterAutoUnlock.IsSessionLocked && afterAutoUnlock.CurrentIdleSeconds == 0,
            "C: WTS 探测到会话已解锁后应自动自愈恢复并归零空闲基线");

        // D. LockWorkStationNow 返回 true 但系统未补发 SessionLock 事件时，也不得再次陷入每轮重复开摄像头锁屏死循环
        var hNoEvent = new FakeSmartLockHarness
        {
            SimulatedOsSessionLocked = null,
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult())
        };
        SmartLockService.InstallTestHooksAndReset(hNoEvent.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 0));
        hNoEvent.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hNoEvent.LockCallCount == 1 && SmartLockService.GetRuntimeSnapshot().IsSessionLocked, "D: 首次无人应调用锁屏并立即置入锁屏保护态");

        hNoEvent.AdvanceSeconds(120);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hNoEvent.DetectPresenceCallCount == 1 && hNoEvent.LockCallCount == 1,
            "D: 未收到 SessionUnlock 前绝不应再次唤醒摄像头或二次调用 LockWorkStation");

        // E. 运行中用户按 Win+L 锁屏但 SessionLock 事件延迟未到：到达唤醒验主点前 WTS 强制核查必须拦截摄像头调用
        var hMissedLockEvent = new FakeSmartLockHarness
        {
            SimulatedOsSessionLocked = false,
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult())
        };
        SmartLockService.InstallTestHooksAndReset(hMissedLockEvent.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20));
        hMissedLockEvent.AdvanceSeconds(25);
        hMissedLockEvent.SimulatedOsSessionLocked = true; // 模拟已在锁屏界面但未触发 SessionSwitch 事件
        hMissedLockEvent.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hMissedLockEvent.DetectPresenceCallCount == 0 && SmartLockService.GetRuntimeSnapshot().IsSessionLocked,
            "E: 唤醒摄像头前 WTS 检出已锁屏必须立即拦截摄像头调用并同步锁屏状态");
    }

    private static async Task T22_SidePoseVsTrueStranger_NoFalseIntruderAlbum_MultiFaceWakeTrustAsync()
    {
        // A. 复现 11-26 21:07 真实日志：本人看副屏/侧脸（初检 0.46 -> 5s 结束 0.50，阈值 0.55）
        //    必须严格执行安全锁屏，归类为【姿态未确认】（不打红标【陌生人拦截】），且保存场景为 "姿态未确认 (0.50 < 0.55)" 的抓拍图供回看角度！
        var hSidePose = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.46, withEvidence: true)),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeStrangerResult(sim: 0.50, withEvidence: true)
            })
        };
        var settings55 = CreateOwnerSettings(idleSec: 120, alertSec: 20, countdownSec: 5, privacyCurtain: true, intruderCapture: true);
        settings55.SmartLockOwnerSimilarityThreshold = 0.55;
        SmartLockService.InstallTestHooksAndReset(hSidePose.BuildHooks(), settings55);

        hSidePose.AdvanceSeconds(30);
        hSidePose.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync(); // 0.46 -> 启动 5s 毛玻璃正脸复核
        Assert(SmartLockService.IsCountingDown, "A: 0.46 < 0.55 应启动 5s 毛玻璃正脸复核");

        hSidePose.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync(); // 启动毛玻璃连续核验并在截止时返回 0.50 -> 安全锁屏，并留存 "姿态未确认 (0.50 < 0.55)" 抓拍
        Assert(hSidePose.LockCallCount == 1, "A: 侧脸超时未转正仍必须严格执行安全锁屏");
        Assert(hSidePose.CapturedEvidence.Count == 1 &&
               hSidePose.CapturedEvidence[0].Scene == "姿态未确认 (0.50 < 0.55)" &&
               Math.Abs(hSidePose.CapturedEvidence[0].Sim - 0.50) < 0.001,
            $"A: [0.32, 0.55) 姿态未确认锁屏应保存抓拍并标注场景为 '姿态未确认 (0.50 < 0.55)'，实际留证数={hSidePose.CapturedEvidence.Count}, 场景={(hSidePose.CapturedEvidence.Count > 0 ? hSidePose.CapturedEvidence[0].Scene : "无")}");
        var sideLogs = SmartLockService.GetHistoryLogs();
        Assert(sideLogs.Any(l => l.Category == "姿态未确认") && !sideLogs.Any(l => l.Category == "陌生人拦截"),
            "A: 日志应记录为【姿态未确认】而非红标【陌生人拦截】");

        // B. 复现 11-23 11:43 真非主人场景（初检 0.25 -> 5s 结束 0.23 < 0.32，阈值 0.55）：必须记录【陌生人拦截】并保存证据！
        var hRealStranger = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.25, withEvidence: true)),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeStrangerResult(sim: 0.23, withEvidence: true)
            })
        };
        SmartLockService.InstallTestHooksAndReset(hRealStranger.BuildHooks(), settings55);
        hRealStranger.AdvanceSeconds(120);
        await SmartLockService.ProcessMonitorTickAsync();
        hRealStranger.AdvanceSeconds(5);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hRealStranger.LockCallCount == 1 && hRealStranger.CapturedEvidence.Count == 1,
            "B: 相似度 < 0.32 的真非主人超时必须锁屏并保存入侵抓拍证据");
        Assert(SmartLockService.GetHistoryLogs().Any(l => l.Category == "陌生人拦截"), "B: 应记录红标【陌生人拦截】");

        // C. 动键鼠验主遇到同框多脸 (FaceCount == 2) 且首检(10s) < 警戒(20s) 时：放行当前操作但不授予摄像头免验信任时间戳
        var hMultiWake = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult(sim: 0.72, faceCount: 2))
        };
        SmartLockService.InstallTestHooksAndReset(hMultiWake.BuildHooks(), CreateOwnerSettings(idleSec: 10, recheckSec: 60, alertSec: 20));
        // 先独处认主建立旧信任时间戳，随后推进 25s 触发同框多脸动键鼠验主
        hMultiWake.OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult(sim: 0.78, faceCount: 1));
        hMultiWake.AdvanceSeconds(10);
        await SmartLockService.ProcessMonitorTickAsync();
        hMultiWake.AdvanceSeconds(25);
        hMultiWake.OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult(sim: 0.72, faceCount: 2));
        hMultiWake.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hMultiWake.LockCallCount == 0, "C: 主人在场操作键鼠应正常放行");
        Assert(SmartLockService.GetHistoryLogs().First().Detail.Contains("同框 2 张近距人脸"), "C: 日志应明确标注同框多脸未授予免验信任期");

        // D. Windows 11 实测未知 SessionFlags=14 时通过输入桌面兜底；标准锁标志 + Default 在锁屏界面也可能出现，必须保持未知而非假解锁
        Assert(IdleDetectionService.ClassifySessionLockState(WTS_CONNECTSTATE_CLASS.WTSActive, 14, "Default") == false,
            "未知 WTS 标志 + Default 输入桌面必须判定为已解锁");
        Assert(IdleDetectionService.ClassifySessionLockState(WTS_CONNECTSTATE_CLASS.WTSActive, 14, "Winlogon") == true,
            "未知 WTS 标志 + Winlogon 输入桌面必须判定为已锁屏");
        Assert(IdleDetectionService.ClassifySessionLockState(WTS_CONNECTSTATE_CLASS.WTSActive, 14, null) == null,
            "未知 WTS 标志且输入桌面查询失败时必须保持未知");
        Assert(IdleDetectionService.ClassifySessionLockState(WTS_CONNECTSTATE_CLASS.WTSActive, 1, null) == false,
            "标准 WTS_SESSIONSTATE_UNLOCK 不得依赖输入桌面兜底");
        Assert(IdleDetectionService.ClassifySessionLockState(WTS_CONNECTSTATE_CLASS.WTSActive, 0, "Default") == null,
            "Windows 11 锁屏界面也可能返回 Default；标准锁标志与 Default 冲突时必须保持未知并等待真实解锁事件");
        _ = IdleDetectionService.TryQueryIsSessionLocked();
    }

    private static async Task T23_CameraFailureSafety_PersistentFailureLocksAsync()
    {
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeDeviceErrorResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeDeviceErrorResult()
            })
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5));

        h.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCountingDown && h.LockCallCount == 0,
            "普通摄像头异常必须进入倒计时，不得无限退避");

        h.AdvanceMilliseconds(250);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.LockCallCount == 1 && !SmartLockService.IsCountingDown,
            "倒计时结束摄像头仍不可用必须安全锁屏一次");
    }

    private static async Task T24_CameraFailureSafety_ZeroCountdownAndRecoveryAsync()
    {
        var immediate = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeDeviceErrorResult())
        };
        SmartLockService.InstallTestHooksAndReset(immediate.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 0));
        immediate.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(immediate.LockCallCount == 1, "零倒计时配置下普通摄像头异常必须立即锁屏");

        var recovered = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeDeviceErrorResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByMatch = true,
                FinalResult = MakeOwnerResult(0.82)
            })
        };
        SmartLockService.InstallTestHooksAndReset(recovered.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5));
        recovered.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        recovered.AdvanceMilliseconds(250);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(recovered.LockCallCount == 0 && !SmartLockService.IsCountingDown,
            "倒计时内确认主人必须取消锁屏");
    }

    private static async Task T25_CameraFailureSafety_KnownBusyRetriesWithoutLockAsync()
    {
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeCameraBusyResult())
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120));

        h.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(!SmartLockService.IsCountingDown && h.LockCallCount == 0,
            "确认的视频占用不得触发锁屏倒计时");
        Assert(SmartLockService.GetRuntimeSnapshot().Phase == SmartLockMonitorPhase.RetryBackoff,
            "确认的视频占用应保持默认复检退避");

        h.AdvanceSeconds(120);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.DetectPresenceCallCount == 2 && h.LockCallCount == 0,
            "确认的视频占用应按默认间隔再次检测");
    }

    private static async Task T26_UnexpectedCameraException_SafetyDeadlineAsync()
    {
        static Task<FaceDetectionResult> UnexpectedFailure() =>
            Task.FromException<FaceDetectionResult>(new InvalidOperationException("unexpected native failure"));

        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => UnexpectedFailure(),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeDeviceErrorResult()
            })
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5));

        h.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCountingDown && h.LockCallCount == 0,
            "定时巡检未预期异常必须进入安全倒计时，不得无限退避");

        h.AdvanceMilliseconds(250);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.LockCallCount == 1 && !SmartLockService.IsCountingDown,
            "未预期异常在倒计时截止仍未恢复时必须锁屏一次");

        var immediate = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => UnexpectedFailure()
        };
        SmartLockService.InstallTestHooksAndReset(immediate.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 0));
        immediate.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(immediate.LockCallCount == 1,
            "零倒计时配置下未预期异常必须立即锁屏");
    }

    private static async Task T27_ManualCleanPhotoSave_NoFaceBoxesAndUniqueFileNamesAsync()
    {
        string expectedDefaultDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "camera_photos");
        Assert(string.Equals(CameraFaceDetectionService.DefaultPhotoDirectory, expectedDefaultDir, StringComparison.OrdinalIgnoreCase),
            $"默认拍照目录应位于程序目录下 camera_photos，实际={CameraFaceDetectionService.DefaultPhotoDirectory}");

        string tempDir = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "RestoreDesktopIcons_PhotoTest_" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            // 已取消的令牌必须直接返回取消态，绝不创建目录或静默落盘
            using (var canceledCts = new CancellationTokenSource())
            {
                canceledCts.Cancel();
                var canceledRes = await CameraFaceDetectionService.CapturePhotoAsync(
                    preferredDeviceId: null,
                    outputDirectory: tempDir,
                    includePreviewImage: false,
                    cancellationToken: canceledCts.Token);
                Assert(!canceledRes.IsSuccess && canceledRes.IsCanceled, "已取消令牌调用拍照应立即返回 IsCanceled=true");
                Assert(!System.IO.Directory.Exists(tempDir), "取消的拍照绝不得创建目标目录或写入文件");
            }

            const int width = 64;
            const int height = 48;
            byte[] bgra = new byte[width * height * 4];
            // 填充纯蓝绿色 BGRA=(180, 120, 40, 255)，若存在任何红/绿框或底部信息条则像素值会显著偏移
            for (int i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = 180;
                bgra[i + 1] = 120;
                bgra[i + 2] = 40;
                bgra[i + 3] = 255;
            }

            var fixedTime = new DateTime(2026, 11, 27, 15, 30, 45, 123);
            string path1 = CameraFaceDetectionService.SaveCleanPhotoJpeg(bgra, width, height, tempDir, fixedTime);
            string path2 = CameraFaceDetectionService.SaveCleanPhotoJpeg(bgra, width, height, tempDir, fixedTime);

            Assert(System.IO.File.Exists(path1), "首张拍照文件应成功落盘");
            Assert(System.IO.File.Exists(path2), "同秒连拍第二张文件应成功落盘");
            Assert(!string.Equals(path1, path2, StringComparison.OrdinalIgnoreCase), "同秒连拍不得覆盖已有照片");

            using var bmp = new System.Drawing.Bitmap(path1);
            Assert(bmp.Width == width && bmp.Height == height, $"保存分辨率应保持 {width}x{height}，实际 {bmp.Width}x{bmp.Height}");

            // 检查中心与底部区域像素，确保无底部黑条或任何标注框覆盖
            var centerPx = bmp.GetPixel(width / 2, height / 2);
            var bottomPx = bmp.GetPixel(width / 2, height - 2);
            Assert(Math.Abs(centerPx.R - 40) <= 8 && Math.Abs(centerPx.G - 120) <= 8 && Math.Abs(centerPx.B - 180) <= 8,
                $"中心像素应为原始无框画面颜色，实际 RGB=({centerPx.R},{centerPx.G},{centerPx.B})");
            Assert(Math.Abs(bottomPx.R - 40) <= 8 && Math.Abs(bottomPx.G - 120) <= 8 && Math.Abs(bottomPx.B - 180) <= 8,
                $"底部像素不应叠加任何信息条或边框，实际 RGB=({bottomPx.R},{bottomPx.G},{bottomPx.B})");
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(tempDir))
                {
                    System.IO.Directory.Delete(tempDir, recursive: true);
                }
            }
            catch { }
        }
    }

    private static async Task T28_StartupNormalization_LegacyDisabledOrCorruptedConfigAlwaysGuardingAsync()
    {
        var h = new FakeSmartLockHarness();

        // A. 旧版配置：用户曾永久停用（SmartLockEnabled=false），升级后必须直接进入 Guarding
        var legacy = CreateOwnerSettings(ownerVerify: false);
        legacy.SmartLockEnabled = false;
        legacy.SmartLockSafetySchemaVersion = 0;
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), legacy);

        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding, "旧配置为关闭也必须启动即守护");
        Assert(SmartLockService.IsProtectionActive && SmartLockService.IsEnabled, "只读 IsEnabled 必须反映真实守护生效态");
        Assert(SmartLockService.PauseUntilUtc is null && SmartLockService.PauseRemaining is null, "启动不得恢复任何历史暂停");
        Assert(legacy.SmartLockEnabled, "启动规范化必须把原字段规范化为 true 基线，而非修改其默认值定义");
        Assert(legacy.SmartLockSafetySchemaVersion == 2, $"一次性安全架构版本必须升级，实际={legacy.SmartLockSafetySchemaVersion}");
        Assert(SmartLockService.GetHistoryLogs().Any(l => l.Category == "启动守护"), "启动守护必须写入历史审计日志");

        // B. 配置缺失/损坏回退到模型默认值（SmartLockEnabled 默认 false）同样收敛到安全方向
        var corruptedFallback = new AppSettingsModel();
        Assert(!corruptedFallback.SmartLockEnabled, "前置条件：模型默认值仍保持原语义 false，未被偷改");
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), corruptedFallback);
        Assert(SmartLockService.IsProtectionActive, "配置损坏回退默认值时仍必须守护");
        Assert(corruptedFallback.SmartLockEnabled && corruptedFallback.SmartLockSafetySchemaVersion == 2,
            "损坏配置回退后也必须完成一次性规范化");

        // C. 规范化入口幂等：重复执行不产生任何回退
        SmartLockService.NormalizeSafetySettingsOnStartup(corruptedFallback);
        Assert(corruptedFallback.SmartLockEnabled && corruptedFallback.SmartLockSafetySchemaVersion == 2, "规范化必须幂等");
        await Task.CompletedTask;
    }

    private static async Task T29_PausedStopsAllDetectionButManualLockStillWorksAsync()
    {
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult(ownerMode: false))
        };
        SmartLockService.InstallTestHooksAndReset(
            h.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, recheckSec: 120, countdownSec: 0, ownerVerify: false));

        DateTime expectedUntil = h.UtcNow.AddMinutes(30);
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(30)), "非待验状态下限时暂停必须成功");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Paused && !SmartLockService.IsProtectionActive,
            "暂停后守护必须处于 Paused 且自动保护不生效");
        Assert(SmartLockService.PauseUntilUtc == expectedUntil, "暂停截止必须等于当前 UTC + 时长");
        Assert(SmartLockService.PauseRemaining == TimeSpan.FromMinutes(30), "暂停剩余时间必须完整反映时长");

        var snapshot = SmartLockService.GetRuntimeSnapshot();
        Assert(!snapshot.IsEnabled && snapshot.ProtectionState == SmartLockProtectionState.Paused,
            "运行态快照必须与两态状态机一致");
        Assert(snapshot.PauseUntilUtc == expectedUntil && snapshot.PauseRemaining == TimeSpan.FromMinutes(30),
            "快照必须向 UI 发布暂停截止与剩余时间");

        // 20 个 Tick 共推进 300 秒，远超 60s 首检阈值，但绝不允许任何巡检/拍照/自动锁屏
        for (int i = 0; i < 20; i++)
        {
            h.AdvanceSeconds(15);
            await SmartLockService.ProcessMonitorTickAsync();
        }

        Assert(h.DetectPresenceCallCount == 0, $"暂停期间绝不巡检拍照，实际检测 {h.DetectPresenceCallCount} 次");
        Assert(h.MonitorCountdownCallCount == 0, "暂停期间绝不启动倒计时连续核验");
        Assert(h.LockCallCount == 0, "暂停期间绝不自动锁屏");
        Assert(SmartLockService.PauseRemaining == TimeSpan.FromMinutes(25), "暂停剩余时间必须随虚拟时钟精确递减");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Paused, "未到期前必须保持暂停");

        // 配置窗口“立即测试锁屏”不受暂停约束，且不得改变暂停状态
        bool manualLocked = SmartLockService.LockWorkStationNow("配置窗口手动测试锁屏");
        Assert(manualLocked && h.LockCallCount == 1, "手动测试锁屏在暂停期间仍必须可用");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Paused && SmartLockService.PauseUntilUtc == expectedUntil,
            "手动测试锁屏不得篡改暂停状态与截止时刻");
    }

    private static async Task T30_AutoExpiredResumesGuardingAndDetectionPipelineAsync()
    {
        // (A) 暂停到期且用户在座：到期当拍立刻调用摄像头、不锁屏、进入 InPresenceHolding，随后离开再过 RecheckIntervalSeconds 后正常锁屏
        int callCountA = 0;
        var hA = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) =>
            {
                callCountA++;
                return Task.FromResult(callCountA == 1 ? MakeBasicFaceResult() : MakeNoFaceResult(ownerMode: false));
            }
        };
        SmartLockService.InstallTestHooksAndReset(
            hA.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, recheckSec: 30, countdownSec: 0, ownerVerify: false));

        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(1)), "A: 一分钟限时暂停必须成功");
        hA.AdvanceSeconds(30);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Paused && hA.DetectPresenceCallCount == 0,
            "A: 未到期绝不提前恢复或调用摄像头");

        hA.AdvanceSeconds(31);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding, "A: 到期必须自动恢复守护");
        Assert(SmartLockService.PauseUntilUtc is null && SmartLockService.PauseRemaining is null, "A: 恢复后暂停状态必须彻底清零");
        Assert(hA.DetectPresenceCallCount == 1, $"A: 暂停到期当拍必须立即调用摄像头巡检，实际={hA.DetectPresenceCallCount}");
        Assert(hA.LockCallCount == 0 && !SmartLockService.IsCountingDown, "A: 用户在座时不得锁屏");
        Assert(SmartLockService.GetRuntimeSnapshot().Phase == SmartLockMonitorPhase.InPresenceHolding,
            "A: 暂停到期检出用户在座后应直接进入 InPresenceHolding");
        var logsA = SmartLockService.GetHistoryLogs();
        Assert(logsA.Any(l => l.Category == "恢复守护" && l.Detail.Contains("到期")),
            "A: 到期恢复必须写入区别于手动恢复的审计日志");
        Assert(logsA.Any(l => l.Detail.Contains("暂停到期立即巡检")),
            "A: 到期立即巡检日志前缀应标明暂停到期立即巡检，避免出现易误解的空闲 0s");

        // 随后用户离席，再过 RecheckIntervalSeconds (30s) 后正常锁屏
        hA.AdvanceSeconds(30);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hA.DetectPresenceCallCount == 2 && hA.LockCallCount == 1,
            "A: 用户离开并经过复检间隔后应正常检测并锁屏");

        // (B) 暂停到期且用户已离席（countdownSec: 0）：到期当拍立刻检测并锁屏，不再空等 IdleThresholdSeconds
        var hB = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult(ownerMode: false))
        };
        SmartLockService.InstallTestHooksAndReset(
            hB.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, countdownSec: 0, ownerVerify: false));
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(1)), "B: 暂停必须成功");
        hB.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding, "B: 到期必须恢复 Guarding");
        Assert(hB.DetectPresenceCallCount == 1 && hB.LockCallCount == 1,
            $"B: 暂停到期用户已离席且 0s 倒计时必须当拍立刻检测并锁屏，实际 Detect={hB.DetectPresenceCallCount}, Lock={hB.LockCallCount}");

        // (C) 暂停到期但系统已锁屏（SimulatedOsSessionLocked = true）：恢复为 Guarding 但绝不调用摄像头
        var hC = new FakeSmartLockHarness
        {
            SimulatedOsSessionLocked = false,
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult(ownerMode: false))
        };
        SmartLockService.InstallTestHooksAndReset(
            hC.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, countdownSec: 0, ownerVerify: false));
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(1)), "C: 暂停必须成功");
        hC.SimulatedOsSessionLocked = true; // 模拟暂停期间用户按 Win+L 锁屏
        hC.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding, "C: 到期必须恢复 Guarding");
        Assert(SmartLockService.GetRuntimeSnapshot().IsSessionLocked, "C: 到期强制查询会话锁屏态后应同步为已锁屏");
        Assert(hC.DetectPresenceCallCount == 0 && hC.LockCallCount == 0,
            $"C: 系统已锁屏时到期恢复绝不得误抢摄像头或二次锁屏，实际 Detect={hC.DetectPresenceCallCount}, Lock={hC.LockCallCount}");
    }

    private static async Task T31_RepeatedPauseOverridesDeadlineAndManualResumeIdempotentAsync()
    {
        var h = new FakeSmartLockHarness();
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(ownerVerify: false));

        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(30)), "首次暂停必须成功");
        h.AdvanceSeconds(600);

        // 重复暂停：从本次操作时刻覆盖重新计时，不累加、不保留旧截止
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(15)), "暂停中再次暂停必须成功");
        Assert(SmartLockService.PauseUntilUtc == h.UtcNow.AddMinutes(15), "重复暂停必须覆盖为新截止时刻而非累加");
        Assert(SmartLockService.PauseRemaining == TimeSpan.FromMinutes(15), "重复暂停后剩余时间必须等于新时长");
        Assert(SmartLockService.GetHistoryLogs().Count(l => l.Category == "暂停守护") == 2, "两次暂停都必须留痕");

        Assert(SmartLockService.ResumeProtection(), "手动恢复必须成功");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding && SmartLockService.IsProtectionActive,
            "手动恢复后立即回到守护");
        Assert(SmartLockService.PauseUntilUtc is null && SmartLockService.PauseRemaining is null, "手动恢复必须清空暂停截止与剩余");
        Assert(SmartLockService.GetHistoryLogs().Any(l => l.Category == "恢复守护" && l.Detail.Contains("手动")),
            "手动恢复必须写入手动语义的审计日志");

        int logCount = SmartLockService.GetHistoryLogs().Count;
        Assert(SmartLockService.ResumeProtection(), "已处于守护时重复恢复应幂等返回成功");
        Assert(SmartLockService.GetHistoryLogs().Count == logCount, "幂等恢复不得重复刷审计日志");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding, "幂等恢复后状态保持守护");
        await Task.CompletedTask;
    }

    private static async Task T32_PauseRejectedDuringOwnerVerificationPendingAsync()
    {
        // A. 警戒武装待验期间：暂停必须被拒绝并立即拉起验主；原主人通过后才允许暂停
        var hAlert = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult(sim: 0.86))
        };
        SmartLockService.InstallTestHooksAndReset(hAlert.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20));
        hAlert.AdvanceSeconds(25);
        Assert(SmartLockService.IsAlertArmedPendingVerification, "前置条件：空闲满 20s 后警戒必须已武装待验");

        Assert(!SmartLockService.PauseProtection(TimeSpan.FromMinutes(30)), "警戒待验期间暂停必须被拒绝");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding && SmartLockService.PauseUntilUtc is null,
            "被拒绝的暂停不得留下任何暂停痕迹");
        Assert(hAlert.DetectPresenceCallCount == 1, "拦截暂停必须立即触发静默验主而非等待下个 Tick");
        Assert(!SmartLockService.IsAlertArmedPendingVerification, "原主人验主通过后警戒待验应解除");
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(30)), "主人身份明确后必须允许限时暂停");

        // B. 在途认主定时巡检期间同样属于认主待验，暂停必须被拒绝且不打断在途核验
        var pendingCheck = new TaskCompletionSource<FaceDetectionResult>();
        var hOwnerCheck = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => pendingCheck.Task
        };
        SmartLockService.InstallTestHooksAndReset(hOwnerCheck.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20));
        hOwnerCheck.AdvanceSeconds(60);
        Task inFlightTick = SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCheckingCamera, "前置条件：认主定时巡检必须在途");

        Assert(!SmartLockService.PauseProtection(TimeSpan.FromMinutes(30)), "在途认主巡检期间暂停必须被拒绝");
        Assert(SmartLockService.IsCheckingCamera, "被拒绝的暂停不得取消在途认主核验");

        pendingCheck.SetResult(MakeOwnerResult(sim: 0.83));
        await inFlightTick;
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding, "整个过程中保护状态必须始终为守护");
        Assert(hOwnerCheck.LockCallCount == 0, "主人在岗巡检不得误锁屏");
    }

    private static async Task T33_RestartAndCrashRestartNeverRestorePauseAsync()
    {
        var h = new FakeSmartLockHarness();
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(ownerVerify: false));
        Assert(SmartLockService.PauseProtection(TimeSpan.FromHours(4)), "长时间暂停必须成功（用于验证重启清零）");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Paused, "前置条件：必须确实处于暂停");

        // 正常重启：新进程只可能读到规范化后的配置，暂停仅存在内存，必然丢失
        var restartedSettings = CreateOwnerSettings(ownerVerify: false);
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), restartedSettings);
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding, "正常重启必须直接守护");
        Assert(SmartLockService.PauseUntilUtc is null && SmartLockService.PauseRemaining is null, "重启后暂停必须清零");

        // 崩溃后由看门狗/指示器拉起：走同一启动路径，同样不得恢复暂停
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(45)), "再次暂停必须成功");
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(ownerVerify: false));
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding && SmartLockService.PauseUntilUtc is null,
            "崩溃重启同样必须直接守护且不恢复暂停");

        // 结构性保证：配置模型上不存在任何 Pause 字段，暂停在物理上无法被持久化
        bool hasPausePersistence = typeof(AppSettingsModel)
            .GetProperties()
            .Any(p => p.Name.Contains("Pause", StringComparison.OrdinalIgnoreCase));
        Assert(!hasPausePersistence, "暂停状态绝不允许通过配置模型持久化到 settings.json");
        await Task.CompletedTask;
    }

    private static async Task T34_SleepAcrossDeadlineAndSystemClockChangeAsync()
    {
        var h = new FakeSmartLockHarness();
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(ownerVerify: false));

        // A. 系统休眠跨过暂停截止：期间没有任何 Tick，唤醒后首个有效 Tick 必须自动恢复
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(15)), "暂停必须成功");
        h.AdvanceSeconds(3600);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding && SmartLockService.PauseUntilUtc is null,
            "休眠跨期后首个有效 Tick 必须恢复守护");

        // B. 系统时间回拨：实时 UTC 比较下不得提前恢复，也不得篡改既定截止时刻
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(15)), "再次暂停必须成功");
        DateTime deadline = SmartLockService.PauseUntilUtc!.Value;
        h.UtcNow = h.UtcNow.AddMinutes(-10);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Paused, "系统时间回拨不得造成提前恢复");
        Assert(SmartLockService.PauseUntilUtc == deadline, "系统时间变化不得改写已确定的暂停截止时刻");

        // C. 系统时间快进跨过截止：必须按实时 UTC 自动恢复
        h.UtcNow = deadline.AddSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding, "跨过截止时刻后必须自动恢复守护");
        Assert(SmartLockService.PauseRemaining is null, "恢复后不再存在暂停剩余时间");
    }

    private static async Task T35_InflightCameraResultInvalidatedByPauseAsync()
    {
        var pendingDetection = new TaskCompletionSource<FaceDetectionResult>();
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => pendingDetection.Task
        };
        SmartLockService.InstallTestHooksAndReset(
            h.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, countdownSec: 5, ownerVerify: false));

        h.AdvanceSeconds(60);
        Task inFlightTick = SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCheckingCamera, "前置条件：基础模式巡检必须在途挂起");

        // 基础模式不属于认主待验，允许暂停；暂停必须使旧异步结果失效
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(30)), "非认主待验的在途基础巡检期间允许限时暂停");
        pendingDetection.SetResult(MakeNoFaceResult(ownerMode: false));
        await inFlightTick;

        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Paused, "旧异步结果不得把状态改回守护");
        Assert(!SmartLockService.IsCountingDown, "暂停后返回的旧无人结果绝不得启动锁屏倒计时");
        Assert(h.LockCallCount == 0 && h.MonitorCountdownCallCount == 0, "暂停后旧结果绝不得引发锁屏或连续核验");

        // 到期后状态机必须自愈，不因为曾被取消的在途操作而卡死
        h.AdvanceSeconds(1801);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding, "到期后必须从暂停正常自愈回守护");
    }

    private static async Task T36_PauseDurationClampingAndGuardStatusContractAsync()
    {
        var h = new FakeSmartLockHarness();
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(ownerVerify: false));

        // 下限钳制：10 秒 -> 1 分钟
        Assert(SmartLockService.PauseProtection(TimeSpan.FromSeconds(10)), "短时长暂停必须被接受并钳制");
        Assert(SmartLockService.PauseUntilUtc == h.UtcNow.AddMinutes(1), "低于下限必须钳制为最小 1 分钟");

        // 上限钳制：7 天 -> 24 小时（1440 分钟），任何时长都有限期
        Assert(SmartLockService.PauseProtection(TimeSpan.FromDays(7)), "超时长暂停必须被接受并钳制");
        Assert(SmartLockService.PauseUntilUtc == h.UtcNow.AddMinutes(SmartLockGuardLimits.MaxPauseMinutes),
            "超过上限必须钳制为 24 小时安全上限");

        // 非法输入：零时长/负时长绝不产生永久暂停
        Assert(SmartLockService.PauseProtection(TimeSpan.Zero), "零时长不得被解释为永久停用");
        Assert(SmartLockService.PauseRemaining > TimeSpan.Zero && SmartLockService.PauseRemaining <= TimeSpan.FromMinutes(1),
            "零时长必须钳制为最小 1 分钟限期");
        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(-5)), "负时长不得被拒绝为异常或解释为永久停用");
        Assert(SmartLockService.PauseRemaining > TimeSpan.Zero && SmartLockService.PauseRemaining <= TimeSpan.FromMinutes(1),
            "负时长同样必须钳制为最小 1 分钟限期");

        // 心跳快照契约：序号单调递增、PID 真实、非显式退出、状态与暂停截止一致
        var first = SmartLockService.GetGuardStatus();
        var second = SmartLockService.GetGuardStatus();
        Assert(second.Sequence > first.Sequence, "心跳序号必须单调递增，供指示器丢弃乱序旧快照");
        Assert(first.ProcessId == Environment.ProcessId, "快照必须携带真实主进程 PID");
        Assert(!first.ExplicitShutdown, "正常运行时不得误报显式退出");
        Assert(first.ProtectionState == SmartLockProtectionState.Paused && first.PauseUntilUtc == SmartLockService.PauseUntilUtc,
            "快照必须如实发布两态状态与暂停截止");
        Assert(first.HeartbeatUtc == h.UtcNow && first.MonitorLoopLastTickUtc != DateTime.MinValue,
            "心跳与主循环 Tick 时间必须来自虚拟时钟且已初始化");
        Assert(first.SelfCheckPassed, "启动后主循环刚推进时保护自检必须通过");

        // 主循环假活：30 秒无 Tick -> 自检必须失败，绝不显示虚假健康绿色
        h.AdvanceSeconds(30);
        Assert(!SmartLockService.GetGuardStatus().SelfCheckPassed, "主循环超过超时阈值未推进必须自检失败");
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.GetGuardStatus().SelfCheckPassed, "主循环恢复推进后自检必须重新通过");
    }

    private static async Task T37_CameraDegradationNeverBecomesPermanentDisableAsync()
    {
        // A. 摄像头被外部应用占用：只进入退化，保持守护、不锁屏、不停表；恢复后退化原因必须清除
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeCameraBusyResult())
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, recheckSec: 120));
        h.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();

        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding && SmartLockService.IsProtectionActive,
            "摄像头异常绝不得转化为永久关闭");
        Assert(h.LockCallCount == 0 && !SmartLockService.IsCountingDown, "外部占用属于已知兼容场景，不得误锁屏");
        var degraded = SmartLockService.GetGuardStatus();
        Assert(!string.IsNullOrWhiteSpace(degraded.DegradedReason) && degraded.DegradedReason.Contains("占用"),
            $"占用异常必须上报退化原因供胶囊显示橙色，实际={degraded.DegradedReason ?? "null"}");

        h.OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeOwnerResult(sim: 0.88));
        h.AdvanceSeconds(121);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.GetGuardStatus().DegradedReason is null, "摄像头检测恢复成功后退化原因必须清除");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding && h.LockCallCount == 0,
            "主人在岗恢复后必须继续健康守护");

        // B. 硬件失效 + 零倒计时：按安全策略锁屏，但运行态仍是 Guarding 而非关闭，且必须上报退化
        var hMissing = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeHardwareMissingResult())
        };
        SmartLockService.InstallTestHooksAndReset(hMissing.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 0));
        hMissing.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();

        Assert(hMissing.LockCallCount == 1, "硬件失效且零倒计时配置下必须执行安全锁屏");
        Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding && SmartLockService.IsEnabled,
            "即使安全锁屏后也不存在第三种永久关闭状态");
        Assert(!string.IsNullOrWhiteSpace(SmartLockService.GetGuardStatus().DegradedReason),
            "硬件失效必须上报退化原因，不得显示健康绿色");
    }

    private static async Task T38_UniqueTransitionEntryValidationMatrixAsync()
    {
        DateTime nowUtc = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        DateTime futureDeadline = nowUtc.AddMinutes(10);
        DateTime pastDeadline = nowUtc.AddSeconds(-1);
        const SmartLockProtectionState guarding = SmartLockProtectionState.Guarding;
        const SmartLockProtectionState paused = SmartLockProtectionState.Paused;
        TimeSpan duration = TimeSpan.FromMinutes(15);

        bool Validate(
            SmartLockProtectionState current,
            SmartLockProtectionState target,
            TimeSpan? pauseDuration,
            SmartLockService.ProtectionTransitionTrigger trigger,
            bool shuttingDown = false,
            bool sensitivePending = false,
            DateTime? deadline = null) =>
            SmartLockService.ValidateProtectionTransition(
                current, target, pauseDuration, trigger, nowUtc, deadline, shuttingDown, sensitivePending);

        // 关闭中：任何目标与触发源都必须被拒绝
        Assert(!Validate(guarding, paused, duration, SmartLockService.ProtectionTransitionTrigger.ManualPause, shuttingDown: true),
            "程序关闭中不得接受暂停");
        Assert(!Validate(paused, guarding, null, SmartLockService.ProtectionTransitionTrigger.AutoExpired, shuttingDown: true, deadline: pastDeadline),
            "程序关闭中不得再发生到期迁移");

        // 非法目标状态：绝不存在第三种运行态
        Assert(!Validate(guarding, (SmartLockProtectionState)99, duration, SmartLockService.ProtectionTransitionTrigger.ManualPause),
            "非法目标状态必须被拒绝");

        // 启动规范化：只进入 Guarding，且不受认主待验与历史暂停影响
        Assert(!Validate(guarding, paused, duration, SmartLockService.ProtectionTransitionTrigger.Startup),
            "启动触发源绝不允许进入暂停");
        Assert(Validate(guarding, guarding, null, SmartLockService.ProtectionTransitionTrigger.Startup),
            "启动进入守护必须合法");
        Assert(Validate(paused, guarding, null, SmartLockService.ProtectionTransitionTrigger.Startup, sensitivePending: true, deadline: futureDeadline),
            "启动恢复优先级最高，必须能直接清零历史暂停");

        // 暂停：只接受带时长的手动暂停命令，认主待验期间拒绝
        Assert(!Validate(guarding, paused, duration, SmartLockService.ProtectionTransitionTrigger.AutoExpired),
            "到期触发源不得制造暂停");
        Assert(!Validate(guarding, paused, duration, SmartLockService.ProtectionTransitionTrigger.ManualResume),
            "恢复触发源不得制造暂停");
        Assert(!Validate(guarding, paused, null, SmartLockService.ProtectionTransitionTrigger.ManualPause),
            "缺失时长的暂停必须被拒绝，杜绝无限期暂停");
        Assert(!Validate(guarding, paused, duration, SmartLockService.ProtectionTransitionTrigger.ManualPause, sensitivePending: true),
            "认主待验期间暂停必须被拒绝");
        Assert(Validate(guarding, paused, duration, SmartLockService.ProtectionTransitionTrigger.ManualPause),
            "非待验的带时长手动暂停必须合法");
        Assert(Validate(paused, paused, duration, SmartLockService.ProtectionTransitionTrigger.ManualPause, deadline: futureDeadline),
            "暂停中的重复暂停覆盖必须合法");

        // 手动恢复：无论当前处于哪一态都合法（幂等早退由迁移函数处理）
        Assert(Validate(guarding, guarding, null, SmartLockService.ProtectionTransitionTrigger.ManualResume),
            "守护中重复手动恢复合法（幂等）");
        Assert(Validate(paused, guarding, null, SmartLockService.ProtectionTransitionTrigger.ManualResume, deadline: futureDeadline),
            "暂停中手动恢复合法");

        // 未知触发源不得进入 Guarding
        Assert(!Validate(paused, guarding, null, (SmartLockService.ProtectionTransitionTrigger)99, deadline: pastDeadline),
            "未定义触发源必须被拒绝");

        // 到期恢复门控：只有 Paused 且已到截止时刻才允许
        Assert(!Validate(guarding, guarding, null, SmartLockService.ProtectionTransitionTrigger.AutoExpired),
            "非暂停状态不存在到期恢复");
        Assert(!Validate(paused, guarding, null, SmartLockService.ProtectionTransitionTrigger.AutoExpired, deadline: futureDeadline),
            "未到截止时刻不得提前恢复");
        Assert(Validate(paused, guarding, null, SmartLockService.ProtectionTransitionTrigger.AutoExpired, deadline: pastDeadline),
            "已到截止时刻必须允许自动恢复");
        Assert(Validate(paused, guarding, null, SmartLockService.ProtectionTransitionTrigger.AutoExpired),
            "暂停但缺失截止时刻时必须按安全方向允许恢复");
        await Task.CompletedTask;
    }

    private static async Task T39_PauseDurationDeadlineRecoveryMatrixAsync()
    {
        // 离线守护（智能离席锁屏）限时暂停的“时间静态条件”全档位到期恢复矩阵：
        // 覆盖最短 1 分钟(MinPauseMinutes)、常用档位与最长 24 小时(MaxPauseMinutes)，
        // 逐一验证：截止时刻精确性、到期前 1ms 不恢复、恰好到期(now==deadline)即恢复、到期后必恢复、重设不累加。
        int[] pauseMinutesMatrix = [1, 5, 15, 30, 60, 120, 240, 360, 720, SmartLockGuardLimits.MaxPauseMinutes];

        var h = new FakeSmartLockHarness();
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(ownerVerify: false));

        foreach (int minutes in pauseMinutesMatrix)
        {
            // A. 逐档位设置：截止必须精确等于“设置时刻 + 档位”，剩余必须精确等于该档位（无累计、无偏差）
            DateTime setAt = h.UtcNow;
            Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(minutes)),
                $"{minutes} 分钟档位暂停必须被接受");
            Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Paused,
                $"{minutes} 分钟档位暂停后必须处于 Paused");

            DateTime expectedDeadline = setAt.AddMinutes(minutes);
            Assert(SmartLockService.PauseUntilUtc == expectedDeadline,
                $"{minutes} 分钟档位截止必须精确等于设置时刻+档位：期望 {expectedDeadline:O}，实际 {SmartLockService.PauseUntilUtc:O}");
            Assert(SmartLockService.PauseRemaining == TimeSpan.FromMinutes(minutes),
                $"{minutes} 分钟档位设置瞬间剩余必须精确等于 {minutes} 分钟，实际 {SmartLockService.PauseRemaining}");

            // B. 到期前 1 毫秒：静态门控必须拒绝自动恢复（未到期绝不提前恢复）
            Assert(!SmartLockService.ValidateProtectionTransition(
                    SmartLockProtectionState.Paused, SmartLockProtectionState.Guarding, null,
                    SmartLockService.ProtectionTransitionTrigger.AutoExpired,
                    expectedDeadline.AddMilliseconds(-1), expectedDeadline, isShuttingDown: false, isSensitiveActionPending: false),
                $"{minutes} 分钟档位到期前 1ms 不得满足恢复条件");

            // C. 恰好到期（now == deadline）：静态门控必须允许恢复（>= 边界含等号）
            Assert(SmartLockService.ValidateProtectionTransition(
                    SmartLockProtectionState.Paused, SmartLockProtectionState.Guarding, null,
                    SmartLockService.ProtectionTransitionTrigger.AutoExpired,
                    expectedDeadline, expectedDeadline, isShuttingDown: false, isSensitiveActionPending: false),
                $"{minutes} 分钟档位恰好到期(now==deadline)必须满足恢复条件");

            // D. 到期后 1 秒：静态门控必须允许恢复
            Assert(SmartLockService.ValidateProtectionTransition(
                    SmartLockProtectionState.Paused, SmartLockProtectionState.Guarding, null,
                    SmartLockService.ProtectionTransitionTrigger.AutoExpired,
                    expectedDeadline.AddSeconds(1), expectedDeadline, isShuttingDown: false, isSensitiveActionPending: false),
                $"{minutes} 分钟档位到期后必须满足恢复条件");

            // E. 端到端真实主循环：到期前 1ms 保持 Paused；恰好到期自动恢复 Guarding 并清空暂停痕迹
            h.UtcNow = expectedDeadline.AddMilliseconds(-1);
            await SmartLockService.ProcessMonitorTickAsync();
            Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Paused,
                $"{minutes} 分钟档位到期前 1ms 真实 Tick 必须保持 Paused");
            Assert(SmartLockService.PauseRemaining is { } remainPre && remainPre > TimeSpan.Zero && remainPre <= TimeSpan.FromMilliseconds(1),
                $"{minutes} 分钟档位到期前 1ms 剩余应钳制在 (0,1ms]，实际 {SmartLockService.PauseRemaining}");

            h.UtcNow = expectedDeadline;
            await SmartLockService.ProcessMonitorTickAsync();
            Assert(SmartLockService.ProtectionState == SmartLockProtectionState.Guarding,
                $"{minutes} 分钟档位恰好到期真实 Tick 必须自动恢复 Guarding");
            Assert(SmartLockService.PauseUntilUtc is null && SmartLockService.PauseRemaining is null,
                $"{minutes} 分钟档位到期恢复后暂停截止与剩余必须彻底清零");
        }

        // F. 重新设置暂停时长：大档位→小档位连续重设，每次都必须从“本次重设时刻”重新计算而非累加旧时长
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(ownerVerify: false));
        int[] resetMinutes = [SmartLockGuardLimits.MaxPauseMinutes, 5, 60, 1];
        foreach (int minutes in resetMinutes)
        {
            DateTime resetAt = h.UtcNow;
            Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(minutes)),
                $"重设为 {minutes} 分钟必须成功");
            Assert(SmartLockService.PauseUntilUtc == resetAt.AddMinutes(minutes),
                $"重设为 {minutes} 分钟截止必须从本次重设时刻重新计算而非累加：期望 {resetAt.AddMinutes(minutes):O}，实际 {SmartLockService.PauseUntilUtc:O}");
            Assert(SmartLockService.PauseRemaining == TimeSpan.FromMinutes(minutes),
                $"重设为 {minutes} 分钟后剩余必须等于新档位，实际 {SmartLockService.PauseRemaining}");
            h.AdvanceSeconds(minutes * 60.0 / 3.0);
        }
    }

    private static async Task T40_WakeInput_AdaptiveDelayCurtain_Bounds500To1500_FastZeroCurtain_SlowShieldAndCleanupAsync()
    {
        // (A) 初始默认延迟 800ms；学到本机快识别 250ms 后夹紧下限 500ms；学到慢识别 1600ms 后硬封顶上限 1500ms
        var hBounds = new FakeSmartLockHarness();
        SmartLockService.InstallTestHooksAndReset(hBounds.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, privacyCurtain: true));
        Assert(SmartLockService.GetEffectiveWakeCurtainDelayMs() == SmartLockService.WakeInputCurtainDefaultDelayMs,
            $"A: 初始默认自适应延迟应为 800ms，实际={SmartLockService.GetEffectiveWakeCurtainDelayMs()}ms");

        SmartLockService.NotifyManualCameraCheckResult(MakeOwnerResult(sim: 0.85, elapsedMs: 250));
        Assert(SmartLockService.GetEffectiveWakeCurtainDelayMs() == SmartLockService.WakeInputCurtainMinDelayMs,
            $"A: 学到 250ms 快识别后 (+200=450) 应夹紧至下限 500ms，实际={SmartLockService.GetEffectiveWakeCurtainDelayMs()}ms");

        // 连续输入慢识别 1600ms 推动 EMA 超过 1300ms -> 必须死守硬封顶上限 1500ms
        for (int i = 0; i < 12; i++)
        {
            SmartLockService.NotifyManualCameraCheckResult(MakeOwnerResult(sim: 0.85, elapsedMs: 1600));
        }
        Assert(SmartLockService.GetEffectiveWakeCurtainDelayMs() == SmartLockService.WakeInputCurtainMaxDelayMs,
            $"A: 慢识别学习后必须硬封顶至上限 1500ms，实际={SmartLockService.GetEffectiveWakeCurtainDelayMs()}ms");

        // (B) 动键鼠在延迟内认出主人 -> 全程 0 遮罩（ShowCurtainVerifyingCalls == 0 && !CurtainActive）
        var fastTcs = new TaskCompletionSource<FaceDetectionResult>();
        var hFast = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => fastTcs.Task
        };
        SmartLockService.InstallTestHooksAndReset(hFast.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, privacyCurtain: true));
        hFast.AdvanceSeconds(25);
        hFast.SimulateUserInputNow();
        Task fastTick = SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCheckingCamera && !hFast.CurtainActive && hFast.ShowCurtainVerifyingCalls == 0,
            "B: 动键鼠初检启动瞬间绝不能在 15ms 内立刻加遮罩");
        Assert(hFast.LastRequestedDelayMs == 800, $"B: 延迟定时器应按默认 800ms 调度，实际={hFast.LastRequestedDelayMs}ms");

        fastTcs.SetResult(MakeOwnerResult(sim: 0.88, elapsedMs: 320));
        await fastTick;
        Assert(hFast.ShowCurtainVerifyingCalls == 0 && !hFast.CurtainActive && hFast.LockCallCount == 0,
            "B: 延迟内认出主人必须全程 0 遮罩放行");

        // (C) 动键鼠超过延迟 -> 立刻弹罩兜底，随后认出主人 -> 立刻撤罩
        var slowTcs = new TaskCompletionSource<FaceDetectionResult>();
        var hSlow = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => slowTcs.Task
        };
        SmartLockService.InstallTestHooksAndReset(hSlow.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, privacyCurtain: true));
        hSlow.AdvanceSeconds(25);
        hSlow.SimulateUserInputNow();
        Task slowTick = SmartLockService.ProcessMonitorTickAsync();
        Assert(!hSlow.CurtainActive, "C: 延迟到期前不应弹罩");

        hSlow.TriggerWakeCurtainDelay();
        Assert(hSlow.ShowCurtainVerifyingCalls == 1 && hSlow.CurtainActive, "C: 超过延迟仍未确认必须立刻弹罩兜底");

        slowTcs.SetResult(MakeOwnerResult(sim: 0.86, elapsedMs: 1100));
        await slowTick;
        Assert(!hSlow.CurtainActive && hSlow.CurtainDismissCalls >= 1 && hSlow.LockCallCount == 0,
            "C: 弹罩后认出主人必须立刻撤罩恢复桌面");

        // (D1) 弹罩后摄像头返回占用/取消/异常 -> finally 必须撤罩绝不卡死
        foreach (var failureKind in new[] { "busy", "cancel", "exception" })
        {
            var errTcs = new TaskCompletionSource<FaceDetectionResult>();
            var hErr = new FakeSmartLockHarness
            {
                OnDetectPresence = (_, _, _, _) => errTcs.Task
            };
            SmartLockService.InstallTestHooksAndReset(hErr.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, privacyCurtain: true));
            hErr.AdvanceSeconds(25);
            hErr.SimulateUserInputNow();
            Task errTick = SmartLockService.ProcessMonitorTickAsync();
            hErr.TriggerWakeCurtainDelay();
            Assert(hErr.CurtainActive, $"D1[{failureKind}]: 前置应已弹罩");

            if (failureKind == "busy")
                errTcs.SetResult(MakeCameraBusyResult());
            else if (failureKind == "cancel")
                errTcs.SetResult(new FaceDetectionResult { IsSuccess = false, IsCanceled = true, UsedOwnerVerification = true });
            else
                errTcs.SetException(new InvalidOperationException("simulated camera crash"));

            await errTick;
            Assert(!hErr.CurtainActive && hErr.CurtainDismissCalls >= 1,
                $"D1[{failureKind}]: 弹罩后发生 {failureKind} 时 finally 必须撤罩不卡死");
        }

        // (D2) 延迟内极速命中真陌生人 (<0.20) -> 锁屏前补弹防闪屏遮罩并保持锁屏
        var hFastStranger = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.08, withEvidence: true))
        };
        SmartLockService.InstallTestHooksAndReset(hFastStranger.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, privacyCurtain: true));
        hFastStranger.AdvanceSeconds(25);
        hFastStranger.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hFastStranger.LockCallCount == 1 && hFastStranger.CurtainHoldingForLock && hFastStranger.ShowCurtainVerifyingCalls >= 1,
            "D2: 延迟内极速命中真陌生人必须在锁屏前补弹遮罩并保持至系统锁屏");
    }

    private static async Task T41_ScheduledHandsOff_StrangerInstantCurtain_SidePoseSilentAndShieldFlipAsync()
    {
        // (A) 没动键鼠定时巡检命中明确真陌生人 (<0.20) -> 立刻遮罩 + 留证 + 瞬锁
        var hTrueStranger = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.12, withEvidence: true))
        };
        SmartLockService.InstallTestHooksAndReset(hTrueStranger.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, privacyCurtain: true));
        hTrueStranger.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hTrueStranger.LockCallCount == 1 && hTrueStranger.CurtainHoldingForLock && hTrueStranger.CapturedEvidence.Count == 1,
            "A: 定时巡检命中真陌生人 (<0.20) 必须第一时间遮罩+留证+瞬锁");
        Assert(!SmartLockService.IsCountingDown, "A: 真陌生人瞬锁不应进入倒计时");

        // (B) 没动键鼠定时巡检命中疑似非主人 (0.25 in [0.20, 0.32)) -> 立刻弹遮罩进 5s 复核
        var hSuspect = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.25, withEvidence: true))
        };
        SmartLockService.InstallTestHooksAndReset(hSuspect.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, privacyCurtain: true));
        hSuspect.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCountingDown && hSuspect.CurtainActive && hSuspect.CurtainShowCountdownCalls == 1,
            "B: 定时巡检命中疑似非主人 (0.25) 必须第一时间弹出全屏毛玻璃进入 5s 复核");
        Assert(!SmartLockService.GetGuardStatus().IsAttentionVerifying, "B: 已弹遮罩时不应启动静默盾牌翻转");

        // (C) 没动键鼠定时巡检命中暗光侧脸 (0.38, 阈值 0.45) -> 无遮罩静默复核，首轮未认出触发盾牌翻转，认主通过后停翻且全程 0 遮罩
        bool flipSeenOnPoll1 = false;
        var hSidePose = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeStrangerResult(sim: 0.38, withEvidence: true)),
            OnMonitorCountdown = (_, _, _, _, _, _, _, onUpdate, _) =>
            {
                onUpdate?.Invoke(new CountdownPollUpdate
                {
                    PollAttempt = 1,
                    SampleResult = MakeStrangerResult(sim: 0.40, withEvidence: false)
                });
                flipSeenOnPoll1 = SmartLockService.GetGuardStatus().IsAttentionVerifying;
                return Task.FromResult(new CountdownMonitorResult
                {
                    CompletedByMatch = true,
                    FinalResult = MakeOwnerResult(sim: 0.85)
                });
            }
        };
        SmartLockService.InstallTestHooksAndReset(hSidePose.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, privacyCurtain: true));
        hSidePose.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCountingDown && !hSidePose.CurtainActive && SmartLockService.GetRuntimeSnapshot().IsSilentCountdown,
            "C: 定时巡检暗光侧脸 (0.38) 必须进入无遮罩静默复核");

        hSidePose.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(flipSeenOnPoll1, "C: 静默复核首轮未认出主人必须触发盾牌翻转 (IsAttentionVerifying=true)");
        Assert(!SmartLockService.IsCountingDown && !SmartLockService.GetGuardStatus().IsAttentionVerifying,
            "C: 认主通过后必须停止翻转恢复常绿");
        Assert(hSidePose.CurtainShowCountdownCalls == 0 && !hSidePose.CurtainActive && hSidePose.LockCallCount == 0,
            "C: 暗光侧脸静默复核认主通过必须全程 0 遮罩且不锁屏");
    }

    private static async Task T42_SilentScheduledCountdown_EscalatesToCurtainOnStrangerOrInputOrDeadlineAsync()
    {
        // (A) 静默复核期间轮询命中明确陌生人 (0.15) -> 立刻停翻盾牌并弹出全屏遮罩
        var monitorTcsA = new TaskCompletionSource<CountdownMonitorResult>();
        Action<CountdownPollUpdate>? capturedOnUpdateA = null;
        var hA = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, _, onUpdate, _) =>
            {
                capturedOnUpdateA = onUpdate;
                return monitorTcsA.Task;
            }
        };
        SmartLockService.InstallTestHooksAndReset(hA.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, privacyCurtain: true));
        hA.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync(); // 进入静默复核
        Assert(SmartLockService.IsCountingDown && !hA.CurtainActive, "A: 前置应处于无遮罩静默复核");

        hA.AdvanceMilliseconds(250);
        Task pollTaskA = SmartLockService.ProcessMonitorTickAsync();
        Assert(capturedOnUpdateA != null, "A: 应已进入每秒自动核验循环");

        // 先经一轮无人触发盾牌翻转
        capturedOnUpdateA!(new CountdownPollUpdate { PollAttempt = 1, SampleResult = MakeNoFaceResult() });
        Assert(SmartLockService.GetGuardStatus().IsAttentionVerifying && !hA.CurtainActive, "A: 第 1 轮无人应翻转盾牌且不弹罩");

        // 第 2 轮命中明确陌生人 (0.15) -> 立刻停翻并弹出全屏遮罩
        capturedOnUpdateA!(new CountdownPollUpdate { PollAttempt = 2, SampleResult = MakeStrangerResult(sim: 0.15, withEvidence: true) });
        Assert(hA.CurtainActive && hA.CurtainShowCountdownCalls == 1 && !SmartLockService.GetGuardStatus().IsAttentionVerifying,
            "A: 静默复核期间发现明确陌生人必须立刻停翻盾牌并弹出全屏遮罩");

        monitorTcsA.SetResult(new CountdownMonitorResult { CompletedByDeadline = true, FinalResult = MakeStrangerResult(sim: 0.15, withEvidence: true) });
        await pollTaskA;
        Assert(hA.LockCallCount == 1 && hA.CurtainHoldingForLock, "A: 截止仍为陌生人必须保持遮罩锁屏");

        // (B) 静默复核期间有人动鼠标（认主模式）-> 立刻停翻盾牌并弹出全屏遮罩 + 触发插队信号
        var monitorTcsB = new TaskCompletionSource<CountdownMonitorResult>();
        SemaphoreSlim? capturedSigB = null;
        Action<CountdownPollUpdate>? capturedOnUpdateB = null;
        var hB = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, sig, onUpdate, _) =>
            {
                capturedSigB = sig;
                capturedOnUpdateB = onUpdate;
                return monitorTcsB.Task;
            }
        };
        SmartLockService.InstallTestHooksAndReset(hB.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, privacyCurtain: true));
        hB.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        hB.AdvanceMilliseconds(250);
        Task pollTaskB = SmartLockService.ProcessMonitorTickAsync();
        capturedOnUpdateB!(new CountdownPollUpdate { PollAttempt = 1, SampleResult = MakeNoFaceResult() });
        Assert(SmartLockService.GetGuardStatus().IsAttentionVerifying && !hB.CurtainActive, "B: 前置应处于静默复核且盾牌翻转中");

        hB.AdvanceMilliseconds(300);
        hB.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hB.CurtainActive && hB.CurtainShowCountdownCalls == 1 && !SmartLockService.GetGuardStatus().IsAttentionVerifying,
            "B: 静默复核期间动键鼠必须立刻停翻盾牌并升级弹出全屏遮罩");
        Assert(capturedSigB != null && capturedSigB.CurrentCount == 1,
            "B: 静默复核期间动键鼠升级后必须同步触发插队核验信号");

        monitorTcsB.SetResult(new CountdownMonitorResult { CompletedByMatch = true, FinalResult = MakeOwnerResult(sim: 0.87) });
        await pollTaskB;
        Assert(!hB.CurtainActive && hB.LockCallCount == 0, "B: 插队核验确认为主人后应正常撤罩不锁屏");

        // (C) 静默复核到期仍无人 -> 锁屏前弹出遮罩并保持锁屏
        var hC = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeNoFaceResult()
            })
        };
        SmartLockService.InstallTestHooksAndReset(hC.BuildHooks(), CreateOwnerSettings(idleSec: 60, countdownSec: 5, privacyCurtain: true));
        hC.AdvanceSeconds(60);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(!hC.CurtainActive, "C: 静默复核启动时不应弹罩");
        hC.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hC.LockCallCount == 1 && hC.CurtainHoldingForLock && hC.ShowCurtainVerifyingCalls >= 1,
            "C: 静默复核到期仍无人必须在锁屏前补弹遮罩并保持锁屏");
    }

    private static async Task T43_CrossTrackEscalation_MouseInputDuringSlowScheduledOwnerCheckShowsCurtainAsync()
    {
        // (A) 默认自适应阈值 800ms：300ms / 750ms 不弹罩，800ms 立即跨轨弹罩，主人通过后撤罩并归零空闲基线
        var slowScheduledTcs = new TaskCompletionSource<FaceDetectionResult>();
        var h = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => slowScheduledTcs.Task
        };
        SmartLockService.InstallTestHooksAndReset(h.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, privacyCurtain: true));

        h.AdvanceSeconds(60);
        Task scheduledTask = SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCheckingCamera && !h.CurtainActive, "A: 定时巡检开始时不应弹罩");

        h.AdvanceMilliseconds(300);
        h.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(!h.CurtainActive, "A: 巡检耗时 300ms (< 默认自适应 800ms) 时不应提前弹罩");

        h.AdvanceMilliseconds(450); // 累计 750ms (< 800ms)
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(!h.CurtainActive, "A: 巡检耗时 750ms (< 默认自适应 800ms) 时仍不应弹罩");

        h.AdvanceMilliseconds(50); // 累计 800ms (>= 800ms)：因前面探测未篡改 LastKnownInputTick，本次立即跨轨升级弹罩
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(h.CurtainActive && h.ShowCurtainVerifyingCalls == 1,
            "A: 轨道二巡检达默认自适应 800ms 且中途有人动鼠标必须立即跨轨升级弹出 ShowCurtainVerifying");

        slowScheduledTcs.SetResult(MakeOwnerResult(sim: 0.89, elapsedMs: 600));
        await scheduledTask;
        Assert(!h.CurtainActive && h.CurtainDismissCalls >= 1 && h.LockCallCount == 0,
            "A: 跨轨升级后主人验主通过必须正常撤罩且不锁屏");
        Assert(SmartLockService.CurrentIdleSeconds == 0,
            "A: 巡检期间主人动键鼠通过后应正确感知 inputOccurredDuringCheck 并归零空闲基线");

        // (B) 学到快识别后夹紧下限 500ms：499ms 不弹罩，500ms 立刻弹罩
        var fastTcs = new TaskCompletionSource<FaceDetectionResult>();
        var hFast = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => fastTcs.Task
        };
        SmartLockService.InstallTestHooksAndReset(hFast.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, privacyCurtain: true));
        SmartLockService.NotifyManualCameraCheckResult(MakeOwnerResult(sim: 0.85, elapsedMs: 250));
        Assert(SmartLockService.GetEffectiveWakeCurtainDelayMs() == SmartLockService.WakeInputCurtainMinDelayMs,
            "B: 学到快识别后自适应阈值应夹紧下限 500ms");

        hFast.AdvanceSeconds(60);
        Task fastTask = SmartLockService.ProcessMonitorTickAsync();
        hFast.AdvanceMilliseconds(499);
        hFast.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(!hFast.CurtainActive, "B: 499ms (< 500ms 下限) 时不应弹罩");
        hFast.AdvanceMilliseconds(1); // 累计 500ms
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hFast.CurtainActive && hFast.ShowCurtainVerifyingCalls == 1, "B: 500ms 时必须跨轨弹罩");
        fastTcs.SetResult(MakeOwnerResult(sim: 0.86, elapsedMs: 520));
        await fastTask;
        Assert(!hFast.CurtainActive, "B: 验主通过后必须撤罩");

        // (C) 学到慢识别后硬封顶 1500ms（绝不允许超出）：暂停到期立即巡检途中打字，1499ms 不弹罩，1500ms 必弹罩，且验主通过日志标明「暂停到期立即巡检」
        var pauseExpiryTcs = new TaskCompletionSource<FaceDetectionResult>();
        var hCap = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => pauseExpiryTcs.Task
        };
        SmartLockService.InstallTestHooksAndReset(hCap.BuildHooks(), CreateOwnerSettings(idleSec: 60, alertSec: 20, privacyCurtain: true));
        for (int i = 0; i < 12; i++)
        {
            SmartLockService.NotifyManualCameraCheckResult(MakeOwnerResult(sim: 0.85, elapsedMs: 2800));
        }
        Assert(SmartLockService.GetEffectiveWakeCurtainDelayMs() == SmartLockService.WakeInputCurtainMaxDelayMs,
            $"C: 慢识别学习后必须死守 1500ms 硬上限，实际={SmartLockService.GetEffectiveWakeCurtainDelayMs()}ms");

        Assert(SmartLockService.PauseProtection(TimeSpan.FromMinutes(1)), "C: 限时暂停应成功");
        hCap.AdvanceSeconds(60);
        Task pauseExpiryTask = SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCheckingCamera && !hCap.CurtainActive, "C: 暂停到期应立即启动巡检且开始瞬间不弹罩");

        hCap.AdvanceMilliseconds(1000);
        hCap.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(!hCap.CurtainActive, "C: 暂停到期巡检 1000ms (< 自适应上限 1500ms) 内打字不应闪罩");

        hCap.AdvanceMilliseconds(499); // 累计 1499ms
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(!hCap.CurtainActive, "C: 1499ms (< 1500ms) 时不应弹罩");

        hCap.AdvanceMilliseconds(1); // 累计 1500ms
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hCap.CurtainActive && hCap.ShowCurtainVerifyingCalls == 1,
            "C: 达到 1500ms 硬上限仍未认出主人时必须立刻弹罩兜底，绝不允许超时延长");

        pauseExpiryTcs.SetResult(MakeOwnerResult(sim: 0.84, elapsedMs: 1520));
        await pauseExpiryTask;
        Assert(!hCap.CurtainActive && hCap.CurtainDismissCalls >= 1 && hCap.LockCallCount == 0,
            "C: 暂停到期跨轨弹罩后主人通过必须撤罩且不锁屏");
        Assert(SmartLockService.GetHistoryLogs().Any(l => l.Category == "验主通过" && l.Detail.Contains("暂停到期立即巡检")),
            "C: 暂停到期巡检期间键鼠恢复的「验主通过」日志必须标明「暂停到期立即巡检」");
    }

    private static async Task T44_StrictNoFaceOnWakeInput_CurtainEnabledShielded3sReview_NoCurtainInstantLockAsync()
    {
        // (A) 严格模式 + 开启毛玻璃遮罩 + 动键鼠初检无人脸 -> 立即全屏遮屏进入 3 秒严格复核，认出主人后立刻撤罩
        var monitorTcsA = new TaskCompletionSource<CountdownMonitorResult>();
        var hA = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => monitorTcsA.Task
        };
        SmartLockService.InstallTestHooksAndReset(
            hA.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: true, privacyCurtain: true));

        hA.AdvanceSeconds(25);
        hA.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();

        Assert(SmartLockService.IsCountingDown &&
               SmartLockService.GetRuntimeSnapshot().RemainingCountdownSeconds == SmartLockService.StrictWakeNoFaceReviewSeconds,
            $"A: 严格模式+开遮罩遇动键鼠0人脸必须启动 {SmartLockService.StrictWakeNoFaceReviewSeconds}s 遮屏复核，实际 IsCountingDown={SmartLockService.IsCountingDown}, Remain={SmartLockService.GetRuntimeSnapshot().RemainingCountdownSeconds}");
        Assert(hA.CurtainActive && hA.CurtainShowCountdownCalls == 1 && hA.LockCallCount == 0,
            "A: 启动 3s 严格复核瞬间必须立刻全屏弹罩遮挡桌面且暂不锁屏");
        Assert(SmartLockService.IsOwnerVerificationPending && SmartLockService.CurrentIdleSeconds >= 25,
            "A: 严格遮屏复核期间必须维持认主待验防绕过且绝不提前归零空闲基线");
        Assert(!SmartLockService.PauseProtection(TimeSpan.FromMinutes(10)),
            "A: 严格遮屏复核期间绝不允许暂停守护");

        hA.AdvanceMilliseconds(250);
        Task pollTaskA = SmartLockService.ProcessMonitorTickAsync();
        monitorTcsA.SetResult(new CountdownMonitorResult
        {
            CompletedByMatch = true,
            FinalResult = MakeOwnerResult(sim: 0.72, elapsedMs: 650)
        });
        await pollTaskA;

        Assert(!SmartLockService.IsCountingDown && !hA.CurtainActive && hA.LockCallCount == 0 && SmartLockService.CurrentIdleSeconds == 0,
            "A: 3s 严格遮屏复核中确认原主人后必须立即撤罩、不锁屏并归零空闲基线");

        // (B) 严格模式 + 开启毛玻璃遮罩 + 动键鼠初检无人脸 -> 3 秒复核到期仍未认出主人，绝不豁免必须保持遮罩锁屏
        var hB = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult()),
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeNoFaceResult()
            })
        };
        SmartLockService.InstallTestHooksAndReset(
            hB.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: true, privacyCurtain: true));

        hB.AdvanceSeconds(30);
        hB.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(SmartLockService.IsCountingDown && hB.CurtainActive && SmartLockService.GetRuntimeSnapshot().RemainingCountdownSeconds == 3,
            "B: 严格模式+开遮罩应先进入 3s 遮屏复核");

        hB.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hB.LockCallCount == 1 && hB.CurtainHoldingForLock && !SmartLockService.IsCountingDown,
            "B: 3s 严格遮屏复核超时仍无人脸必须立即保持遮罩锁屏，绝不允许豁免");

        // (C) 严格模式 + 未开毛玻璃遮罩 + 动键鼠初检无人脸 -> 无遮屏保护绝不暴露桌面，必须 0s 立即瞬锁
        var hC = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => Task.FromResult(MakeNoFaceResult())
        };
        SmartLockService.InstallTestHooksAndReset(
            hC.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: true, privacyCurtain: false));

        hC.AdvanceSeconds(25);
        hC.SimulateUserInputNow();
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hC.LockCallCount == 1 && !SmartLockService.IsCountingDown,
            "C: 严格模式未开启隐私毛玻璃罩时，动键鼠未见正脸必须立即瞬锁防止桌面暴露");

        // (D) 定时巡检途中伴随动键鼠且 0 人脸 + 严格模式 + 开启遮罩 -> 同样进入 3s 遮屏复核且超时必锁
        var scheduledTcsD = new TaskCompletionSource<FaceDetectionResult>();
        var hD = new FakeSmartLockHarness
        {
            OnDetectPresence = (_, _, _, _) => scheduledTcsD.Task,
            OnMonitorCountdown = (_, _, _, _, _, _, _, _, _) => Task.FromResult(new CountdownMonitorResult
            {
                CompletedByDeadline = true,
                FinalResult = MakeNoFaceResult()
            })
        };
        SmartLockService.InstallTestHooksAndReset(
            hD.BuildHooks(),
            CreateOwnerSettings(idleSec: 60, alertSec: 20, strictNoFace: true, privacyCurtain: true));

        hD.AdvanceSeconds(60);
        Task scheduledTaskD = SmartLockService.ProcessMonitorTickAsync();
        hD.AdvanceMilliseconds(200);
        hD.SimulateUserInputNow();
        scheduledTcsD.SetResult(MakeNoFaceResult());
        await scheduledTaskD;

        Assert(SmartLockService.IsCountingDown && hD.CurtainActive && SmartLockService.GetRuntimeSnapshot().RemainingCountdownSeconds == 3,
            "D: 定时巡检期间伴随动键鼠且 0 人脸（严格+开遮罩）必须立即进入 3s 全屏遮屏复核");
        hD.AdvanceSeconds(1);
        await SmartLockService.ProcessMonitorTickAsync();
        Assert(hD.LockCallCount == 1 && hD.CurtainHoldingForLock,
            "D: 巡检动键鼠 3s 严格遮屏复核超时仍未认出主人必须保持遮罩锁屏");
    }

    private static Task T45_CameraAnomalyDetection_UniformDeadFrozenAndColdStartRetryPolicyAsync()
    {
        const int w = 64;
        const int h = 64;

        static byte[] MakeSolidBgra(byte r, byte g, byte b)
        {
            byte[] buf = new byte[w * h * 4];
            for (int i = 0; i < buf.Length; i += 4)
            {
                buf[i] = b;
                buf[i + 1] = g;
                buf[i + 2] = r;
                buf[i + 3] = 255;
            }
            return buf;
        }

        // 1. 纯黑帧 -> BlackOrObstructed
        CameraFaceDetectionService.AnalyzeBgraFrameMetrics(MakeSolidBgra(0, 0, 0), w, h, out int blackLum, out int blackSpread, out ulong blackFp);
        Assert(CameraFaceDetectionService.ClassifyFrameAnomaly(blackLum, blackSpread, 4, 1) == CameraFaceDetectionService.FrameAnomalyKind.BlackOrObstructed,
            $"纯黑帧应识别为 BlackOrObstructed，实际 lum={blackLum}, spread={blackSpread}");

        // 2. 全零 NV12 转 BGRA8 的纯绿死帧 (0, 136, 0 -> avg≈79, spread=0) -> UniformDeadFrame
        CameraFaceDetectionService.AnalyzeBgraFrameMetrics(MakeSolidBgra(0, 136, 0), w, h, out int greenLum, out int greenSpread, out ulong greenFp);
        Assert(greenLum > 32 && greenSpread == 0 && greenFp != blackFp,
            $"全零 NV12 纯绿死帧期望亮度>32且跨度=0，实际 lum={greenLum}, spread={greenSpread}");
        Assert(CameraFaceDetectionService.ClassifyFrameAnomaly(greenLum, greenSpread, 4, 1) == CameraFaceDetectionService.FrameAnomalyKind.UniformDeadFrame,
            "全零 NV12 纯绿死帧必须识别为 UniformDeadFrame，绝不能被误判为正常无人画面");

        // 3. 冷启动严重过曝纯白帧 -> UniformDeadFrame
        CameraFaceDetectionService.AnalyzeBgraFrameMetrics(MakeSolidBgra(254, 254, 254), w, h, out int whiteLum, out int whiteSpread, out _);
        Assert(CameraFaceDetectionService.ClassifyFrameAnomaly(whiteLum, whiteSpread, 4, 3) == CameraFaceDetectionService.FrameAnomalyKind.UniformDeadFrame,
            "过曝纯白帧必须识别为 UniformDeadFrame");

        // 4. 有纹路但连续 4 帧像素完全静止（指纹数=1）-> FrozenFrame；带传感器噪点（指纹数=4）-> None
        Assert(CameraFaceDetectionService.ClassifyFrameAnomaly(110, 85, analyzedFrames: 4, uniqueFingerprints: 1) == CameraFaceDetectionService.FrameAnomalyKind.FrozenFrame,
            "连续 4 帧完全相同的冻结画面必须识别为 FrozenFrame");
        Assert(CameraFaceDetectionService.ClassifyFrameAnomaly(110, 85, analyzedFrames: 4, uniqueFingerprints: 4) == CameraFaceDetectionService.FrameAnomalyKind.None,
            "带正常纹理与帧间变化的真实空景必须识别为 None");
        Assert(CameraFaceDetectionService.ClassifyFrameAnomaly(12, 24, analyzedFrames: 4, uniqueFingerprints: 4) == CameraFaceDetectionService.FrameAnomalyKind.None,
            "暗光真实空景不应误报为死帧");

        // 5. ExclusiveControl 回退策略：冷启动0脸/纯色死帧/冻结帧允许重试；外部会议占用/物理纯黑遮挡/热态正常空景绝不乱重试
        Assert(CameraFaceDetectionService.ShouldRetryWithExclusiveControl(
                isSharedReadOnly: true, hasColorSource: true, proactiveSharedReadOnly: false,
                CameraFaceDetectionService.CaptureAttemptStatus.Completed,
                CameraFaceDetectionService.FrameAnomalyKind.UniformDeadFrame, nearFaceCount: 0, isColdStart: false),
            "无外部占用时 SharedReadOnly 纯色死帧必须允许回退 ExclusiveControl 重试");
        Assert(CameraFaceDetectionService.ShouldRetryWithExclusiveControl(
                isSharedReadOnly: true, hasColorSource: true, proactiveSharedReadOnly: false,
                CameraFaceDetectionService.CaptureAttemptStatus.Completed,
                CameraFaceDetectionService.FrameAnomalyKind.FrozenFrame, nearFaceCount: 0, isColdStart: false),
            "无外部占用时 SharedReadOnly 冻结帧必须允许回退 ExclusiveControl 重试");
        Assert(CameraFaceDetectionService.ShouldRetryWithExclusiveControl(
                isSharedReadOnly: true, hasColorSource: true, proactiveSharedReadOnly: false,
                CameraFaceDetectionService.CaptureAttemptStatus.Completed,
                CameraFaceDetectionService.FrameAnomalyKind.None, nearFaceCount: 0, isColdStart: true),
            "无外部占用时睡眠冷启动 SharedReadOnly 首轮 0 脸必须允许回退 ExclusiveControl 切 720p 重试");
        Assert(!CameraFaceDetectionService.ShouldRetryWithExclusiveControl(
                isSharedReadOnly: true, hasColorSource: true, proactiveSharedReadOnly: true,
                CameraFaceDetectionService.CaptureAttemptStatus.Completed,
                CameraFaceDetectionService.FrameAnomalyKind.None, nearFaceCount: 0, isColdStart: true),
            "检测到外部视频会议占用时绝不允许抢占 ExclusiveControl");
        Assert(!CameraFaceDetectionService.ShouldRetryWithExclusiveControl(
                isSharedReadOnly: true, hasColorSource: true, proactiveSharedReadOnly: false,
                CameraFaceDetectionService.CaptureAttemptStatus.Completed,
                CameraFaceDetectionService.FrameAnomalyKind.BlackOrObstructed, nearFaceCount: 0, isColdStart: true),
            "物理隐私挡板纯黑遮挡不应浪费时间重试独占");
        Assert(!CameraFaceDetectionService.ShouldRetryWithExclusiveControl(
                isSharedReadOnly: true, hasColorSource: true, proactiveSharedReadOnly: false,
                CameraFaceDetectionService.CaptureAttemptStatus.Completed,
                CameraFaceDetectionService.FrameAnomalyKind.None, nearFaceCount: 0, isColdStart: false),
            "热态正常无人画面不应触发多余独占重试");

        // 6. 冷启动恢复判定边界
        long nowTicks = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc).Ticks;
        long threeMinAgo = nowTicks - TimeSpan.FromMinutes(3).Ticks;
        long twelveMinAgo = nowTicks - TimeSpan.FromMinutes(12).Ticks;
        Assert(CameraFaceDetectionService.IsColdStartRecoveryNeeded(0, nowTicks, wakeOrUnlockFlag: false), "首次采集必须走冷启动加固");
        Assert(CameraFaceDetectionService.IsColdStartRecoveryNeeded(twelveMinAgo, nowTicks, wakeOrUnlockFlag: false), "超过 10 分钟未用摄像头必须走冷启动加固");
        Assert(CameraFaceDetectionService.IsColdStartRecoveryNeeded(threeMinAgo, nowTicks, wakeOrUnlockFlag: true), "睡眠唤醒/长锁解锁标记必须触发冷启动加固");
        Assert(!CameraFaceDetectionService.IsColdStartRecoveryNeeded(threeMinAgo, nowTicks, wakeOrUnlockFlag: false), "3 分钟内健康采集且无唤醒标记应保持热态快路径");

        return Task.CompletedTask;
    }
}
#endif
