using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.FaceAnalysis;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 摄像头设备信息条目
/// </summary>
public sealed class CameraDeviceItem
{
    public string DeviceId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool IsDefault { get; init; }
}

/// <summary>
/// 检测到的人脸像素矩形框
/// </summary>
public readonly record struct FaceBoxRect(int X, int Y, int Width, int Height);

/// <summary>
/// 非主人入侵证据帧原子快照（像素与宽高、人脸框/5点关键点严格同帧绑定，确保自动曝光稳定帧画质清晰且标注完全对齐）
/// </summary>
public sealed record StrangerEvidenceFrame(
    byte[] BgraPixels,
    int Width,
    int Height,
    IReadOnlyList<VerifiedFaceInfo> Faces);

/// <summary>
/// 单次摄像头在岗检测 / 主人 1:1 认主核验结果
/// </summary>
public sealed class FaceDetectionResult
{
    public bool IsSuccess { get; init; }
    public bool IsCanceled { get; init; }
    public bool IsCameraObstructed { get; init; }
    public bool IsCameraHardwareMissing { get; init; }
    public bool IsCameraBusy { get; init; }
    public bool HasFace => FaceCount > 0;
    public int FaceCount { get; init; }
    public int IgnoredFarFaceCount { get; init; }
    public IReadOnlyList<FaceBoxRect> FaceBoxes { get; init; } = [];
    public IReadOnlyList<FaceBoxRect> FarFaceBoxes { get; init; } = [];
    public IReadOnlyList<VerifiedFaceInfo> VerifiedFaces { get; init; } = [];
    public bool UsedOwnerVerification { get; init; }
    public bool IsOwnerMatched { get; init; }
    public bool IsStrangerDetected { get; init; }
    public double BestOwnerSimilarity { get; init; } = -1.0;
    public string MatchedSampleLabel { get; init; } = string.Empty;
    public long InferenceMilliseconds { get; init; }
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }
    public int AverageLuminance { get; init; } = -1;
    public bool IsLowLight => AverageLuminance >= 0 && AverageLuminance < 32;
    public long ElapsedMilliseconds { get; init; }
    public string DeviceName { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public BitmapSource? AnnotatedPreview { get; init; }

    /// <summary>
    /// 仅当调用方显式开启 captureStrangerEvidence 且确认为非主人入侵时附带的曝光收敛帧原子快照（主人通过/无人时恒为 null，零内存拷贝）
    /// </summary>
    public StrangerEvidenceFrame? StrangerEvidence { get; init; }
}

/// <summary>
/// 倒计时毛玻璃遮罩期间单次每秒自动核验的中间结果通知
/// </summary>
public sealed class CountdownPollUpdate
{
    public required FaceDetectionResult SampleResult { get; init; }
    public bool WasManualTrigger { get; init; }
    public int PollAttempt { get; init; }
}

/// <summary>
/// 倒计时毛玻璃遮罩期间持续按秒自动核验会话的最终结束结果
/// </summary>
public sealed class CountdownMonitorResult
{
    public bool CompletedByMatch { get; init; }
    public bool CompletedByManualStrangerLock { get; init; }
    public bool CompletedByDeadline { get; init; }
    public bool IsCanceled { get; init; }
    public bool CameraStreamUnavailable { get; init; }
    public FaceDetectionResult? FinalResult { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 主人人脸特征单次抓拍录入结果
/// </summary>
public sealed class OwnerEnrollmentResult
{
    public bool IsSuccess { get; init; }
    public bool IsCanceled { get; init; }
    public int TotalSamples { get; init; }
    public double SimilarityWithExisting { get; init; } = -1.0;
    public long ElapsedMilliseconds { get; init; }
    public string DeviceName { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public BitmapSource? AnnotatedPreview { get; init; }
}

/// <summary>
/// 手动拍照（无识别框原图）单次拍摄结果
/// </summary>
public sealed class CameraPhotoCaptureResult
{
    public bool IsSuccess { get; init; }
    public bool IsCanceled { get; init; }
    public bool IsCameraObstructed { get; init; }
    public bool IsCameraHardwareMissing { get; init; }
    public bool IsCameraBusy { get; init; }
    public string FilePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string DirectoryPath { get; init; } = string.Empty;
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }
    public int AverageLuminance { get; init; } = -1;
    public long ElapsedMilliseconds { get; init; }
    public string DeviceName { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public BitmapSource? PreviewImage { get; init; }
}

#pragma warning disable CA1416

/// <summary>
/// 摄像头在岗检测与本地 ONNX 主人 1:1 认主采集服务：
/// - 基础模式：使用 Windows 原生 WinRT MediaCapture + FaceDetector（0 模型推理开销）；
/// - 认主模式：使用本地超轻量 ONNX（YuNet 5 点检测 + MobileFaceNet 512 维特征比对）；
/// - 全流程在后台 MTA 线程运行（0 UI 阻塞），仅在空闲抽检 / 动键鼠验主 / 录入测试时瞬时唤醒摄像头，完毕立即释放硬件。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class CameraFaceDetectionService
{
    private static readonly SemaphoreSlim _cameraLock = new(1, 1);

    /// <summary>
    /// 记录“注册表显示占用但主动 SharedReadOnly 未收到帧且独占模式立刻成功”的 (应用标识 -> LastUsedTimeStart) 缓存：
    /// 若同一应用的 LastUsedTimeStart 未变化，不再重复浪费 900ms 探测；一旦对方开启新通话（Start 变化），立刻恢复零闪烁共享接入。
    /// </summary>
    private static readonly object _staleWebcamEntryLock = new();
    private static readonly Dictionary<string, long> _staleWebcamStartByApp = new(StringComparer.OrdinalIgnoreCase);

    private static readonly object _deviceCacheLock = new();
    private static string? _cachedPreferredDeviceQuery;
    private static string? _cachedResolvedDeviceId;
    private static string? _cachedResolvedDeviceName;

    private static readonly object _exclusiveIdleDevicesLock = new();
    private static readonly HashSet<string> _exclusivePreferredWhenIdleDevices = new(StringComparer.OrdinalIgnoreCase);

    private const double ColdStartInactivityMinutes = 10.0;
    private static long _lastHealthyCaptureUtcTicks;
    private static int _coldStartRecoveryPending;

    /// <summary>
    /// 系统从睡眠/Modern Standby 唤醒或长时间锁屏后解锁时调用：
    /// 标记下一次摄像头启动进入冷启动加固路径（延长无脸曝光收敛窗，且在无外部占用时自动回退 ExclusiveControl 切 720p 重试）。
    /// </summary>
    public static void NotifySystemWakeOrUnlock(bool invalidateDeviceCache = false)
    {
        Interlocked.Exchange(ref _coldStartRecoveryPending, 1);
        if (invalidateDeviceCache)
        {
            InvalidateDeviceCache();
        }
    }

    internal static bool IsColdStartRecoveryNeeded(long lastHealthyUtcTicks, long nowUtcTicks, bool wakeOrUnlockFlag)
    {
        if (wakeOrUnlockFlag) return true;
        if (lastHealthyUtcTicks <= 0) return true;
        return (nowUtcTicks - lastHealthyUtcTicks) >= TimeSpan.FromMinutes(ColdStartInactivityMinutes).Ticks;
    }

    internal enum FrameAnomalyKind
    {
        None = 0,
        BlackOrObstructed = 1,
        UniformDeadFrame = 2,
        FrozenFrame = 3
    }

    internal static FrameAnomalyKind ClassifyFrameAnomaly(
        int avgLuminance,
        int luminanceSpread,
        int analyzedFrames,
        int uniqueFingerprints)
    {
        if (avgLuminance >= 0 && avgLuminance <= 4 && luminanceSpread >= 0 && luminanceSpread <= 6)
        {
            return FrameAnomalyKind.BlackOrObstructed;
        }

        // 非纯黑但整帧亮度跨度极低（例如全零 NV12 转 BGRA8 的纯绿帧 avg=79/spread=0、纯灰驱动占位帧、或冷启动过曝纯白帧 avg>=250/spread<=6）
        if (avgLuminance > 4 && luminanceSpread >= 0 &&
            (luminanceSpread <= 4 || (avgLuminance >= 250 && luminanceSpread <= 6)))
        {
            return FrameAnomalyKind.UniformDeadFrame;
        }

        // 连续采集 >= 3 帧（时间戳递增）但像素采样指纹完全一致（零传感器热噪点），判定为驱动/FrameServer 冻结死帧
        if (analyzedFrames >= 3 && uniqueFingerprints > 0 && uniqueFingerprints <= 1)
        {
            return FrameAnomalyKind.FrozenFrame;
        }

        return FrameAnomalyKind.None;
    }

    internal static bool ShouldRetryWithExclusiveControl(
        bool isSharedReadOnly,
        bool hasColorSource,
        bool proactiveSharedReadOnly,
        CaptureAttemptStatus status,
        FrameAnomalyKind frameAnomaly,
        int nearFaceCount,
        bool isColdStart)
    {
        if (!isSharedReadOnly || !hasColorSource) return false;

        if (status is CaptureAttemptStatus.NoFrame or CaptureAttemptStatus.InsufficientFrames)
        {
            return true;
        }

        if (status != CaptureAttemptStatus.Completed || nearFaceCount > 0)
        {
            return false;
        }

        // 存在已知外部视频通话/会议进程占用时绝不抢占独占
        if (proactiveSharedReadOnly)
        {
            return false;
        }

        if (frameAnomaly is FrameAnomalyKind.UniformDeadFrame or FrameAnomalyKind.FrozenFrame)
        {
            return true;
        }

        return isColdStart && frameAnomaly == FrameAnomalyKind.None;
    }

    private static bool IsDeviceExclusivePreferredWhenIdle(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        lock (_exclusiveIdleDevicesLock)
        {
            return _exclusivePreferredWhenIdleDevices.Contains(deviceId);
        }
    }

    private static void MarkDeviceExclusivePreferredWhenIdle(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        lock (_exclusiveIdleDevicesLock)
        {
            _exclusivePreferredWhenIdleDevices.Add(deviceId);
        }
    }

    private static void UnmarkDeviceExclusivePreferredWhenIdle(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        lock (_exclusiveIdleDevicesLock)
        {
            _exclusivePreferredWhenIdleDevices.Remove(deviceId);
        }
    }

    /// <summary>
    /// USB 摄像头冷启动等待首帧到达的最大时间（毫秒），不挤占首帧之后的曝光稳定抽检窗口
    /// </summary>
    private const long FirstFrameTimeoutMs = 2500;

    /// <summary>
    /// 探测到其他进程占用摄像头而主动走 SharedReadOnly 时等待首帧的最大时间（毫秒）：
    /// 真实视频通话时首帧通常在 20~80ms 内到达；若 900ms 无帧说明对方并未实际出流，将自动回退独占模式。
    /// </summary>
    private const long SharedReadOnlyFirstFrameTimeoutMs = 900;

    /// <summary>
    /// 首帧到达后用于多帧曝光收敛与在岗/认主确认的最大时间窗口（毫秒）
    /// </summary>
    private const long PostFirstFrameWindowMs = 1150;
    private const long ColdStartPostFirstFrameWindowMs = 1650;

    private const int CameraOperationOuterTimeoutSeconds = 12;

    /// <summary>
    /// 未检测到人脸时，至少需要确认的不同时间戳有效帧数及最小曝光稳定窗口
    /// </summary>
    private const int MinConfirmFramesWhenNoFace = 4;
    private const long MinConfirmWindowMsWhenNoFace = 550;
    private const long ColdStartMinConfirmWindowMsWhenNoFace = 900;

    /// <summary>
    /// 认主模式下，检出人脸但暂未匹配到主人时，至少确认的多帧与曝光窗口（避免摄像头冷启动前 1~2 帧偏暗模糊误判主人为陌生人）
    /// </summary>
    private const int MinConfirmFramesWhenNotOwner = 3;
    private const long MinConfirmWindowMsWhenNotOwner = 480;

    /// <summary>
    /// 录入主人人脸前等待自动曝光稳定的最小帧数与时间窗口，保证录入清晰高质量样本
    /// </summary>
    private const int MinWarmupFramesForEnroll = 3;
    private const long MinWarmupWindowMsForEnroll = 380;

    /// <summary>
    /// 手动拍照前等待自动曝光与白平衡稳定的最小帧数与时间窗口
    /// </summary>
    private const int MinWarmupFramesForPhoto = 4;
    private const long MinWarmupWindowMsForPhoto = 450;

    /// <summary>
    /// 手动拍照默认存储目录（程序目录下的 camera_photos 文件夹）
    /// </summary>
    public static string DefaultPhotoDirectory { get; } = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "camera_photos");

    /// <summary>
    /// 判定为“坐在电脑前（近距离）”的最小人脸宽度占比（相对图像宽度）：
    /// 6.5% 对应 75° FOV 笔记本摄像头约 1.8 米以内（1280px 宽时约 83px），可覆盖正常办公与靠椅背观影，同时过滤 2.5 米外走动/落座的背景路人。
    /// </summary>
    private const double MinNearFaceWidthRatio = 0.065;

    private sealed class RawCaptureOutput
    {
        public required FaceDetectionResult Result { get; init; }
        public byte[]? PreviewBgraPixels { get; init; }
    }

    private sealed class RawEnrollOutput
    {
        public required OwnerEnrollmentResult Result { get; init; }
        public byte[]? PreviewBgraPixels { get; init; }
        public int ImageWidth { get; init; }
        public int ImageHeight { get; init; }
        public IReadOnlyList<VerifiedFaceInfo> NearFaces { get; init; } = [];
        public IReadOnlyList<FaceBoxRect> FarFaceBoxes { get; init; } = [];
    }

    private sealed class RawPhotoCaptureOutput
    {
        public required CameraPhotoCaptureResult Result { get; init; }
        public byte[]? PreviewBgraPixels { get; init; }
    }

    /// <summary>
    /// 枚举当前系统中所有可用的视频捕获设备（摄像头）
    /// </summary>
    public static async Task<List<CameraDeviceItem>> GetAvailableCamerasAsync()
    {
        InvalidateDeviceCache();
        var result = new List<CameraDeviceItem>
        {
            new CameraDeviceItem
            {
                DeviceId = string.Empty,
                Name = "自动选择系统默认摄像头",
                IsDefault = true
            }
        };

        try
        {
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            foreach (var dev in devices)
            {
                if (dev.IsEnabled)
                {
                    result.Add(new CameraDeviceItem
                    {
                        DeviceId = dev.Id,
                        Name = string.IsNullOrWhiteSpace(dev.Name) ? dev.Id : dev.Name,
                        IsDefault = dev.IsDefault
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 枚举系统摄像头设备列表异常", ex);
        }

        return result;
    }

    /// <summary>
    /// 瞬时唤醒摄像头并检测画面中是否存在近距离在岗人脸；当 verifyOwner=true 时，同步执行本地 ONNX 主人 1:1 身份核验。
    /// </summary>
    public static async Task<FaceDetectionResult> DetectPresenceAsync(
        string? preferredDeviceId = null,
        bool includePreviewImage = false,
        CancellationToken cancellationToken = default,
        bool verifyOwner = false,
        double ownerSimilarityThreshold = 0.45,
        bool captureStrangerEvidence = false)
    {
        bool useOnnxOwnerVerify = verifyOwner && FaceOwnerRecognitionService.IsModelAvailable;

        if (!useOnnxOwnerVerify && !FaceDetector.IsSupported)
        {
            return new FaceDetectionResult
            {
                IsSuccess = false,
                Message = "当前 Windows 系统环境不支持原生 FaceDetector 人脸检测组件。"
            };
        }

        // 所有 WinRT 摄像头 COM 初始化、抽帧、ONNX 推理与 Dispose 均在后台线程池执行，彻底杜绝阻塞 WPF UI 线程
        var captureTask = Task.Run(
            () => DetectPresenceCoreAsync(
                preferredDeviceId,
                includePreviewImage,
                useOnnxOwnerVerify,
                ownerSimilarityThreshold,
                captureStrangerEvidence && useOnnxOwnerVerify,
                cancellationToken),
            CancellationToken.None);

        RawCaptureOutput rawOutput;
        try
        {
            rawOutput = await captureTask.WaitAsync(
                TimeSpan.FromSeconds(CameraOperationOuterTimeoutSeconds),
                cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            AppLogger.Warn($"[SmartLock] 摄像头单次检测超过 {CameraOperationOuterTimeoutSeconds}s 未响应，按设备不可用处理");
            _ = captureTask.ContinueWith(
                task => AppLogger.Debug($"[SmartLock] 超时摄像头任务后续异常结束: {task.Exception?.GetBaseException()?.Message}"),
                TaskContinuationOptions.OnlyOnFaulted);
            return new FaceDetectionResult
            {
                IsSuccess = false,
                UsedOwnerVerification = useOnnxOwnerVerify,
                Message = "摄像头原生调用超过安全等待时间，本次按设备不可用处理。"
            };
        }
        catch (OperationCanceledException)
        {
            return new FaceDetectionResult
            {
                IsSuccess = false,
                IsCanceled = true,
                UsedOwnerVerification = useOnnxOwnerVerify,
                Message = "摄像头检测已取消。"
            };
        }

        // 若需要生成带标注框的预览图，则在回到调用方线程 (STA) 后安全构造 DrawingVisual/RenderTargetBitmap
        if (includePreviewImage &&
            rawOutput.PreviewBgraPixels != null &&
            rawOutput.Result.ImageWidth > 0 &&
            rawOutput.Result.ImageHeight > 0)
        {
            BitmapSource? annotated = CreateAnnotatedBitmapSource(
                rawOutput.PreviewBgraPixels,
                rawOutput.Result.ImageWidth,
                rawOutput.Result.ImageHeight,
                rawOutput.Result.FaceBoxes,
                rawOutput.Result.FarFaceBoxes,
                rawOutput.Result.VerifiedFaces,
                isEnrollmentPreview: false);

            return new FaceDetectionResult
            {
                IsSuccess = rawOutput.Result.IsSuccess,
                IsCanceled = rawOutput.Result.IsCanceled,
                IsCameraObstructed = rawOutput.Result.IsCameraObstructed,
                IsCameraHardwareMissing = rawOutput.Result.IsCameraHardwareMissing,
                IsCameraBusy = rawOutput.Result.IsCameraBusy,
                FaceCount = rawOutput.Result.FaceCount,
                IgnoredFarFaceCount = rawOutput.Result.IgnoredFarFaceCount,
                FaceBoxes = rawOutput.Result.FaceBoxes,
                FarFaceBoxes = rawOutput.Result.FarFaceBoxes,
                VerifiedFaces = rawOutput.Result.VerifiedFaces,
                UsedOwnerVerification = rawOutput.Result.UsedOwnerVerification,
                IsOwnerMatched = rawOutput.Result.IsOwnerMatched,
                IsStrangerDetected = rawOutput.Result.IsStrangerDetected,
                BestOwnerSimilarity = rawOutput.Result.BestOwnerSimilarity,
                MatchedSampleLabel = rawOutput.Result.MatchedSampleLabel,
                InferenceMilliseconds = rawOutput.Result.InferenceMilliseconds,
                ImageWidth = rawOutput.Result.ImageWidth,
                ImageHeight = rawOutput.Result.ImageHeight,
                AverageLuminance = rawOutput.Result.AverageLuminance,
                ElapsedMilliseconds = rawOutput.Result.ElapsedMilliseconds,
                DeviceName = rawOutput.Result.DeviceName,
                Message = rawOutput.Result.Message,
                AnnotatedPreview = annotated,
                StrangerEvidence = rawOutput.Result.StrangerEvidence
            };
        }

        return rawOutput.Result;
    }

    /// <summary>
    /// 倒计时毛玻璃遮罩期间的持续按秒自动核验会话：
    /// 单次打开摄像头并复用已收敛自动曝光的帧流，默认每 1 秒自动核验一次（支持键鼠/按钮信号即时插队核验）；
    /// 一旦识别到原主人（或基础模式有人脸）立刻返回并关闭摄像头，无需等到倒计时归零。
    /// </summary>
    public static async Task<CountdownMonitorResult> MonitorPresenceUntilDeadlineAsync(
        DateTime deadlineUtc,
        string? preferredDeviceId = null,
        bool verifyOwner = false,
        double ownerSimilarityThreshold = 0.45,
        bool captureStrangerEvidence = false,
        double manualStrangerInstantLockMaxSimilarity = 0.20,
        int pollIntervalMs = 1000,
        SemaphoreSlim? manualTriggerSignal = null,
        Action<CountdownPollUpdate>? onSampleEvaluated = null,
        CancellationToken cancellationToken = default)
    {
        bool useOnnxOwnerVerify = verifyOwner && FaceOwnerRecognitionService.IsModelAvailable;

        if (!useOnnxOwnerVerify && !FaceDetector.IsSupported)
        {
            return new CountdownMonitorResult
            {
                CameraStreamUnavailable = true,
                Message = "当前 Windows 系统环境不支持原生 FaceDetector 人脸检测组件。"
            };
        }

        var monitorTask = Task.Run(
            () => MonitorPresenceUntilDeadlineCoreAsync(
                deadlineUtc,
                preferredDeviceId,
                useOnnxOwnerVerify,
                ownerSimilarityThreshold,
                captureStrangerEvidence && useOnnxOwnerVerify,
                manualStrangerInstantLockMaxSimilarity,
                Math.Clamp(pollIntervalMs, 400, 3000),
                manualTriggerSignal,
                onSampleEvaluated,
                cancellationToken),
            CancellationToken.None);

        TimeSpan remaining = deadlineUtc - DateTime.UtcNow;
        TimeSpan outerTimeout = remaining > TimeSpan.Zero
            ? remaining + TimeSpan.FromSeconds(CameraOperationOuterTimeoutSeconds)
            : TimeSpan.FromSeconds(CameraOperationOuterTimeoutSeconds);
        try
        {
            return await monitorTask.WaitAsync(outerTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            AppLogger.Warn("[SmartLock] 倒计时摄像头核验超过安全截止时间未响应，转交锁屏安全兜底");
            _ = monitorTask.ContinueWith(
                task => AppLogger.Debug($"[SmartLock] 超时倒计时摄像头任务后续异常结束: {task.Exception?.GetBaseException()?.Message}"),
                TaskContinuationOptions.OnlyOnFaulted);
            return new CountdownMonitorResult
            {
                CameraStreamUnavailable = true,
                CompletedByDeadline = DateTime.UtcNow >= deadlineUtc,
                Message = "摄像头原生调用超过倒计时安全等待时间。"
            };
        }
        catch (OperationCanceledException)
        {
            return new CountdownMonitorResult
            {
                IsCanceled = true,
                Message = "倒计时摄像头核验已取消。"
            };
        }
    }

    /// <summary>
    /// 唤醒摄像头采集一帧曝光稳定的清晰正脸，提取 512 维特征并加密存入主人样本库（不保存照片原图）。
    /// </summary>
    public static async Task<OwnerEnrollmentResult> CaptureAndEnrollOwnerAsync(
        string? preferredDeviceId = null,
        string? sampleLabel = null,
        bool includePreviewImage = true,
        CancellationToken cancellationToken = default)
    {
        if (!FaceOwnerRecognitionService.IsModelAvailable)
        {
            return new OwnerEnrollmentResult
            {
                IsSuccess = false,
                TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                Message = FaceOwnerRecognitionService.GetModelStatusSummary()
            };
        }

        var rawOutput = await Task.Run(
            () => CaptureAndEnrollOwnerCoreAsync(preferredDeviceId, sampleLabel, includePreviewImage, cancellationToken),
            CancellationToken.None);

        if (includePreviewImage &&
            rawOutput.PreviewBgraPixels != null &&
            rawOutput.ImageWidth > 0 &&
            rawOutput.ImageHeight > 0)
        {
            var nearBoxes = rawOutput.NearFaces.Select(f => f.Box).ToList();
            BitmapSource? annotated = CreateAnnotatedBitmapSource(
                rawOutput.PreviewBgraPixels,
                rawOutput.ImageWidth,
                rawOutput.ImageHeight,
                nearBoxes,
                rawOutput.FarFaceBoxes,
                rawOutput.NearFaces,
                isEnrollmentPreview: true);

            return new OwnerEnrollmentResult
            {
                IsSuccess = rawOutput.Result.IsSuccess,
                IsCanceled = rawOutput.Result.IsCanceled,
                TotalSamples = rawOutput.Result.TotalSamples,
                SimilarityWithExisting = rawOutput.Result.SimilarityWithExisting,
                ElapsedMilliseconds = rawOutput.Result.ElapsedMilliseconds,
                DeviceName = rawOutput.Result.DeviceName,
                Message = rawOutput.Result.Message,
                AnnotatedPreview = annotated
            };
        }

        return rawOutput.Result;
    }

    /// <summary>
    /// 唤醒摄像头拍摄一张曝光稳定的无识别框原图并保存至本地目录（默认程序目录下的 camera_photos 文件夹）。
    /// 不执行人脸检测，不在预览图和保存文件中绘制任何识别框或标注。
    /// </summary>
    public static async Task<CameraPhotoCaptureResult> CapturePhotoAsync(
        string? preferredDeviceId = null,
        string? outputDirectory = null,
        bool includePreviewImage = true,
        CancellationToken cancellationToken = default)
    {
        string targetDir = string.IsNullOrWhiteSpace(outputDirectory)
            ? DefaultPhotoDirectory
            : outputDirectory;

        if (cancellationToken.IsCancellationRequested)
        {
            return new CameraPhotoCaptureResult
            {
                IsSuccess = false,
                IsCanceled = true,
                DirectoryPath = targetDir,
                Message = "拍照已取消。"
            };
        }

        // 独立链接令牌：若外层硬超时触发，立刻取消后台采集与落盘，避免超时后后台静默写入多余照片
        var outerTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var captureTask = Task.Run(
            () => CapturePhotoCoreAsync(preferredDeviceId, targetDir, includePreviewImage, outerTimeoutCts.Token),
            CancellationToken.None);

        RawPhotoCaptureOutput rawOutput;
        try
        {
            rawOutput = await captureTask.WaitAsync(
                TimeSpan.FromSeconds(CameraOperationOuterTimeoutSeconds),
                cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { outerTimeoutCts.Cancel(); } catch { }
            AppLogger.Warn($"[SmartLock] 手动拍照超过 {CameraOperationOuterTimeoutSeconds}s 未响应");
            _ = captureTask.ContinueWith(
                task =>
                {
                    if (task.IsFaulted)
                    {
                        AppLogger.Debug($"[SmartLock] 超时拍照任务后续异常结束: {task.Exception?.GetBaseException()?.Message}");
                    }
                    outerTimeoutCts.Dispose();
                },
                TaskScheduler.Default);
            return new CameraPhotoCaptureResult
            {
                IsSuccess = false,
                DirectoryPath = targetDir,
                Message = "摄像头原生调用超过安全等待时间，拍照未完成。"
            };
        }
        catch (OperationCanceledException)
        {
            try { outerTimeoutCts.Cancel(); } catch { }
            _ = captureTask.ContinueWith(_ => outerTimeoutCts.Dispose(), TaskScheduler.Default);
            return new CameraPhotoCaptureResult
            {
                IsSuccess = false,
                IsCanceled = true,
                DirectoryPath = targetDir,
                Message = "拍照已取消。"
            };
        }

        outerTimeoutCts.Dispose();

        if (includePreviewImage &&
            rawOutput.PreviewBgraPixels != null &&
            rawOutput.Result.ImageWidth > 0 &&
            rawOutput.Result.ImageHeight > 0)
        {
            BitmapSource? cleanPreview = CreateCleanBitmapSource(
                rawOutput.PreviewBgraPixels,
                rawOutput.Result.ImageWidth,
                rawOutput.Result.ImageHeight);

            return new CameraPhotoCaptureResult
            {
                IsSuccess = rawOutput.Result.IsSuccess,
                IsCanceled = rawOutput.Result.IsCanceled,
                IsCameraObstructed = rawOutput.Result.IsCameraObstructed,
                IsCameraHardwareMissing = rawOutput.Result.IsCameraHardwareMissing,
                IsCameraBusy = rawOutput.Result.IsCameraBusy,
                FilePath = rawOutput.Result.FilePath,
                FileName = rawOutput.Result.FileName,
                DirectoryPath = rawOutput.Result.DirectoryPath,
                ImageWidth = rawOutput.Result.ImageWidth,
                ImageHeight = rawOutput.Result.ImageHeight,
                AverageLuminance = rawOutput.Result.AverageLuminance,
                ElapsedMilliseconds = rawOutput.Result.ElapsedMilliseconds,
                DeviceName = rawOutput.Result.DeviceName,
                Message = rawOutput.Result.Message,
                PreviewImage = cleanPreview
            };
        }

        return rawOutput.Result;
    }

    internal enum CaptureAttemptStatus
    {
        Completed,
        NoFrame,
        InsufficientFrames,
        OpenFailed,
        OpenException,
        CaptureException
    }

    private sealed class CaptureAttemptOutcome
    {
        public required CaptureAttemptStatus Status { get; init; }
        public string DeviceName { get; init; } = "默认摄像头";
        public bool IsSharedReadOnly { get; init; }
        public bool ProactiveSharedReadOnly { get; init; }
        public string? ProactiveSharedAppKey { get; init; }
        public long ProactiveSharedStartTime { get; init; }
        public bool HasColorSource { get; init; }
        public bool CapturedViaFrameReader { get; init; }
        public int AnalyzedDistinctFrames { get; init; }
        public int ValidExposedFrames { get; init; }
        public int UniqueFrameFingerprints { get; init; }
        public long FirstFrameArrivedMs { get; init; } = -1;
        public FrameAnomalyKind FrameAnomaly { get; init; } = FrameAnomalyKind.None;
        public string FrameReaderStartStatus { get; init; } = "NotStarted";
        public string VideoFormatDescription { get; init; } = "Unknown";
        public string ResolvedDeviceId { get; init; } = string.Empty;
        public bool HardwareMissing { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public Exception? Error { get; init; }

        public IReadOnlyList<FaceBoxRect> DetectedBoxes { get; init; } = [];
        public IReadOnlyList<FaceBoxRect> FarBoxes { get; init; } = [];
        public IReadOnlyList<VerifiedFaceInfo> BestVerifiedFaces { get; init; } = [];
        public bool IsOwnerMatched { get; init; }
        public bool IsStrangerDetected { get; init; }
        public double BestOwnerSimilarity { get; init; } = -1.0;
        public string MatchedSampleLabel { get; init; } = string.Empty;
        public long TotalInferenceMs { get; init; }
        public int ImageWidth { get; init; }
        public int ImageHeight { get; init; }
        public int BestFrameWidth { get; init; }
        public int BestFrameHeight { get; init; }
        public int AverageLuminance { get; init; } = -1;
        public int LuminanceSpread { get; init; } = -1;
        public byte[]? PreviewPixels { get; init; }
        public byte[]? LastBgraPixels { get; init; }
        public StrangerEvidenceFrame? LatestStrangerEvidence { get; init; }
    }

    private static RawCaptureOutput BuildOpenFailedOutput(
        CaptureAttemptOutcome attempt,
        bool useOnnxOwnerVerify,
        long elapsedMs) => new()
    {
        Result = new FaceDetectionResult
        {
            IsSuccess = false,
            IsCameraHardwareMissing = attempt.HardwareMissing,
            UsedOwnerVerification = useOnnxOwnerVerify,
            ElapsedMilliseconds = elapsedMs,
            DeviceName = attempt.DeviceName,
            Message = attempt.ErrorMessage
        }
    };

    private static RawCaptureOutput BuildUnexpectedExceptionOutput(
        CaptureAttemptOutcome attempt,
        bool useOnnxOwnerVerify,
        long elapsedMs)
    {
        Exception ex = attempt.Error ?? new InvalidOperationException("未知摄像头异常");
        AppLogger.Warn(
            $"[SmartLock] 摄像头抽帧或人脸检测异常 (HRESULT=0x{ex.HResult:X8}, 设备={attempt.DeviceName}, " +
            $"模式={(attempt.IsSharedReadOnly ? "SharedReadOnly" : "ExclusiveControl")}, 首帧={attempt.CapturedViaFrameReader}, " +
            $"有效帧={attempt.AnalyzedDistinctFrames}, Reader={attempt.FrameReaderStartStatus}, 格式={attempt.VideoFormatDescription})",
            ex);
        return new RawCaptureOutput
        {
            Result = new FaceDetectionResult
            {
                IsSuccess = false,
                UsedOwnerVerification = useOnnxOwnerVerify,
                ElapsedMilliseconds = elapsedMs,
                Message = $"摄像头抽帧失败: {ex.Message}"
            }
        };
    }

    private static async Task<CaptureAttemptOutcome> RunSingleCaptureAttemptAsync(
        string? preferredDeviceId,
        bool includePreviewImage,
        bool useOnnxOwnerVerify,
        double ownerSimilarityThreshold,
        bool captureStrangerEvidence,
        FaceDetector? winrtDetector,
        BitmapPixelFormat targetDetectFormat,
        bool forceExclusive,
        bool isColdStart,
        string fallbackDeviceName,
        CancellationToken token)
    {
        MediaCapture? mediaCapture = null;
        SoftwareBitmap? lastCapturedBgra = null;
        SoftwareBitmap? lastDetectGrayBitmap = null;

        string deviceName = fallbackDeviceName;
        string resolvedDeviceId = string.Empty;
        bool isSharedReadOnly = !forceExclusive;
        bool proactiveSharedReadOnly = false;
        string? proactiveSharedAppKey = null;
        long proactiveSharedStartTime = 0;
        bool hasColorSource = false;
        bool capturedViaFrameReader = false;
        int analyzedDistinctFrames = 0;
        int validExposedFrames = 0;
        long firstFrameArrivedMsMetric = -1;
        var uniqueFrameFingerprints = new HashSet<ulong>();
        string frameReaderStartStatus = "NotStarted";
        string videoFormatDescription = "Unknown";

        CaptureAttemptOutcome BuildDiagnosticOutcome(
            CaptureAttemptStatus status,
            bool hardwareMissing = false,
            string? errorMessage = null,
            Exception? error = null) => new()
        {
            Status = status,
            DeviceName = deviceName,
            ResolvedDeviceId = resolvedDeviceId,
            IsSharedReadOnly = isSharedReadOnly,
            ProactiveSharedReadOnly = proactiveSharedReadOnly,
            ProactiveSharedAppKey = proactiveSharedAppKey,
            ProactiveSharedStartTime = proactiveSharedStartTime,
            HasColorSource = hasColorSource,
            CapturedViaFrameReader = capturedViaFrameReader,
            AnalyzedDistinctFrames = analyzedDistinctFrames,
            ValidExposedFrames = validExposedFrames,
            UniqueFrameFingerprints = uniqueFrameFingerprints.Count,
            FirstFrameArrivedMs = firstFrameArrivedMsMetric,
            FrameReaderStartStatus = frameReaderStartStatus,
            VideoFormatDescription = videoFormatDescription,
            HardwareMissing = hardwareMissing,
            ErrorMessage = errorMessage ?? string.Empty,
            Error = error
        };

        try
        {
            (bool initOk, string openedDeviceId, string openedDeviceName, bool openedSharedReadOnly, bool openedProactiveSharedReadOnly, string? openedAppKey, long openedStartTime, string initError, MediaCapture? captureObj, bool hardwareMissing) openRes;
            try
            {
                openRes = await OpenMediaCaptureAsync(preferredDeviceId, forceExclusive, token, readOnlyDetection: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return BuildDiagnosticOutcome(CaptureAttemptStatus.OpenException, error: ex);
            }

            if (!openRes.initOk || openRes.captureObj == null)
            {
                deviceName = string.IsNullOrWhiteSpace(openRes.openedDeviceName)
                    ? fallbackDeviceName
                    : openRes.openedDeviceName;
                resolvedDeviceId = openRes.openedDeviceId;
                return BuildDiagnosticOutcome(
                    CaptureAttemptStatus.OpenFailed,
                    hardwareMissing: openRes.hardwareMissing,
                    errorMessage: openRes.initError);
            }

            mediaCapture = openRes.captureObj;
            resolvedDeviceId = openRes.openedDeviceId;
            deviceName = openRes.openedDeviceName;
            isSharedReadOnly = openRes.openedSharedReadOnly;
            proactiveSharedReadOnly = openRes.openedProactiveSharedReadOnly;
            if (openRes.openedProactiveSharedReadOnly)
            {
                proactiveSharedAppKey = openRes.openedAppKey;
                proactiveSharedStartTime = openRes.openedStartTime;
            }

            List<FaceBoxRect> detectedBoxes = [];
            List<FaceBoxRect> farBoxes = [];
            List<VerifiedFaceInfo> bestVerifiedFaces = [];
            bool isOwnerMatched = false;
            bool isStrangerDetected = false;
            double bestOwnerSimilarity = -1.0;
            string matchedSampleLabel = string.Empty;
            long totalInferenceMs = 0;

            int imgWidth = 0;
            int imgHeight = 0;
            int bestFrameWidth = 0;
            int bestFrameHeight = 0;
            byte[]? bestPreviewPixels = null;
            StrangerEvidenceFrame? latestStrangerEvidence = null;
            byte[]? lastBgraPixels = null;

            bool EvaluateOnnxFrame(byte[] bgraPixels, int width, int height)
            {
                var verify = FaceOwnerRecognitionService.VerifyFrame(
                    bgraPixels,
                    width,
                    height,
                    MinNearFaceWidthRatio,
                    ownerSimilarityThreshold);

                totalInferenceMs = verify.InferenceMilliseconds;

                // 记录本次最佳结果（优先保留命中主人的帧；其次保留相似度更高/检测到近距人脸的帧）
                bool shouldUpdateBest =
                    verify.IsOwnerMatched ||
                    (!isOwnerMatched && verify.HasNearFace && (bestVerifiedFaces.Count == 0 || verify.BestSimilarity > bestOwnerSimilarity)) ||
                    (!isOwnerMatched && bestVerifiedFaces.Count == 0 && !verify.HasNearFace);

                if (shouldUpdateBest)
                {
                    bestFrameWidth = width;
                    bestFrameHeight = height;
                    detectedBoxes = verify.NearFaces.Select(f => f.Box).ToList();
                    farBoxes = verify.FarFaces.Select(f => f.Box).ToList();
                    bestVerifiedFaces = verify.NearFaces.ToList();
                    isOwnerMatched = verify.IsOwnerMatched;
                    isStrangerDetected = verify.IsStrangerDetected;
                    bestOwnerSimilarity = verify.BestSimilarity;
                    matchedSampleLabel = verify.MatchedSampleLabel;

                    if (includePreviewImage)
                    {
                        bestPreviewPixels = (byte[])bgraPixels.Clone();
                    }
                }

                // 留证帧独立追踪最新曝光收敛的非主人帧（避免锁死在冷启动偏暗的第 1 帧）；一旦命中主人立即清零
                if (captureStrangerEvidence)
                {
                    if (verify.IsOwnerMatched)
                    {
                        latestStrangerEvidence = null;
                    }
                    else if (verify.IsStrangerDetected && !isOwnerMatched)
                    {
                        latestStrangerEvidence = new StrangerEvidenceFrame(
                            (byte[])bgraPixels.Clone(),
                            width,
                            height,
                            verify.NearFaces.ToList());
                    }
                }

                // 如果已命中主人（或未录入主人时仅检测到近距人脸），立刻退出并关闭摄像头
                return verify.IsOwnerMatched || (!verify.HasEnrolledOwner && verify.HasNearFace);
            }

            long firstFrameTimeout = proactiveSharedReadOnly ? SharedReadOnlyFirstFrameTimeoutMs : FirstFrameTimeoutMs;

            // 筛选具备有效格式列表的彩色视频源
            var colorSource = mediaCapture.FrameSources.Values
                .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color && s.SupportedFormats.Count > 0)
                .OrderByDescending(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
                .FirstOrDefault()
                ?? mediaCapture.FrameSources.Values.FirstOrDefault(s => s.SupportedFormats.Count > 0);

            hasColorSource = colorSource != null;
            if (colorSource != null)
            {
                if (!isSharedReadOnly)
                {
                    var curVideoFmt = colorSource.CurrentFormat?.VideoFormat;
                    bool currentFormatAlreadyOptimal =
                        curVideoFmt != null &&
                        IsCpuFriendlySubtype(colorSource.CurrentFormat?.Subtype) &&
                        curVideoFmt.Width >= 640 &&
                        curVideoFmt.Width <= 1280;

                    if (!currentFormatAlreadyOptimal)
                    {
                        var preferredFormat = SelectPreferredFormat(colorSource.SupportedFormats);
                        if (preferredFormat != null && !ReferenceEquals(preferredFormat, colorSource.CurrentFormat))
                        {
                            try { await colorSource.SetFormatAsync(preferredFormat).AsTask(token).ConfigureAwait(false); } catch { }
                        }
                    }
                }

                if (isSharedReadOnly && !forceExclusive)
                {
                    bool isNonCpuFriendly = colorSource.CurrentFormat != null &&
                                            !IsCpuFriendlySubtype(colorSource.CurrentFormat.Subtype);
                    if (proactiveSharedReadOnly || isNonCpuFriendly)
                    {
                        firstFrameTimeout = Math.Min(firstFrameTimeout, SharedReadOnlyFirstFrameTimeoutMs);
                    }
                }

                var diagnosticFormat = colorSource.CurrentFormat;
                if (diagnosticFormat?.VideoFormat != null)
                {
                    double fps = diagnosticFormat.FrameRate.Denominator > 0
                        ? (double)diagnosticFormat.FrameRate.Numerator / diagnosticFormat.FrameRate.Denominator
                        : 0;
                    videoFormatDescription = $"{diagnosticFormat.Subtype}/{diagnosticFormat.VideoFormat.Width}x{diagnosticFormat.VideoFormat.Height}@{fps:F1}fps";
                    AppLogger.Debug($"[SmartLock] 摄像头帧源格式 (设备={deviceName}, 格式={videoFormatDescription}, 模式={(isSharedReadOnly ? "SharedReadOnly" : "ExclusiveControl")})");
                }

                MediaFrameReader? frameReader = null;
                bool usedNativeReaderFallback = false;
                try
                {
                    try
                    {
                        frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8).AsTask(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        usedNativeReaderFallback = true;
                        frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource).AsTask(token).ConfigureAwait(false);
                    }

                    var startStatus = await frameReader.StartAsync().AsTask(token).ConfigureAwait(false);
                    frameReaderStartStatus = startStatus.ToString();
                    if (startStatus != MediaFrameReaderStartStatus.Success && !usedNativeReaderFallback)
                    {
                        frameReader.Dispose();
                        frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource).AsTask(token).ConfigureAwait(false);
                        startStatus = await frameReader.StartAsync().AsTask(token).ConfigureAwait(false);
                        frameReaderStartStatus = $"{startStatus} (NativeFallback)";
                    }

                    if (startStatus == MediaFrameReaderStartStatus.Success)
                    {
                        try
                        {
                            var loopWatch = Stopwatch.StartNew();
                            long? firstFrameArrivedAtMs = null;
                            TimeSpan? lastFrameTimestamp = null;
                            long postFirstFrameWindow = isColdStart ? ColdStartPostFirstFrameWindowMs : PostFirstFrameWindowMs;
                            long noFaceConfirmWindowMs = isColdStart ? ColdStartMinConfirmWindowMsWhenNoFace : MinConfirmWindowMsWhenNoFace;

                            while (true)
                            {
                                long elapsedMs = loopWatch.ElapsedMilliseconds;
                                if (firstFrameArrivedAtMs == null
                                        ? elapsedMs > firstFrameTimeout
                                        : elapsedMs - firstFrameArrivedAtMs.Value > postFirstFrameWindow)
                                {
                                    break;
                                }

                                token.ThrowIfCancellationRequested();

                                using var frameRef = frameReader.TryAcquireLatestFrame();
                                if (frameRef == null)
                                {
                                    await Task.Delay(10, token).ConfigureAwait(false);
                                    continue;
                                }

                                var frameTime = frameRef.SystemRelativeTime;
                                if (frameTime.HasValue && lastFrameTimestamp.HasValue && frameTime.Value == lastFrameTimestamp.Value)
                                {
                                    await Task.Delay(10, token).ConfigureAwait(false);
                                    continue;
                                }

                                SoftwareBitmap? rawBitmap = frameRef.VideoMediaFrame?.SoftwareBitmap;
                                bool ownsRawBitmap = false;
                                if (rawBitmap == null && frameRef.VideoMediaFrame?.Direct3DSurface != null)
                                {
                                    rawBitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frameRef.VideoMediaFrame.Direct3DSurface).AsTask(token).ConfigureAwait(false);
                                    ownsRawBitmap = true;
                                }

                                if (rawBitmap == null || rawBitmap.PixelWidth <= 0 || rawBitmap.PixelHeight <= 0)
                                {
                                    if (ownsRawBitmap) rawBitmap?.Dispose();
                                    await Task.Delay(40, token).ConfigureAwait(false);
                                    continue;
                                }

                                try
                                {
                                    lastFrameTimestamp = frameTime;
                                    if (firstFrameArrivedAtMs == null)
                                    {
                                        firstFrameArrivedAtMs = loopWatch.ElapsedMilliseconds;
                                        firstFrameArrivedMsMetric = firstFrameArrivedAtMs.Value;
                                    }
                                    capturedViaFrameReader = true;
                                    analyzedDistinctFrames++;
                                    imgWidth = rawBitmap.PixelWidth;
                                    imgHeight = rawBitmap.PixelHeight;

                                    if (useOnnxOwnerVerify)
                                    {
                                        byte[] bgraPixels = ExtractBgra32Pixels(rawBitmap);
                                        lastBgraPixels = bgraPixels;

                                        AnalyzeBgraFrameMetrics(bgraPixels, imgWidth, imgHeight, out int frameLum, out int frameSpread, out ulong frameFp);
                                        uniqueFrameFingerprints.Add(frameFp);
                                        FrameAnomalyKind singleFrameAnomaly = ClassifyFrameAnomaly(frameLum, frameSpread, analyzedFrames: 1, uniqueFingerprints: 1);
                                        if (singleFrameAnomaly == FrameAnomalyKind.None)
                                        {
                                            validExposedFrames++;
                                        }

                                        if (EvaluateOnnxFrame(bgraPixels, imgWidth, imgHeight))
                                        {
                                            break;
                                        }

                                        long sinceFirstFrameMs = loopWatch.ElapsedMilliseconds - firstFrameArrivedAtMs.Value;
                                        bool hasAnyNearFace = detectedBoxes.Count > 0;
                                        if (hasAnyNearFace)
                                        {
                                            if (analyzedDistinctFrames >= MinConfirmFramesWhenNotOwner && sinceFirstFrameMs >= MinConfirmWindowMsWhenNotOwner)
                                            {
                                                break;
                                            }
                                        }
                                        else
                                        {
                                            // 未见人脸时仅在收到足够多非纯色/非黑且非完全静止的正常曝光帧且满确认窗口后才提前结束，
                                            // 防止睡眠冷启动前几帧异常废帧提前耗尽确认次数导致误判无人。
                                            bool streamNotFrozen = analyzedDistinctFrames < 3 || uniqueFrameFingerprints.Count > 1;
                                            if (singleFrameAnomaly == FrameAnomalyKind.None &&
                                                streamNotFrozen &&
                                                validExposedFrames >= MinConfirmFramesWhenNoFace &&
                                                sinceFirstFrameMs >= noFaceConfirmWindowMs)
                                            {
                                                break;
                                            }
                                        }
                                    }
                                    else
                                    {
                                        if (includePreviewImage)
                                        {
                                            lastCapturedBgra?.Dispose();
                                            lastCapturedBgra = EnsureBgraPremultipliedCopy(rawBitmap);
                                        }

                                        var detectBitmap = FaceDetector.IsBitmapPixelFormatSupported(rawBitmap.BitmapPixelFormat)
                                            ? SoftwareBitmap.Copy(rawBitmap)
                                            : SoftwareBitmap.Convert(rawBitmap, targetDetectFormat);

                                        lastDetectGrayBitmap?.Dispose();
                                        lastDetectGrayBitmap = detectBitmap;

                                        AnalyzeFrameBrightness(detectBitmap, out int grayLum, out int graySpread);
                                        FrameAnomalyKind grayAnomaly = ClassifyFrameAnomaly(grayLum, graySpread, analyzedFrames: 1, uniqueFingerprints: 0);
                                        if (grayAnomaly == FrameAnomalyKind.None)
                                        {
                                            validExposedFrames++;
                                        }

                                        var faces = await winrtDetector!.DetectFacesAsync(detectBitmap).AsTask(token).ConfigureAwait(false);
                                        if (ClassifyFaces(faces, rawBitmap.PixelWidth, detectedBoxes, farBoxes))
                                        {
                                            break;
                                        }

                                        long sinceFirstFrameMs = loopWatch.ElapsedMilliseconds - firstFrameArrivedAtMs.Value;
                                        if (grayAnomaly == FrameAnomalyKind.None &&
                                            validExposedFrames >= MinConfirmFramesWhenNoFace &&
                                            sinceFirstFrameMs >= noFaceConfirmWindowMs)
                                        {
                                            break;
                                        }
                                    }
                                }
                                finally
                                {
                                    if (ownsRawBitmap)
                                    {
                                        rawBitmap.Dispose();
                                    }
                                }

                                await Task.Delay(analyzedDistinctFrames < 3 ? 40 : 80, token).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            try { await frameReader.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                        }
                    }
                }
                finally
                {
                    frameReader?.Dispose();
                }
            }

            bool attemptSatisfied = useOnnxOwnerVerify
                ? (isOwnerMatched || (detectedBoxes.Count > 0 && FaceOwnerRecognitionService.EnrolledSampleCount == 0))
                : detectedBoxes.Count > 0;

            if (!capturedViaFrameReader)
            {
                return BuildDiagnosticOutcome(CaptureAttemptStatus.NoFrame);
            }

            if (!attemptSatisfied && analyzedDistinctFrames < 2)
            {
                return BuildDiagnosticOutcome(CaptureAttemptStatus.InsufficientFrames);
            }

            int avgLuminance = -1;
            int luminanceSpread = -1;
            if (useOnnxOwnerVerify && lastBgraPixels != null && imgWidth > 0 && imgHeight > 0)
            {
                AnalyzeBgraBrightness(lastBgraPixels, imgWidth, imgHeight, out avgLuminance, out luminanceSpread);
            }
            else if (lastDetectGrayBitmap != null)
            {
                AnalyzeFrameBrightness(lastDetectGrayBitmap, out avgLuminance, out luminanceSpread);
            }

            byte[]? previewPixels = null;
            if (includePreviewImage && imgWidth > 0 && imgHeight > 0)
            {
                if (useOnnxOwnerVerify)
                {
                    previewPixels = bestPreviewPixels ?? lastBgraPixels;
                }
                else if (lastCapturedBgra != null)
                {
                    previewPixels = new byte[imgWidth * imgHeight * 4];
                    lastCapturedBgra.CopyToBuffer(previewPixels.AsBuffer());
                }
            }

            FrameAnomalyKind finalFrameAnomaly = detectedBoxes.Count == 0
                ? ClassifyFrameAnomaly(avgLuminance, luminanceSpread, analyzedDistinctFrames, uniqueFrameFingerprints.Count)
                : FrameAnomalyKind.None;

            return new CaptureAttemptOutcome
            {
                Status = CaptureAttemptStatus.Completed,
                DeviceName = deviceName,
                ResolvedDeviceId = resolvedDeviceId,
                IsSharedReadOnly = isSharedReadOnly,
                ProactiveSharedReadOnly = proactiveSharedReadOnly,
                ProactiveSharedAppKey = proactiveSharedAppKey,
                ProactiveSharedStartTime = proactiveSharedStartTime,
                HasColorSource = hasColorSource,
                CapturedViaFrameReader = capturedViaFrameReader,
                AnalyzedDistinctFrames = analyzedDistinctFrames,
                ValidExposedFrames = validExposedFrames,
                UniqueFrameFingerprints = uniqueFrameFingerprints.Count,
                FirstFrameArrivedMs = firstFrameArrivedMsMetric,
                FrameAnomaly = finalFrameAnomaly,
                FrameReaderStartStatus = frameReaderStartStatus,
                VideoFormatDescription = videoFormatDescription,
                DetectedBoxes = detectedBoxes,
                FarBoxes = farBoxes,
                BestVerifiedFaces = bestVerifiedFaces,
                IsOwnerMatched = isOwnerMatched,
                IsStrangerDetected = isStrangerDetected,
                BestOwnerSimilarity = bestOwnerSimilarity,
                MatchedSampleLabel = matchedSampleLabel,
                TotalInferenceMs = totalInferenceMs,
                ImageWidth = imgWidth,
                ImageHeight = imgHeight,
                BestFrameWidth = bestFrameWidth,
                BestFrameHeight = bestFrameHeight,
                AverageLuminance = avgLuminance,
                LuminanceSpread = luminanceSpread,
                PreviewPixels = previewPixels,
                LastBgraPixels = useOnnxOwnerVerify ? lastBgraPixels : null,
                LatestStrangerEvidence = latestStrangerEvidence
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return BuildDiagnosticOutcome(CaptureAttemptStatus.CaptureException, error: ex);
        }
        finally
        {
            lastDetectGrayBitmap?.Dispose();
            lastCapturedBgra?.Dispose();
            if (mediaCapture != null)
            {
                try { mediaCapture.Dispose(); } catch { }
            }
        }
    }

    private static async Task<RawCaptureOutput> DetectPresenceCoreAsync(
        string? preferredDeviceId,
        bool includePreviewImage,
        bool useOnnxOwnerVerify,
        double ownerSimilarityThreshold,
        bool captureStrangerEvidence,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            if (!await _cameraLock.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
            {
                return new RawCaptureOutput
                {
                    Result = new FaceDetectionResult
                    {
                        IsSuccess = false,
                        UsedOwnerVerification = useOnnxOwnerVerify,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        Message = "摄像头正在执行上一次检测任务，请稍候再试。"
                    }
                };
            }
        }
        catch (OperationCanceledException)
        {
            return new RawCaptureOutput
            {
                Result = new FaceDetectionResult
                {
                    IsSuccess = false,
                    IsCanceled = true,
                    UsedOwnerVerification = useOnnxOwnerVerify,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Message = "摄像头检测已取消。"
                }
            };
        }

        // 核心层 10 秒取消截止；公开入口另有外层等待硬截止，覆盖忽略取消令牌的原生驱动调用
        using var hardTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        hardTimeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        CancellationToken token = hardTimeoutCts.Token;

        try
        {
            FaceDetector? winrtDetector = null;
            BitmapPixelFormat targetDetectFormat = BitmapPixelFormat.Gray8;
            if (!useOnnxOwnerVerify)
            {
                winrtDetector = await FaceDetector.CreateAsync().AsTask(token).ConfigureAwait(false);
                var supportedFormats = FaceDetector.GetSupportedBitmapPixelFormats();
                targetDetectFormat = supportedFormats.Contains(BitmapPixelFormat.Gray8)
                    ? BitmapPixelFormat.Gray8
                    : supportedFormats.First();
            }

            long lastHealthyTicks = Interlocked.Read(ref _lastHealthyCaptureUtcTicks);
            bool wakeOrUnlockPending = Interlocked.Exchange(ref _coldStartRecoveryPending, 0) == 1;
            bool isColdStart = IsColdStartRecoveryNeeded(lastHealthyTicks, DateTime.UtcNow.Ticks, wakeOrUnlockPending);

            // 后台只读巡检第 0 轮始终以 SharedReadOnly 接入，避免依赖不完整的隐私注册表占用记录；
            // 每轮独立拥有并释放原生资源与暂态缓冲，绝不跨轮共享或手动清空局部变量。
            CaptureAttemptOutcome attempt0 = await RunSingleCaptureAttemptAsync(
                preferredDeviceId,
                includePreviewImage,
                useOnnxOwnerVerify,
                ownerSimilarityThreshold,
                captureStrangerEvidence,
                winrtDetector,
                targetDetectFormat,
                forceExclusive: false,
                isColdStart: isColdStart,
                fallbackDeviceName: "默认摄像头",
                token).ConfigureAwait(false);

            if (attempt0.Status == CaptureAttemptStatus.OpenFailed)
            {
                sw.Stop();
                return BuildOpenFailedOutput(attempt0, useOnnxOwnerVerify, sw.ElapsedMilliseconds);
            }

            if (attempt0.Status is CaptureAttemptStatus.OpenException or CaptureAttemptStatus.CaptureException)
            {
                sw.Stop();
                return BuildUnexpectedExceptionOutput(attempt0, useOnnxOwnerVerify, sw.ElapsedMilliseconds);
            }

            CaptureAttemptOutcome finalAttempt = attempt0;
            bool attempt0WasFrameStarved = attempt0.Status is CaptureAttemptStatus.NoFrame or CaptureAttemptStatus.InsufficientFrames;
            bool canFallbackToExclusive = ShouldRetryWithExclusiveControl(
                attempt0.IsSharedReadOnly,
                attempt0.HasColorSource,
                attempt0.ProactiveSharedReadOnly,
                attempt0.Status,
                attempt0.FrameAnomaly,
                attempt0.DetectedBoxes.Count,
                isColdStart);

            if (canFallbackToExclusive)
            {
                string retryReason = attempt0WasFrameStarved
                    ? (attempt0.ProactiveSharedReadOnly
                        ? $"主动 SharedReadOnly 有效帧不足（首帧={attempt0.CapturedViaFrameReader}, 有效帧={attempt0.AnalyzedDistinctFrames}, 格式={attempt0.VideoFormatDescription}）"
                        : $"SharedReadOnly 有效帧不足（首帧={attempt0.CapturedViaFrameReader}, 有效帧={attempt0.AnalyzedDistinctFrames}, 格式={attempt0.VideoFormatDescription}）")
                    : (attempt0.FrameAnomaly != FrameAnomalyKind.None
                        ? $"SharedReadOnly 检测到异常无效帧（异常={attempt0.FrameAnomaly}, 亮度={attempt0.AverageLuminance}/255, 跨度={attempt0.LuminanceSpread}, 指纹={attempt0.UniqueFrameFingerprints}/{attempt0.AnalyzedDistinctFrames}, 格式={attempt0.VideoFormatDescription}）"
                        : $"睡眠/长休眠冷启动 SharedReadOnly 首轮未见近距人脸（帧={attempt0.AnalyzedDistinctFrames}/有效={attempt0.ValidExposedFrames}, 亮度={attempt0.AverageLuminance}/255, 跨度={attempt0.LuminanceSpread}, 格式={attempt0.VideoFormatDescription}）");
                AppLogger.Info($"[SmartLock] {retryReason}，回退 ExclusiveControl 切 720p 重试");

                CaptureAttemptOutcome attempt1 = await RunSingleCaptureAttemptAsync(
                    preferredDeviceId,
                    includePreviewImage,
                    useOnnxOwnerVerify,
                    ownerSimilarityThreshold,
                    captureStrangerEvidence,
                    winrtDetector,
                    targetDetectFormat,
                    forceExclusive: true,
                    isColdStart: false,
                    fallbackDeviceName: attempt0.DeviceName,
                    token).ConfigureAwait(false);

                if (attempt1.Status == CaptureAttemptStatus.OpenException)
                {
                    Exception ex = attempt1.Error ?? new InvalidOperationException("未知独占打开异常");
                    if (!attempt0WasFrameStarved)
                    {
                        AppLogger.Debug($"[SmartLock] 冷启动/异常帧回退 ExclusiveControl 打开受阻 (HRESULT=0x{ex.HResult:X8})，保留 SharedReadOnly 第 0 轮结果继续判定");
                    }
                    else
                    {
                        bool hasKnownApp = !string.IsNullOrEmpty(attempt0.ProactiveSharedAppKey);
                        bool allowBusy = attempt0.Status == CaptureAttemptStatus.NoFrame &&
                                         (hasKnownApp || IsLikelySharingConflictException(ex));

                        sw.Stop();
                        if (allowBusy)
                        {
                            AppLogger.Warn(
                                $"[SmartLock] 回退 ExclusiveControl 时命中外部占用冲突 (HRESULT=0x{ex.HResult:X8}, 设备={attempt1.DeviceName}, " +
                                $"应用={(hasKnownApp ? Path.GetFileName(attempt0.ProactiveSharedAppKey) : "未知")})");
                            return new RawCaptureOutput
                            {
                                Result = new FaceDetectionResult
                                {
                                    IsSuccess = false,
                                    IsCameraBusy = true,
                                    UsedOwnerVerification = useOnnxOwnerVerify,
                                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                                    DeviceName = attempt1.DeviceName,
                                    Message = hasKnownApp
                                        ? $"摄像头正被其他应用 ({Path.GetFileName(attempt0.ProactiveSharedAppKey)}) 独占占用，本次跳过。"
                                        : "摄像头正被其他应用独占占用，本次跳过。"
                                }
                            };
                        }

                        return BuildUnexpectedExceptionOutput(attempt1, useOnnxOwnerVerify, sw.ElapsedMilliseconds);
                    }
                }
                else if (attempt1.Status == CaptureAttemptStatus.CaptureException)
                {
                    if (!attempt0WasFrameStarved)
                    {
                        AppLogger.Warn($"[SmartLock] 冷启动/异常帧回退 ExclusiveControl 采集异常，保留 SharedReadOnly 第 0 轮结果继续判定", attempt1.Error);
                    }
                    else
                    {
                        sw.Stop();
                        return BuildUnexpectedExceptionOutput(attempt1, useOnnxOwnerVerify, sw.ElapsedMilliseconds);
                    }
                }
                else if (attempt1.Status == CaptureAttemptStatus.OpenFailed)
                {
                    AppLogger.Warn(
                        $"[SmartLock] 回退 ExclusiveControl 打开摄像头失败 (设备={attempt1.DeviceName}, 硬件缺失={attempt1.HardwareMissing}, 原因={attempt1.ErrorMessage})");
                    if (attempt0WasFrameStarved)
                    {
                        sw.Stop();
                        return BuildOpenFailedOutput(attempt1, useOnnxOwnerVerify, sw.ElapsedMilliseconds);
                    }
                }
                else
                {
                    // 仅当第 0 轮确实无帧/帧不足时才更新驱动快路径缓存；冷启动 0 脸重试不永久切换设备共享偏好
                    if (attempt0WasFrameStarved && attempt1.CapturedViaFrameReader)
                    {
                        if (!string.IsNullOrEmpty(attempt0.ProactiveSharedAppKey) &&
                            attempt0.ProactiveSharedStartTime > 0)
                        {
                            MarkWebcamEntryAsStale(attempt0.ProactiveSharedAppKey, attempt0.ProactiveSharedStartTime);
                        }
                        else if (!attempt0.ProactiveSharedReadOnly)
                        {
                            string resolvedId = !string.IsNullOrWhiteSpace(attempt1.ResolvedDeviceId)
                                ? attempt1.ResolvedDeviceId
                                : attempt0.ResolvedDeviceId;
                            if (string.IsNullOrWhiteSpace(resolvedId))
                            {
                                lock (_deviceCacheLock)
                                {
                                    resolvedId = _cachedResolvedDeviceId ?? string.Empty;
                                }
                            }
                            MarkDeviceExclusivePreferredWhenIdle(resolvedId);
                        }
                    }

                    if (attempt1.Status == CaptureAttemptStatus.Completed || attempt0WasFrameStarved)
                    {
                        finalAttempt = attempt1;
                    }
                }
            }

            sw.Stop();

            if (finalAttempt.Status is CaptureAttemptStatus.NoFrame or CaptureAttemptStatus.InsufficientFrames)
            {
                bool knownExternalOccupancy = finalAttempt.IsSharedReadOnly &&
                                              !string.IsNullOrEmpty(finalAttempt.ProactiveSharedAppKey);
                string occupancyNote = knownExternalOccupancy
                    ? $"摄像头正被其他应用 ({Path.GetFileName(finalAttempt.ProactiveSharedAppKey)}) 使用，"
                    : string.Empty;
                AppLogger.Warn(
                    $"[SmartLock] 摄像头有效帧不足 (设备={finalAttempt.DeviceName}, 模式={(finalAttempt.IsSharedReadOnly ? "SharedReadOnly" : "ExclusiveControl")}, " +
                    $"首帧={finalAttempt.CapturedViaFrameReader}, 有效帧={finalAttempt.AnalyzedDistinctFrames}, Reader={finalAttempt.FrameReaderStartStatus}, " +
                    $"格式={finalAttempt.VideoFormatDescription}, 确认外部占用={knownExternalOccupancy})");
                return new RawCaptureOutput
                {
                    Result = new FaceDetectionResult
                    {
                        IsSuccess = false,
                        IsCameraBusy = knownExternalOccupancy,
                        UsedOwnerVerification = useOnnxOwnerVerify,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = finalAttempt.DeviceName,
                        Message = finalAttempt.AnalyzedDistinctFrames == 0
                            ? $"{occupancyNote}摄像头未输出有效视频帧。"
                            : $"{occupancyNote}摄像头有效视频帧不足（仅 {finalAttempt.AnalyzedDistinctFrames} 帧），本次无法安全判定。"
                    }
                };
            }

            FrameAnomalyKind finalAnomaly = finalAttempt.DetectedBoxes.Count == 0
                ? finalAttempt.FrameAnomaly
                : FrameAnomalyKind.None;

            if (finalAttempt.DetectedBoxes.Count == 0)
            {
                AppLogger.Info(
                    $"[SmartLock] 摄像头未检出近距人脸诊断 (设备={finalAttempt.DeviceName}, 模式={(finalAttempt.IsSharedReadOnly ? "SharedReadOnly" : "ExclusiveControl")}, " +
                    $"分辨率={finalAttempt.ImageWidth}x{finalAttempt.ImageHeight}, 帧={finalAttempt.AnalyzedDistinctFrames}/有效={finalAttempt.ValidExposedFrames}/指纹={finalAttempt.UniqueFrameFingerprints}, " +
                    $"首帧={finalAttempt.FirstFrameArrivedMs}ms, 亮度={finalAttempt.AverageLuminance}/255, 跨度={finalAttempt.LuminanceSpread}, " +
                    $"异常={finalAnomaly}, 远景人脸={finalAttempt.FarBoxes.Count}, 冷启动={isColdStart}, 耗时={sw.ElapsedMilliseconds}ms)");
            }

            // 检测摄像头是否被物理隐私挡板关闭 / 胶带遮挡 / 输出纯黑死帧 / 非黑纯色过曝死帧 / 驱动冻结静止帧
            if (finalAttempt.DetectedBoxes.Count == 0 && finalAnomaly != FrameAnomalyKind.None)
            {
                byte[]? obstructedPreview = includePreviewImage
                    ? (useOnnxOwnerVerify ? finalAttempt.LastBgraPixels : finalAttempt.PreviewPixels)
                    : null;
                string anomalyMessage = finalAnomaly switch
                {
                    FrameAnomalyKind.BlackOrObstructed =>
                        $"摄像头画面为纯黑/全遮挡（亮度 {finalAttempt.AverageLuminance}/255，可能关闭了物理隐私挡板），已跳过本次锁屏判定。",
                    FrameAnomalyKind.UniformDeadFrame =>
                        $"摄像头输出纯色/过曝无效死帧（亮度 {finalAttempt.AverageLuminance}/255，跨度 {finalAttempt.LuminanceSpread}），无法确认屏前人员。",
                    _ =>
                        $"摄像头输出连续静止冻结帧（采样 {finalAttempt.AnalyzedDistinctFrames} 帧完全无变化，亮度 {finalAttempt.AverageLuminance}/255），无法确认屏前人员。"
                };
                return new RawCaptureOutput
                {
                    PreviewBgraPixels = obstructedPreview,
                    Result = new FaceDetectionResult
                    {
                        IsSuccess = false,
                        IsCameraObstructed = true,
                        UsedOwnerVerification = useOnnxOwnerVerify,
                        ImageWidth = finalAttempt.ImageWidth,
                        ImageHeight = finalAttempt.ImageHeight,
                        AverageLuminance = finalAttempt.AverageLuminance,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = finalAttempt.DeviceName,
                        Message = anomalyMessage
                    }
                };
            }

            Interlocked.Exchange(ref _lastHealthyCaptureUtcTicks, DateTime.UtcNow.Ticks);

            string lowLightHint = (finalAttempt.DetectedBoxes.Count == 0 && finalAttempt.AverageLuminance >= 0 && finalAttempt.AverageLuminance < 32)
                ? $" · 环境偏暗(亮度 {finalAttempt.AverageLuminance}/255)"
                : string.Empty;

            string farFaceHint = finalAttempt.FarBoxes.Count > 0
                ? $" · 已忽略 {finalAttempt.FarBoxes.Count} 张远景背景人脸"
                : string.Empty;

            string msg;
            if (useOnnxOwnerVerify && FaceOwnerRecognitionService.EnrolledSampleCount > 0)
            {
                if (finalAttempt.IsOwnerMatched)
                {
                    msg = $"确认为原主人 (相似度 {finalAttempt.BestOwnerSimilarity:F2} ≥ {ownerSimilarityThreshold:F2}，第 {finalAttempt.AnalyzedDistinctFrames} 帧检出，推理 {finalAttempt.TotalInferenceMs}ms，总耗时 {sw.ElapsedMilliseconds}ms{farFaceHint})";
                }
                else if (finalAttempt.IsStrangerDetected)
                {
                    msg = $"检测到非主人人脸 (最高相似度 {finalAttempt.BestOwnerSimilarity:F2} < {ownerSimilarityThreshold:F2}，已确认 {finalAttempt.AnalyzedDistinctFrames} 帧，总耗时 {sw.ElapsedMilliseconds}ms{farFaceHint})";
                }
                else
                {
                    msg = $"屏幕前未检测到人脸 (离席，已确认 {finalAttempt.AnalyzedDistinctFrames} 帧{farFaceHint}{lowLightHint}，总耗时 {sw.ElapsedMilliseconds}ms)";
                }
            }
            else
            {
                msg = finalAttempt.DetectedBoxes.Count > 0
                    ? $"检测到 {finalAttempt.DetectedBoxes.Count} 张在岗人脸 (第 {finalAttempt.AnalyzedDistinctFrames} 帧检出{farFaceHint}，耗时 {sw.ElapsedMilliseconds}ms)"
                    : $"屏幕前未检测到人脸 (离席，已确认 {finalAttempt.AnalyzedDistinctFrames} 帧{farFaceHint}{lowLightHint}，耗时 {sw.ElapsedMilliseconds}ms)";
            }

            int resultWidth = (useOnnxOwnerVerify && finalAttempt.BestFrameWidth > 0)
                ? finalAttempt.BestFrameWidth
                : finalAttempt.ImageWidth;
            int resultHeight = (useOnnxOwnerVerify && finalAttempt.BestFrameHeight > 0)
                ? finalAttempt.BestFrameHeight
                : finalAttempt.ImageHeight;

            return new RawCaptureOutput
            {
                PreviewBgraPixels = finalAttempt.PreviewPixels,
                Result = new FaceDetectionResult
                {
                    IsSuccess = true,
                    FaceCount = finalAttempt.DetectedBoxes.Count,
                    IgnoredFarFaceCount = finalAttempt.FarBoxes.Count,
                    FaceBoxes = finalAttempt.DetectedBoxes.ToList(),
                    FarFaceBoxes = finalAttempt.FarBoxes.ToList(),
                    VerifiedFaces = finalAttempt.BestVerifiedFaces.ToList(),
                    UsedOwnerVerification = useOnnxOwnerVerify,
                    IsOwnerMatched = finalAttempt.IsOwnerMatched,
                    IsStrangerDetected = finalAttempt.IsStrangerDetected,
                    BestOwnerSimilarity = finalAttempt.BestOwnerSimilarity,
                    MatchedSampleLabel = finalAttempt.MatchedSampleLabel,
                    InferenceMilliseconds = finalAttempt.TotalInferenceMs,
                    ImageWidth = resultWidth,
                    ImageHeight = resultHeight,
                    AverageLuminance = finalAttempt.AverageLuminance,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    DeviceName = finalAttempt.DeviceName,
                    Message = msg,
                    StrangerEvidence = (captureStrangerEvidence && finalAttempt.IsStrangerDetected && !finalAttempt.IsOwnerMatched)
                        ? finalAttempt.LatestStrangerEvidence
                        : null
                }
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            bool timedOut = !cancellationToken.IsCancellationRequested && hardTimeoutCts.IsCancellationRequested;
            return new RawCaptureOutput
            {
                Result = new FaceDetectionResult
                {
                    IsSuccess = false,
                    IsCanceled = !timedOut,
                    UsedOwnerVerification = useOnnxOwnerVerify,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Message = timedOut
                        ? "摄像头唤醒超时（驱动响应过慢或被占用），本次跳过。"
                        : "摄像头检测已取消。"
                }
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            sw.Stop();
            AppLogger.Warn("[SmartLock] 摄像头访问权限被拒绝", ex);
            return new RawCaptureOutput
            {
                Result = new FaceDetectionResult
                {
                    IsSuccess = false,
                    UsedOwnerVerification = useOnnxOwnerVerify,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Message = "摄像头权限被拒绝：请在 Windows 设置 → 隐私和安全性 → 摄像头 中允许桌面应用访问摄像头。"
                }
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            AppLogger.Warn($"[SmartLock] 摄像头初始化或检测异常 (HRESULT=0x{ex.HResult:X8})", ex);
            return new RawCaptureOutput
            {
                Result = new FaceDetectionResult
                {
                    IsSuccess = false,
                    UsedOwnerVerification = useOnnxOwnerVerify,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Message = $"摄像头抽帧失败: {ex.Message}"
                }
            };
        }
        finally
        {
            _cameraLock.Release();
        }
    }

    private static async Task<CountdownMonitorResult> MonitorPresenceUntilDeadlineCoreAsync(
        DateTime deadlineUtc,
        string? preferredDeviceId,
        bool useOnnxOwnerVerify,
        double ownerSimilarityThreshold,
        bool captureStrangerEvidence,
        double manualStrangerInstantLockMaxSimilarity,
        int pollIntervalMs,
        SemaphoreSlim? manualTriggerSignal,
        Action<CountdownPollUpdate>? onSampleEvaluated,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        double initialRemainingMs = Math.Max(0, (deadlineUtc - DateTime.UtcNow).TotalMilliseconds);
        if (initialRemainingMs <= 120)
        {
            return new CountdownMonitorResult
            {
                CameraStreamUnavailable = true,
                Message = "倒计时剩余时间不足，转由终检处理。"
            };
        }

        try
        {
            int lockWaitMs = (int)Math.Clamp(initialRemainingMs, 800, 3000);
            if (!await _cameraLock.WaitAsync(TimeSpan.FromMilliseconds(lockWaitMs), cancellationToken).ConfigureAwait(false))
            {
                return new CountdownMonitorResult
                {
                    CameraStreamUnavailable = true,
                    Message = "摄像头正忙，无法启动倒计时连续核验。"
                };
            }
        }
        catch (OperationCanceledException)
        {
            return new CountdownMonitorResult
            {
                IsCanceled = true,
                Message = "倒计时自动核验已取消。"
            };
        }

        int hardTimeoutSeconds = (int)Math.Clamp((deadlineUtc - DateTime.UtcNow).TotalSeconds + 6.0, 8.0, 72.0);
        using var hardTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        hardTimeoutCts.CancelAfter(TimeSpan.FromSeconds(hardTimeoutSeconds));
        CancellationToken token = hardTimeoutCts.Token;

        MediaCapture? mediaCapture = null;
        MediaFrameReader? frameReader = null;
        SoftwareBitmap? lastDetectGrayBitmap = null;

        try
        {
            FaceDetector? winrtDetector = null;
            BitmapPixelFormat targetDetectFormat = BitmapPixelFormat.Gray8;
            if (!useOnnxOwnerVerify)
            {
                winrtDetector = await FaceDetector.CreateAsync().AsTask(token).ConfigureAwait(false);
                var supportedFormats = FaceDetector.GetSupportedBitmapPixelFormats();
                targetDetectFormat = supportedFormats.Contains(BitmapPixelFormat.Gray8)
                    ? BitmapPixelFormat.Gray8
                    : supportedFormats.First();
            }

            string deviceName = "默认摄像头";
            string resolvedDeviceId = string.Empty;
            bool isSharedReadOnly = false;
            bool attempt0ProactiveSharedReadOnly = false;
            string? proactiveSharedAppKey = null;
            long proactiveSharedStartTime = 0;
            bool streamReady = false;
            TimeSpan? lastFrameTimestamp = null;
            int totalFramesSeen = 0;

            // 倒计时核验同样默认 SharedReadOnly（命中空闲独占快路径且无外部占用时可直连 ExclusiveControl）
            for (int openAttempt = 0; openAttempt < 2; openAttempt++)
            {
                bool forceExclusive = openAttempt > 0;
                (bool initOk, string openedDeviceId, string openedDeviceName, bool openedSharedReadOnly, bool proactiveSharedReadOnly, string? openedAppKey, long openedStartTime, string initError, MediaCapture? captureObj, bool hardwareMissing) openRes;
                try
                {
                    openRes = await OpenMediaCaptureAsync(preferredDeviceId, forceExclusive, token, readOnlyDetection: true).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (UnauthorizedAccessException)
                {
                    throw;
                }
                catch (Exception ex) when (forceExclusive)
                {
                    AppLogger.Warn($"[SmartLock] 倒计时连续核验回退 ExclusiveControl 失败 (HRESULT=0x{ex.HResult:X8}, 设备={deviceName})");
                    return new CountdownMonitorResult
                    {
                        CameraStreamUnavailable = true,
                        Message = !string.IsNullOrEmpty(proactiveSharedAppKey)
                            ? $"摄像头正被其他应用 ({Path.GetFileName(proactiveSharedAppKey)}) 独占占用。"
                            : (IsLikelySharingConflictException(ex)
                                ? "摄像头正被其他应用独占占用。"
                                : $"倒计时回退独占模式失败: {ex.Message}")
                    };
                }

                if (!openRes.initOk || openRes.captureObj == null)
                {
                    string initError = string.IsNullOrWhiteSpace(openRes.initError)
                        ? "打开摄像头失败。"
                        : openRes.initError;
                    if (openAttempt > 0)
                    {
                        AppLogger.Warn(
                            $"[SmartLock] 倒计时连续核验回退 ExclusiveControl 打开摄像头失败 (设备={deviceName}, 原因={initError})");
                    }
                    return new CountdownMonitorResult
                    {
                        CameraStreamUnavailable = true,
                        Message = initError
                    };
                }

                if (frameReader != null)
                {
                    try { await frameReader.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                    frameReader.Dispose();
                    frameReader = null;
                }
                if (mediaCapture != null)
                {
                    try { mediaCapture.Dispose(); } catch { }
                }

                mediaCapture = openRes.captureObj;
                if (!string.IsNullOrWhiteSpace(openRes.openedDeviceId))
                {
                    resolvedDeviceId = openRes.openedDeviceId;
                }
                deviceName = openRes.openedDeviceName;
                isSharedReadOnly = openRes.openedSharedReadOnly;
                if (openAttempt == 0)
                {
                    attempt0ProactiveSharedReadOnly = openRes.proactiveSharedReadOnly;
                }
                if (openRes.proactiveSharedReadOnly)
                {
                    proactiveSharedAppKey = openRes.openedAppKey;
                    proactiveSharedStartTime = openRes.openedStartTime;
                }

                var colorSource = mediaCapture.FrameSources.Values
                    .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color && s.SupportedFormats.Count > 0)
                    .OrderByDescending(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
                    .FirstOrDefault()
                    ?? mediaCapture.FrameSources.Values.FirstOrDefault(s => s.SupportedFormats.Count > 0);

                if (colorSource == null)
                {
                    return new CountdownMonitorResult
                    {
                        CameraStreamUnavailable = true,
                        Message = "摄像头不支持实时帧流，回退至标准终检。"
                    };
                }

                if (!isSharedReadOnly)
                {
                    var curVideoFmt = colorSource.CurrentFormat?.VideoFormat;
                    bool currentFormatAlreadyOptimal =
                        curVideoFmt != null &&
                        IsCpuFriendlySubtype(colorSource.CurrentFormat?.Subtype) &&
                        curVideoFmt.Width >= 640 &&
                        curVideoFmt.Width <= 1280;

                    if (!currentFormatAlreadyOptimal)
                    {
                        var preferredFormat = SelectPreferredFormat(colorSource.SupportedFormats);
                        if (preferredFormat != null && !ReferenceEquals(preferredFormat, colorSource.CurrentFormat))
                        {
                            try { await colorSource.SetFormatAsync(preferredFormat).AsTask(token).ConfigureAwait(false); } catch { }
                        }
                    }
                }

                bool usedNativeReaderFallback = false;
                try
                {
                    frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8).AsTask(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    usedNativeReaderFallback = true;
                    frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource).AsTask(token).ConfigureAwait(false);
                }

                try { frameReader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime; } catch { }

                var startStatus = await frameReader.StartAsync().AsTask(token).ConfigureAwait(false);
                if (startStatus != MediaFrameReaderStartStatus.Success && !usedNativeReaderFallback)
                {
                    frameReader.Dispose();
                    frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource).AsTask(token).ConfigureAwait(false);
                    try { frameReader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime; } catch { }
                    startStatus = await frameReader.StartAsync().AsTask(token).ConfigureAwait(false);
                }

                const int MinRemainingMsForExclusiveFallback = 1200;
                if (startStatus != MediaFrameReaderStartStatus.Success)
                {
                    if (openAttempt == 0 &&
                        isSharedReadOnly &&
                        (deadlineUtc - DateTime.UtcNow).TotalMilliseconds > MinRemainingMsForExclusiveFallback)
                    {
                        AppLogger.Info($"[SmartLock] 倒计时连续核验 SharedReadOnly 启动读取器失败 ({startStatus})，释放会话并回退 ExclusiveControl 重试");
                        try { frameReader.Dispose(); } catch { }
                        frameReader = null;
                        try { mediaCapture.Dispose(); } catch { }
                        mediaCapture = null;
                        continue;
                    }
                    return new CountdownMonitorResult
                    {
                        CameraStreamUnavailable = true,
                        Message = $"无法启动摄像头帧读取器 ({startStatus})。"
                    };
                }

                // 等待首帧到达（主动共享或非 CPU 友好格式如 MJPG 收紧至 900ms；普通 CPU 友好格式保留默认 2500ms）
                long firstFrameTimeout = FirstFrameTimeoutMs;
                if (isSharedReadOnly && openAttempt == 0)
                {
                    bool isNonCpuFriendly = colorSource.CurrentFormat != null &&
                                            !IsCpuFriendlySubtype(colorSource.CurrentFormat.Subtype);
                    if (openRes.proactiveSharedReadOnly || isNonCpuFriendly)
                    {
                        firstFrameTimeout = SharedReadOnlyFirstFrameTimeoutMs;
                    }
                }

                var firstFrameWatch = Stopwatch.StartNew();
                bool gotFirstFrame = false;

                while (firstFrameWatch.ElapsedMilliseconds <= firstFrameTimeout && DateTime.UtcNow < deadlineUtc)
                {
                    token.ThrowIfCancellationRequested();
                    using var probeFrame = frameReader.TryAcquireLatestFrame();
                    if (probeFrame?.VideoMediaFrame != null)
                    {
                        gotFirstFrame = true;
                        break;
                    }
                    await Task.Delay(25, token).ConfigureAwait(false);
                }

                if (!gotFirstFrame &&
                    isSharedReadOnly &&
                    openAttempt == 0 &&
                    (deadlineUtc - DateTime.UtcNow).TotalMilliseconds > MinRemainingMsForExclusiveFallback)
                {
                    string fmtName = colorSource.CurrentFormat?.Subtype ?? "Unknown";
                    AppLogger.Info(openRes.proactiveSharedReadOnly
                        ? $"[SmartLock] 倒计时连续核验主动共享流无帧 (格式={fmtName})，释放会话并回退 ExclusiveControl 重试"
                        : $"[SmartLock] 倒计时连续核验 SharedReadOnly 未收到首帧 (格式={fmtName})，释放会话并回退 ExclusiveControl 重试");
                    int stopWaitMs = Math.Clamp((int)((deadlineUtc - DateTime.UtcNow).TotalMilliseconds / 4), 150, 500);
                    try { await frameReader.StopAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(stopWaitMs)).ConfigureAwait(false); } catch { }
                    try { frameReader.Dispose(); } catch { }
                    frameReader = null;
                    try { mediaCapture.Dispose(); } catch { }
                    mediaCapture = null;
                    if ((deadlineUtc - DateTime.UtcNow).TotalMilliseconds > MinRemainingMsForExclusiveFallback)
                    {
                        continue;
                    }
                    break;
                }

                if (gotFirstFrame)
                {
                    streamReady = true;
                    if (openAttempt == 1)
                    {
                        if (!string.IsNullOrEmpty(proactiveSharedAppKey) && proactiveSharedStartTime > 0)
                        {
                            MarkWebcamEntryAsStale(proactiveSharedAppKey, proactiveSharedStartTime);
                        }
                        else if (!attempt0ProactiveSharedReadOnly)
                        {
                            if (string.IsNullOrWhiteSpace(resolvedDeviceId))
                            {
                                lock (_deviceCacheLock)
                                {
                                    resolvedDeviceId = _cachedResolvedDeviceId ?? string.Empty;
                                }
                            }
                            MarkDeviceExclusivePreferredWhenIdle(resolvedDeviceId);
                        }
                    }
                }
                break;
            }

            if (!streamReady || frameReader == null)
            {
                return new CountdownMonitorResult
                {
                    CameraStreamUnavailable = true,
                    Message = "倒计时期间摄像头未及时出流，回退至标准终检。"
                };
            }

            async Task<FaceDetectionResult> EvaluateBurstAsync(bool isWarmup)
            {
                var burstWatch = Stopwatch.StartNew();
                long maxBurstMs = isWarmup ? 520 : 280;
                int minFrames = isWarmup ? 2 : 1;
                long minWarmupMs = isWarmup ? 320 : 0;

                List<FaceBoxRect> detectedBoxes = [];
                List<FaceBoxRect> farBoxes = [];
                List<VerifiedFaceInfo> bestVerifiedFaces = [];
                bool isOwnerMatched = false;
                bool isStrangerDetected = false;
                double bestOwnerSimilarity = -1.0;
                string matchedSampleLabel = string.Empty;
                long totalInferenceMs = 0;
                int imgWidth = 0;
                int imgHeight = 0;
                int bestFrameWidth = 0;
                int bestFrameHeight = 0;
                int framesInBurst = 0;
                long? burstFirstFrameMs = null;
                byte[]? lastBgraPixels = null;
                StrangerEvidenceFrame? latestStrangerEvidence = null;

                while (burstWatch.ElapsedMilliseconds <= maxBurstMs)
                {
                    token.ThrowIfCancellationRequested();

                    using var frameRef = frameReader.TryAcquireLatestFrame();
                    if (frameRef == null)
                    {
                        await Task.Delay(25, token).ConfigureAwait(false);
                        continue;
                    }

                    var frameTime = frameRef.SystemRelativeTime;
                    if (frameTime.HasValue && lastFrameTimestamp.HasValue && frameTime.Value == lastFrameTimestamp.Value)
                    {
                        await Task.Delay(25, token).ConfigureAwait(false);
                        continue;
                    }

                    SoftwareBitmap? rawBitmap = frameRef.VideoMediaFrame?.SoftwareBitmap;
                    bool ownsRawBitmap = false;
                    if (rawBitmap == null && frameRef.VideoMediaFrame?.Direct3DSurface != null)
                    {
                        rawBitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frameRef.VideoMediaFrame.Direct3DSurface).AsTask(token).ConfigureAwait(false);
                        ownsRawBitmap = true;
                    }

                    if (rawBitmap == null || rawBitmap.PixelWidth <= 0 || rawBitmap.PixelHeight <= 0)
                    {
                        if (ownsRawBitmap) rawBitmap?.Dispose();
                        await Task.Delay(25, token).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        lastFrameTimestamp = frameTime;
                        burstFirstFrameMs ??= burstWatch.ElapsedMilliseconds;
                        framesInBurst++;
                        totalFramesSeen++;
                        imgWidth = rawBitmap.PixelWidth;
                        imgHeight = rawBitmap.PixelHeight;

                        if (useOnnxOwnerVerify)
                        {
                            byte[] bgraPixels = ExtractBgra32Pixels(rawBitmap);
                            lastBgraPixels = bgraPixels;

                            var verify = FaceOwnerRecognitionService.VerifyFrame(
                                bgraPixels,
                                imgWidth,
                                imgHeight,
                                MinNearFaceWidthRatio,
                                ownerSimilarityThreshold);

                            totalInferenceMs = verify.InferenceMilliseconds;

                            bool shouldUpdateBest =
                                verify.IsOwnerMatched ||
                                (!isOwnerMatched && verify.HasNearFace && (bestVerifiedFaces.Count == 0 || verify.BestSimilarity > bestOwnerSimilarity)) ||
                                (!isOwnerMatched && bestVerifiedFaces.Count == 0 && !verify.HasNearFace);

                            if (shouldUpdateBest)
                            {
                                bestFrameWidth = imgWidth;
                                bestFrameHeight = imgHeight;
                                detectedBoxes = verify.NearFaces.Select(f => f.Box).ToList();
                                farBoxes = verify.FarFaces.Select(f => f.Box).ToList();
                                bestVerifiedFaces = verify.NearFaces.ToList();
                                isOwnerMatched = verify.IsOwnerMatched;
                                isStrangerDetected = verify.IsStrangerDetected;
                                bestOwnerSimilarity = verify.BestSimilarity;
                                matchedSampleLabel = verify.MatchedSampleLabel;
                            }

                            if (captureStrangerEvidence)
                            {
                                if (verify.IsOwnerMatched)
                                {
                                    latestStrangerEvidence = null;
                                }
                                else if (verify.IsStrangerDetected && !isOwnerMatched)
                                {
                                    latestStrangerEvidence = new StrangerEvidenceFrame(
                                        (byte[])bgraPixels.Clone(),
                                        imgWidth,
                                        imgHeight,
                                        verify.NearFaces.ToList());
                                }
                            }

                            // 一旦命中主人（或未录入主人时见近距人脸），零延迟立刻放行
                            if (verify.IsOwnerMatched || (!verify.HasEnrolledOwner && verify.HasNearFace))
                            {
                                break;
                            }

                            long sinceFirstMs = burstWatch.ElapsedMilliseconds - burstFirstFrameMs.Value;
                            if (!isWarmup)
                            {
                                // 已预热状态下：检出人脸 1 帧即可；未检出人脸则至多补采样第 2 帧防眨眼/瞬时运动模糊
                                if (detectedBoxes.Count > 0 || framesInBurst >= 2)
                                {
                                    break;
                                }
                            }
                            else if (framesInBurst >= minFrames && sinceFirstMs >= minWarmupMs)
                            {
                                break;
                            }
                        }
                        else
                        {
                            var detectBitmap = FaceDetector.IsBitmapPixelFormatSupported(rawBitmap.BitmapPixelFormat)
                                ? SoftwareBitmap.Copy(rawBitmap)
                                : SoftwareBitmap.Convert(rawBitmap, targetDetectFormat);

                            lastDetectGrayBitmap?.Dispose();
                            lastDetectGrayBitmap = detectBitmap;

                            var faces = await winrtDetector!.DetectFacesAsync(detectBitmap).AsTask(token).ConfigureAwait(false);
                            if (ClassifyFaces(faces, rawBitmap.PixelWidth, detectedBoxes, farBoxes))
                            {
                                break;
                            }

                            long sinceFirstMs = burstWatch.ElapsedMilliseconds - burstFirstFrameMs.Value;
                            if (!isWarmup && framesInBurst >= 1)
                            {
                                break;
                            }
                            if (isWarmup && framesInBurst >= minFrames && sinceFirstMs >= minWarmupMs)
                            {
                                break;
                            }
                        }
                    }
                    finally
                    {
                        if (ownsRawBitmap)
                        {
                            rawBitmap.Dispose();
                        }
                    }

                    await Task.Delay(75, token).ConfigureAwait(false);
                }

                if (framesInBurst == 0)
                {
                    return new FaceDetectionResult
                    {
                        IsSuccess = false,
                        UsedOwnerVerification = useOnnxOwnerVerify,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = deviceName,
                        Message = "本轮未采集到新视频帧。"
                    };
                }

                int avgLuminance = -1;
                int luminanceSpread = -1;
                if (useOnnxOwnerVerify && lastBgraPixels != null && imgWidth > 0 && imgHeight > 0)
                {
                    AnalyzeBgraBrightness(lastBgraPixels, imgWidth, imgHeight, out avgLuminance, out luminanceSpread);
                }
                else if (lastDetectGrayBitmap != null)
                {
                    AnalyzeFrameBrightness(lastDetectGrayBitmap, out avgLuminance, out luminanceSpread);
                }

                FrameAnomalyKind burstAnomaly = detectedBoxes.Count == 0
                    ? ClassifyFrameAnomaly(avgLuminance, luminanceSpread, analyzedFrames: framesInBurst, uniqueFingerprints: 0)
                    : FrameAnomalyKind.None;

                if (burstAnomaly != FrameAnomalyKind.None)
                {
                    string burstAnomalyMsg = burstAnomaly == FrameAnomalyKind.BlackOrObstructed
                        ? $"摄像头画面为纯黑/全遮挡（亮度 {avgLuminance}/255）。"
                        : $"摄像头输出纯色/过曝无效死帧（亮度 {avgLuminance}/255，跨度 {luminanceSpread}）。";
                    return new FaceDetectionResult
                    {
                        IsSuccess = false,
                        IsCameraObstructed = true,
                        UsedOwnerVerification = useOnnxOwnerVerify,
                        ImageWidth = imgWidth,
                        ImageHeight = imgHeight,
                        AverageLuminance = avgLuminance,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = deviceName,
                        Message = burstAnomalyMsg
                    };
                }

                Interlocked.Exchange(ref _lastHealthyCaptureUtcTicks, DateTime.UtcNow.Ticks);

                int resW = (useOnnxOwnerVerify && bestFrameWidth > 0) ? bestFrameWidth : imgWidth;
                int resH = (useOnnxOwnerVerify && bestFrameHeight > 0) ? bestFrameHeight : imgHeight;

                return new FaceDetectionResult
                {
                    IsSuccess = true,
                    FaceCount = detectedBoxes.Count,
                    IgnoredFarFaceCount = farBoxes.Count,
                    FaceBoxes = detectedBoxes,
                    FarFaceBoxes = farBoxes,
                    VerifiedFaces = bestVerifiedFaces,
                    UsedOwnerVerification = useOnnxOwnerVerify,
                    IsOwnerMatched = isOwnerMatched,
                    IsStrangerDetected = isStrangerDetected,
                    BestOwnerSimilarity = bestOwnerSimilarity,
                    MatchedSampleLabel = matchedSampleLabel,
                    InferenceMilliseconds = totalInferenceMs,
                    ImageWidth = resW,
                    ImageHeight = resH,
                    AverageLuminance = avgLuminance,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    DeviceName = deviceName,
                    Message = isOwnerMatched
                        ? $"确认为原主人 (相似度 {bestOwnerSimilarity:F2})"
                        : (isStrangerDetected
                            ? $"检测到非主人人脸 (相似度 {bestOwnerSimilarity:F2})"
                            : (detectedBoxes.Count > 0 ? $"检测到 {detectedBoxes.Count} 张在岗人脸" : "未检测到近距人脸")),
                    StrangerEvidence = (captureStrangerEvidence && isStrangerDetected && !isOwnerMatched)
                        ? latestStrangerEvidence
                        : null
                };
            }

            int pollAttempt = 0;
            int consecutiveEmptyBursts = 0;
            bool wasManualTrigger = false;

            while (true)
            {
                token.ThrowIfCancellationRequested();

                var pollWatch = Stopwatch.StartNew();
                bool isDeadlineCheck = DateTime.UtcNow >= deadlineUtc;
                bool isWarmup = pollAttempt == 0 && totalFramesSeen < 2;

                FaceDetectionResult sample = await EvaluateBurstAsync(isWarmup).ConfigureAwait(false);
                pollAttempt++;

                bool matched = useOnnxOwnerVerify
                    ? (sample.IsSuccess && (sample.IsOwnerMatched || (FaceOwnerRecognitionService.EnrolledSampleCount == 0 && sample.HasFace)))
                    : (sample.IsSuccess && sample.HasFace);

                if (matched)
                {
                    sw.Stop();
                    return new CountdownMonitorResult
                    {
                        CompletedByMatch = true,
                        FinalResult = sample,
                        Message = sample.Message
                    };
                }

                // 若倒计时中途摄像头被拔出/驱动停流（连续 2 轮无法采集到任何新帧），立刻跳出死流并交由上层回退或终检重连/锁屏
                if (!sample.IsSuccess && !sample.IsCameraObstructed)
                {
                    consecutiveEmptyBursts++;
                    if (consecutiveEmptyBursts >= 2)
                    {
                        sw.Stop();
                        return new CountdownMonitorResult
                        {
                            CameraStreamUnavailable = true,
                            FinalResult = sample,
                            Message = "倒计时期间摄像头视频流已中断（设备可能已拔出或断开）。"
                        };
                    }
                }
                else
                {
                    consecutiveEmptyBursts = 0;
                }

                // 若系用户在倒计时内主动动键鼠或点按钮触发的重验，且命中明确非主人人脸 (<0.20)，直接瞬锁防绕过
                if (wasManualTrigger &&
                    useOnnxOwnerVerify &&
                    sample.IsSuccess &&
                    sample.IsStrangerDetected &&
                    sample.BestOwnerSimilarity < manualStrangerInstantLockMaxSimilarity)
                {
                    sw.Stop();
                    return new CountdownMonitorResult
                    {
                        CompletedByManualStrangerLock = true,
                        FinalResult = sample,
                        Message = sample.Message
                    };
                }

                if (isDeadlineCheck || DateTime.UtcNow >= deadlineUtc)
                {
                    sw.Stop();
                    return new CountdownMonitorResult
                    {
                        CompletedByDeadline = true,
                        FinalResult = sample,
                        Message = sample.Message
                    };
                }

                try
                {
                    onSampleEvaluated?.Invoke(new CountdownPollUpdate
                    {
                        SampleResult = sample,
                        WasManualTrigger = wasManualTrigger,
                        PollAttempt = pollAttempt
                    });
                }
                catch { }

                int remainingMs = (int)Math.Ceiling((deadlineUtc - DateTime.UtcNow).TotalMilliseconds);
                if (remainingMs <= 120)
                {
                    wasManualTrigger = false;
                    await Task.Delay(Math.Max(20, remainingMs), token).ConfigureAwait(false);
                    continue;
                }

                // 扣除本轮抽帧推理耗时，保持接近真实的 1.0 秒稳定节拍，避免每轮漂移到 1.2~1.3 秒
                int cadenceWaitMs = Math.Max(150, pollIntervalMs - (int)pollWatch.ElapsedMilliseconds);
                int waitMs = Math.Min(cadenceWaitMs, remainingMs);
                if (manualTriggerSignal != null)
                {
                    wasManualTrigger = await manualTriggerSignal.WaitAsync(waitMs, token).ConfigureAwait(false);
                    if (wasManualTrigger)
                    {
                        // 轻微防抖 100ms，等待用户手部动作或转头到位
                        int debounceMs = Math.Min(100, Math.Max(0, (int)(deadlineUtc - DateTime.UtcNow).TotalMilliseconds));
                        if (debounceMs > 15)
                        {
                            await Task.Delay(debounceMs, token).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    wasManualTrigger = false;
                    await Task.Delay(waitMs, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            bool timedOut = !cancellationToken.IsCancellationRequested && hardTimeoutCts.IsCancellationRequested;
            return new CountdownMonitorResult
            {
                IsCanceled = !timedOut,
                CameraStreamUnavailable = timedOut,
                Message = timedOut ? "倒计时连续核验超时，回退处理。" : "倒计时自动核验已取消。"
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            sw.Stop();
            AppLogger.Warn("[SmartLock] 倒计时连续核验摄像头权限被拒绝", ex);
            return new CountdownMonitorResult
            {
                CameraStreamUnavailable = true,
                Message = "摄像头权限被拒绝。"
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            AppLogger.Warn("[SmartLock] 倒计时连续核验异常", ex);
            return new CountdownMonitorResult
            {
                CameraStreamUnavailable = true,
                Message = $"倒计时连续核验异常: {ex.Message}"
            };
        }
        finally
        {
            if (frameReader != null)
            {
                try { await frameReader.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                frameReader.Dispose();
            }
            lastDetectGrayBitmap?.Dispose();
            if (mediaCapture != null)
            {
                try { mediaCapture.Dispose(); } catch { }
            }
            _cameraLock.Release();
        }
    }

    private static async Task<RawEnrollOutput> CaptureAndEnrollOwnerCoreAsync(
        string? preferredDeviceId,
        string? sampleLabel,
        bool includePreviewImage,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            if (!await _cameraLock.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
            {
                return new RawEnrollOutput
                {
                    Result = new OwnerEnrollmentResult
                    {
                        IsSuccess = false,
                        TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        Message = "摄像头正忙，请稍候再试。"
                    }
                };
            }
        }
        catch (OperationCanceledException)
        {
            return new RawEnrollOutput
            {
                Result = new OwnerEnrollmentResult
                {
                    IsSuccess = false,
                    IsCanceled = true,
                    TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Message = "录入已取消。"
                }
            };
        }

        using var hardTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        hardTimeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        CancellationToken token = hardTimeoutCts.Token;

        MediaCapture? mediaCapture = null;
        try
        {
            byte[]? capturedBgra = null;
            int imgWidth = 0;
            int imgHeight = 0;
            int distinctFrames = 0;
            string deviceName = "默认摄像头";
            bool isSharedReadOnly = false;
            string? proactiveSharedAppKey = null;
            long proactiveSharedStartTime = 0;

            for (int openAttempt = 0; openAttempt < 2; openAttempt++)
            {
                bool forceExclusive = openAttempt > 0;
                (bool initOk, string openedDeviceId, string openedDeviceName, bool openedSharedReadOnly, bool proactiveSharedReadOnly, string? openedAppKey, long openedStartTime, string initError, MediaCapture? captureObj, bool hardwareMissing) openRes;
                try
                {
                    openRes = await OpenMediaCaptureAsync(preferredDeviceId, forceExclusive, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (UnauthorizedAccessException) { throw; }
                catch when (forceExclusive && !string.IsNullOrEmpty(proactiveSharedAppKey))
                {
                    sw.Stop();
                    return new RawEnrollOutput
                    {
                        Result = new OwnerEnrollmentResult
                        {
                            IsSuccess = false,
                            TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                            ElapsedMilliseconds = sw.ElapsedMilliseconds,
                            DeviceName = deviceName,
                            Message = $"摄像头正被其他应用 ({Path.GetFileName(proactiveSharedAppKey)}) 独占占用，请稍后再试。"
                        }
                    };
                }

                if (!openRes.initOk || openRes.captureObj == null)
                {
                    if (openAttempt == 0)
                    {
                        return new RawEnrollOutput
                        {
                            Result = new OwnerEnrollmentResult
                            {
                                IsSuccess = false,
                                TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                                ElapsedMilliseconds = sw.ElapsedMilliseconds,
                                DeviceName = openRes.openedDeviceName,
                                Message = openRes.initError
                            }
                        };
                    }
                    break;
                }

                if (mediaCapture != null)
                {
                    try { mediaCapture.Dispose(); } catch { }
                }
                mediaCapture = openRes.captureObj;
                deviceName = openRes.openedDeviceName;
                isSharedReadOnly = openRes.openedSharedReadOnly;
                if (openRes.proactiveSharedReadOnly)
                {
                    proactiveSharedAppKey = openRes.openedAppKey;
                    proactiveSharedStartTime = openRes.openedStartTime;
                }
                long firstFrameTimeout = openRes.proactiveSharedReadOnly ? SharedReadOnlyFirstFrameTimeoutMs : FirstFrameTimeoutMs;

                var colorSource = mediaCapture.FrameSources.Values
                    .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color && s.SupportedFormats.Count > 0)
                    .OrderByDescending(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
                    .FirstOrDefault()
                    ?? mediaCapture.FrameSources.Values.FirstOrDefault(s => s.SupportedFormats.Count > 0);

                if (colorSource != null)
                {
                    if (!isSharedReadOnly)
                    {
                        var curVideoFmt = colorSource.CurrentFormat?.VideoFormat;
                        bool currentFormatAlreadyOptimal =
                            curVideoFmt != null &&
                            IsCpuFriendlySubtype(colorSource.CurrentFormat?.Subtype) &&
                            curVideoFmt.Width >= 640 &&
                            curVideoFmt.Width <= 1280;

                        if (!currentFormatAlreadyOptimal)
                        {
                            var preferredFormat = SelectPreferredFormat(colorSource.SupportedFormats);
                            if (preferredFormat != null && !ReferenceEquals(preferredFormat, colorSource.CurrentFormat))
                            {
                                try { await colorSource.SetFormatAsync(preferredFormat).AsTask(token).ConfigureAwait(false); } catch { }
                            }
                        }
                    }

                    MediaFrameReader? frameReader = null;
                    bool usedNativeFallback = false;
                    try
                    {
                        try
                        {
                            frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8).AsTask(token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch
                        {
                            usedNativeFallback = true;
                            frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource).AsTask(token).ConfigureAwait(false);
                        }

                        var startStatus = await frameReader.StartAsync().AsTask(token).ConfigureAwait(false);
                        if (startStatus != MediaFrameReaderStartStatus.Success && !usedNativeFallback)
                        {
                            frameReader.Dispose();
                            frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource).AsTask(token).ConfigureAwait(false);
                            startStatus = await frameReader.StartAsync().AsTask(token).ConfigureAwait(false);
                        }

                        if (startStatus == MediaFrameReaderStartStatus.Success)
                        {
                            try
                            {
                                var loopWatch = Stopwatch.StartNew();
                                long? firstFrameAtMs = null;
                                TimeSpan? lastTs = null;

                                while (true)
                                {
                                    long elapsed = loopWatch.ElapsedMilliseconds;
                                    if (firstFrameAtMs == null ? elapsed > firstFrameTimeout : elapsed - firstFrameAtMs.Value > 1200)
                                    {
                                        break;
                                    }

                                    token.ThrowIfCancellationRequested();

                                    using var frameRef = frameReader.TryAcquireLatestFrame();
                                    if (frameRef == null)
                                    {
                                        await Task.Delay(45, token).ConfigureAwait(false);
                                        continue;
                                    }

                                    var ts = frameRef.SystemRelativeTime;
                                    if (ts.HasValue && lastTs.HasValue && ts.Value == lastTs.Value)
                                    {
                                        await Task.Delay(40, token).ConfigureAwait(false);
                                        continue;
                                    }

                                    SoftwareBitmap? rawBitmap = frameRef.VideoMediaFrame?.SoftwareBitmap;
                                    bool ownsRaw = false;
                                    if (rawBitmap == null && frameRef.VideoMediaFrame?.Direct3DSurface != null)
                                    {
                                        rawBitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frameRef.VideoMediaFrame.Direct3DSurface).AsTask(token).ConfigureAwait(false);
                                        ownsRaw = true;
                                    }

                                    if (rawBitmap == null || rawBitmap.PixelWidth <= 0 || rawBitmap.PixelHeight <= 0)
                                    {
                                        if (ownsRaw) rawBitmap?.Dispose();
                                        await Task.Delay(40, token).ConfigureAwait(false);
                                        continue;
                                    }

                                    try
                                    {
                                        lastTs = ts;
                                        firstFrameAtMs ??= loopWatch.ElapsedMilliseconds;
                                        distinctFrames++;
                                        imgWidth = rawBitmap.PixelWidth;
                                        imgHeight = rawBitmap.PixelHeight;
                                        capturedBgra = ExtractBgra32Pixels(rawBitmap);

                                        long sinceFirst = loopWatch.ElapsedMilliseconds - firstFrameAtMs.Value;
                                        if (distinctFrames >= MinWarmupFramesForEnroll && sinceFirst >= MinWarmupWindowMsForEnroll)
                                        {
                                            break;
                                        }
                                    }
                                    finally
                                    {
                                        if (ownsRaw) rawBitmap.Dispose();
                                    }

                                    await Task.Delay(90, token).ConfigureAwait(false);
                                }
                            }
                            finally
                            {
                                try { await frameReader.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                            }
                        }
                    }
                    finally
                    {
                        frameReader?.Dispose();
                    }
                }

                if (openRes.proactiveSharedReadOnly && capturedBgra == null && openAttempt == 0)
                {
                    AppLogger.Debug("[SmartLock] 录入时主动 SharedReadOnly 未收到视频帧，自动回退 ExclusiveControl 重试");
                    distinctFrames = 0;
                    imgWidth = 0;
                    imgHeight = 0;
                    try { mediaCapture.Dispose(); } catch { }
                    mediaCapture = null;
                    continue;
                }

                if (openAttempt == 1 && capturedBgra != null && !string.IsNullOrEmpty(proactiveSharedAppKey) && proactiveSharedStartTime > 0)
                {
                    MarkWebcamEntryAsStale(proactiveSharedAppKey, proactiveSharedStartTime);
                }

                break;
            }

            if (capturedBgra == null && !isSharedReadOnly && mediaCapture != null)
            {
                try
                {
                    using var stream = new InMemoryRandomAccessStream();
                    await mediaCapture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), stream).AsTask(token).ConfigureAwait(false);
                    stream.Seek(0);
                    var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
                    using var rawBitmap = await decoder.GetSoftwareBitmapAsync().AsTask(token).ConfigureAwait(false);
                    imgWidth = rawBitmap.PixelWidth;
                    imgHeight = rawBitmap.PixelHeight;
                    capturedBgra = ExtractBgra32Pixels(rawBitmap);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"[SmartLock] 主人录入 JPEG 拍照兜底失败 (HRESULT=0x{ex.HResult:X8}, 设备={deviceName})", ex);
                }
            }

            if (capturedBgra == null || imgWidth <= 0 || imgHeight <= 0)
            {
                sw.Stop();
                return new RawEnrollOutput
                {
                    Result = new OwnerEnrollmentResult
                    {
                        IsSuccess = false,
                        TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = deviceName,
                        Message = "摄像头未能采集到有效图像，请检查隐私挡板或摄像头占用情况。"
                    }
                };
            }

            AnalyzeBgraBrightness(capturedBgra, imgWidth, imgHeight, out int avgLum, out int spread);
            if (avgLum >= 0 && avgLum <= 4 && spread >= 0 && spread <= 6)
            {
                sw.Stop();
                return new RawEnrollOutput
                {
                    PreviewBgraPixels = includePreviewImage ? capturedBgra : null,
                    ImageWidth = imgWidth,
                    ImageHeight = imgHeight,
                    Result = new OwnerEnrollmentResult
                    {
                        IsSuccess = false,
                        TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = deviceName,
                        Message = "摄像头画面为纯黑/被遮挡，请打开镜头隐私挡板后再录入。"
                    }
                };
            }

            var candidate = FaceOwnerRecognitionService.ExtractEnrollmentCandidate(
                capturedBgra,
                imgWidth,
                imgHeight,
                MinNearFaceWidthRatio);

            sw.Stop();

            if (!candidate.Success || candidate.Embedding == null)
            {
                return new RawEnrollOutput
                {
                    PreviewBgraPixels = includePreviewImage ? capturedBgra : null,
                    ImageWidth = imgWidth,
                    ImageHeight = imgHeight,
                    NearFaces = candidate.AllNearFaces,
                    FarFaceBoxes = candidate.FarFaces.Select(f => f.Box).ToList(),
                    Result = new OwnerEnrollmentResult
                    {
                        IsSuccess = false,
                        TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = deviceName,
                        Message = candidate.Message
                    }
                };
            }

            var (added, totalCount, maxSimWithExisting, rejectReason) = FaceOwnerRecognitionService.AddOwnerSample(
                candidate.Embedding,
                sampleLabel);

            string simNote = maxSimWithExisting >= 0
                ? $"，与已有样本最高相似度 {maxSimWithExisting:F2}"
                : string.Empty;

            return new RawEnrollOutput
            {
                PreviewBgraPixels = includePreviewImage ? capturedBgra : null,
                ImageWidth = imgWidth,
                ImageHeight = imgHeight,
                NearFaces = candidate.AllNearFaces,
                FarFaceBoxes = candidate.FarFaces.Select(f => f.Box).ToList(),
                Result = new OwnerEnrollmentResult
                {
                    IsSuccess = added,
                    TotalSamples = totalCount,
                    SimilarityWithExisting = maxSimWithExisting,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    DeviceName = deviceName,
                    Message = added
                        ? $"主人人脸录入成功！当前共 {totalCount}/{FaceOwnerRecognitionService.MaxEnrolledSamples} 个样本{simNote}（总耗时 {sw.ElapsedMilliseconds}ms）"
                        : (string.IsNullOrWhiteSpace(rejectReason) ? "保存主人人脸特征失败。" : rejectReason)
                }
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            bool timedOut = !cancellationToken.IsCancellationRequested && hardTimeoutCts.IsCancellationRequested;
            return new RawEnrollOutput
            {
                Result = new OwnerEnrollmentResult
                {
                    IsSuccess = false,
                    IsCanceled = !timedOut,
                    TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Message = timedOut ? "摄像头采集超时，请重试。" : "录入已取消。"
                }
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            sw.Stop();
            AppLogger.Warn("[SmartLock] 录入时摄像头权限被拒绝", ex);
            return new RawEnrollOutput
            {
                Result = new OwnerEnrollmentResult
                {
                    IsSuccess = false,
                    TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Message = "摄像头权限被拒绝：请在 Windows 设置 → 隐私和安全性 → 摄像头 中允许桌面应用访问摄像头。"
                }
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            AppLogger.Warn("[SmartLock] 录入主人人脸异常", ex);
            return new RawEnrollOutput
            {
                Result = new OwnerEnrollmentResult
                {
                    IsSuccess = false,
                    TotalSamples = FaceOwnerRecognitionService.EnrolledSampleCount,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Message = $"录入失败: {ex.Message}"
                }
            };
        }
        finally
        {
            if (mediaCapture != null)
            {
                try { mediaCapture.Dispose(); } catch { }
            }
            _cameraLock.Release();
        }
    }

    private static async Task<RawPhotoCaptureOutput> CapturePhotoCoreAsync(
        string? preferredDeviceId,
        string outputDirectory,
        bool includePreviewImage,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            if (!await _cameraLock.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
            {
                return new RawPhotoCaptureOutput
                {
                    Result = new CameraPhotoCaptureResult
                    {
                        IsSuccess = false,
                        DirectoryPath = outputDirectory,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        Message = "摄像头正在执行其他检测任务，请稍候再试。"
                    }
                };
            }
        }
        catch (OperationCanceledException)
        {
            return new RawPhotoCaptureOutput
            {
                Result = new CameraPhotoCaptureResult
                {
                    IsSuccess = false,
                    IsCanceled = true,
                    DirectoryPath = outputDirectory,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Message = "拍照已取消。"
                }
            };
        }

        using var hardTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        hardTimeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        CancellationToken token = hardTimeoutCts.Token;

        MediaCapture? mediaCapture = null;
        SoftwareBitmap? latestWarmupBitmap = null;
        string deviceName = "默认摄像头";
        bool isSharedReadOnly = false;
        string? proactiveSharedAppKey = null;
        long proactiveSharedStartTime = 0;

        try
        {
            byte[]? capturedBgra = null;
            int imgWidth = 0;
            int imgHeight = 0;
            int distinctFrames = 0;

            for (int openAttempt = 0; openAttempt < 2; openAttempt++)
            {
                bool forceExclusive = openAttempt > 0;
                (bool initOk, string openedDeviceId, string openedDeviceName, bool openedSharedReadOnly, bool proactiveSharedReadOnly, string? openedAppKey, long openedStartTime, string initError, MediaCapture? captureObj, bool hardwareMissing) openRes;
                try
                {
                    openRes = await OpenMediaCaptureAsync(preferredDeviceId, forceExclusive, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (UnauthorizedAccessException) { throw; }
                catch when (forceExclusive && !string.IsNullOrEmpty(proactiveSharedAppKey))
                {
                    sw.Stop();
                    return new RawPhotoCaptureOutput
                    {
                        Result = new CameraPhotoCaptureResult
                        {
                            IsSuccess = false,
                            IsCameraBusy = true,
                            DirectoryPath = outputDirectory,
                            ElapsedMilliseconds = sw.ElapsedMilliseconds,
                            DeviceName = deviceName,
                            Message = $"摄像头正被其他应用 ({Path.GetFileName(proactiveSharedAppKey)}) 独占占用，请稍后再试。"
                        }
                    };
                }

                if (!openRes.initOk || openRes.captureObj == null)
                {
                    if (openAttempt == 0 || openRes.hardwareMissing)
                    {
                        sw.Stop();
                        return new RawPhotoCaptureOutput
                        {
                            Result = new CameraPhotoCaptureResult
                            {
                                IsSuccess = false,
                                IsCameraHardwareMissing = openRes.hardwareMissing,
                                DirectoryPath = outputDirectory,
                                ElapsedMilliseconds = sw.ElapsedMilliseconds,
                                DeviceName = openRes.openedDeviceName,
                                Message = openRes.initError
                            }
                        };
                    }
                    break;
                }

                if (mediaCapture != null)
                {
                    try { mediaCapture.Dispose(); } catch { }
                }
                mediaCapture = openRes.captureObj;
                deviceName = openRes.openedDeviceName;
                isSharedReadOnly = openRes.openedSharedReadOnly;
                if (openRes.proactiveSharedReadOnly)
                {
                    proactiveSharedAppKey = openRes.openedAppKey;
                    proactiveSharedStartTime = openRes.openedStartTime;
                }
                long firstFrameTimeout = openRes.proactiveSharedReadOnly ? SharedReadOnlyFirstFrameTimeoutMs : FirstFrameTimeoutMs;

                var colorSource = mediaCapture.FrameSources.Values
                    .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color && s.SupportedFormats.Count > 0)
                    .OrderByDescending(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
                    .FirstOrDefault()
                    ?? mediaCapture.FrameSources.Values.FirstOrDefault(s => s.SupportedFormats.Count > 0);

                if (colorSource != null)
                {
                    if (!isSharedReadOnly)
                    {
                        // 拍照优先选择 1080p/720p 高清格式（避免沿用检测流停留在 640x480）
                        var preferredPhotoFormat = SelectPreferredPhotoFormat(colorSource.SupportedFormats);
                        if (preferredPhotoFormat != null && !ReferenceEquals(preferredPhotoFormat, colorSource.CurrentFormat))
                        {
                            try { await colorSource.SetFormatAsync(preferredPhotoFormat).AsTask(token).ConfigureAwait(false); } catch { }
                        }
                    }

                    MediaFrameReader? frameReader = null;
                    bool usedNativeFallback = false;
                    try
                    {
                        try
                        {
                            frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8).AsTask(token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch
                        {
                            usedNativeFallback = true;
                            frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource).AsTask(token).ConfigureAwait(false);
                        }

                        var startStatus = await frameReader.StartAsync().AsTask(token).ConfigureAwait(false);
                        if (startStatus != MediaFrameReaderStartStatus.Success && !usedNativeFallback)
                        {
                            frameReader.Dispose();
                            frameReader = await mediaCapture.CreateFrameReaderAsync(colorSource).AsTask(token).ConfigureAwait(false);
                            startStatus = await frameReader.StartAsync().AsTask(token).ConfigureAwait(false);
                        }

                        if (startStatus == MediaFrameReaderStartStatus.Success)
                        {
                            try
                            {
                                var loopWatch = Stopwatch.StartNew();
                                long? firstFrameAtMs = null;
                                TimeSpan? lastTs = null;

                                while (true)
                                {
                                    long elapsed = loopWatch.ElapsedMilliseconds;
                                    if (firstFrameAtMs == null ? elapsed > firstFrameTimeout : elapsed - firstFrameAtMs.Value > 1400)
                                    {
                                        break;
                                    }

                                    token.ThrowIfCancellationRequested();

                                    using var frameRef = frameReader.TryAcquireLatestFrame();
                                    if (frameRef == null)
                                    {
                                        await Task.Delay(45, token).ConfigureAwait(false);
                                        continue;
                                    }

                                    var ts = frameRef.SystemRelativeTime;
                                    if (ts.HasValue && lastTs.HasValue && ts.Value == lastTs.Value)
                                    {
                                        await Task.Delay(40, token).ConfigureAwait(false);
                                        continue;
                                    }

                                    SoftwareBitmap? rawBitmap = frameRef.VideoMediaFrame?.SoftwareBitmap;
                                    bool ownsRaw = false;
                                    if (rawBitmap == null && frameRef.VideoMediaFrame?.Direct3DSurface != null)
                                    {
                                        rawBitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frameRef.VideoMediaFrame.Direct3DSurface).AsTask(token).ConfigureAwait(false);
                                        ownsRaw = true;
                                    }

                                    if (rawBitmap == null || rawBitmap.PixelWidth <= 0 || rawBitmap.PixelHeight <= 0)
                                    {
                                        if (ownsRaw) rawBitmap?.Dispose();
                                        await Task.Delay(40, token).ConfigureAwait(false);
                                        continue;
                                    }

                                    try
                                    {
                                        lastTs = ts;
                                        firstFrameAtMs ??= loopWatch.ElapsedMilliseconds;
                                        distinctFrames++;
                                        imgWidth = rawBitmap.PixelWidth;
                                        imgHeight = rawBitmap.PixelHeight;

                                        long sinceFirst = loopWatch.ElapsedMilliseconds - firstFrameAtMs.Value;
                                        if (distinctFrames >= MinWarmupFramesForPhoto && sinceFirst >= MinWarmupWindowMsForPhoto)
                                        {
                                            // 仅在最终收敛帧一次性提取 BGRA 字节，避免预热帧重复分配 LOH 大数组
                                            capturedBgra = ExtractBgra32Pixels(rawBitmap);
                                            latestWarmupBitmap?.Dispose();
                                            latestWarmupBitmap = null;
                                            break;
                                        }

                                        // 预热尚未完成时仅保留最新原生帧引用，防止窗口超时前提前退循环丢帧
                                        var nextCopy = SoftwareBitmap.Copy(rawBitmap);
                                        latestWarmupBitmap?.Dispose();
                                        latestWarmupBitmap = nextCopy;
                                    }
                                    finally
                                    {
                                        if (ownsRaw) rawBitmap.Dispose();
                                    }

                                    await Task.Delay(90, token).ConfigureAwait(false);
                                }

                                if (capturedBgra == null && latestWarmupBitmap != null)
                                {
                                    imgWidth = latestWarmupBitmap.PixelWidth;
                                    imgHeight = latestWarmupBitmap.PixelHeight;
                                    capturedBgra = ExtractBgra32Pixels(latestWarmupBitmap);
                                    latestWarmupBitmap.Dispose();
                                    latestWarmupBitmap = null;
                                }
                            }
                            finally
                            {
                                try { await frameReader.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                            }
                        }
                    }
                    finally
                    {
                        frameReader?.Dispose();
                    }
                }

                if (openRes.proactiveSharedReadOnly && capturedBgra == null && openAttempt == 0)
                {
                    AppLogger.Debug("[SmartLock] 手动拍照主动 SharedReadOnly 未收到视频帧，自动回退 ExclusiveControl 重试");
                    distinctFrames = 0;
                    imgWidth = 0;
                    imgHeight = 0;
                    latestWarmupBitmap?.Dispose();
                    latestWarmupBitmap = null;
                    try { mediaCapture.Dispose(); } catch { }
                    mediaCapture = null;
                    continue;
                }

                if (openAttempt == 1 && capturedBgra != null && !string.IsNullOrEmpty(proactiveSharedAppKey) && proactiveSharedStartTime > 0)
                {
                    MarkWebcamEntryAsStale(proactiveSharedAppKey, proactiveSharedStartTime);
                }

                break;
            }

            if (capturedBgra == null && !isSharedReadOnly && mediaCapture != null)
            {
                try
                {
                    using var stream = new InMemoryRandomAccessStream();
                    await mediaCapture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), stream).AsTask(token).ConfigureAwait(false);
                    stream.Seek(0);
                    var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
                    using var rawBitmap = await decoder.GetSoftwareBitmapAsync().AsTask(token).ConfigureAwait(false);
                    imgWidth = rawBitmap.PixelWidth;
                    imgHeight = rawBitmap.PixelHeight;
                    capturedBgra = ExtractBgra32Pixels(rawBitmap);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"[SmartLock] 手动拍照 JPEG 兜底失败 (HRESULT=0x{ex.HResult:X8}, 设备={deviceName})", ex);
                }
            }

            // 采帧完毕立刻释放摄像头硬件并熄灭指示灯，避免拖到 JPEG 编码落盘完成后才释放
            if (mediaCapture != null)
            {
                try { mediaCapture.Dispose(); } catch { }
                mediaCapture = null;
            }

            if (capturedBgra == null || imgWidth <= 0 || imgHeight <= 0)
            {
                sw.Stop();
                bool knownExternalOccupancy = isSharedReadOnly && !string.IsNullOrEmpty(proactiveSharedAppKey);
                string occupancyNote = knownExternalOccupancy
                    ? $"摄像头正被其他应用 ({Path.GetFileName(proactiveSharedAppKey)}) 使用，"
                    : string.Empty;
                return new RawPhotoCaptureOutput
                {
                    Result = new CameraPhotoCaptureResult
                    {
                        IsSuccess = false,
                        IsCameraBusy = knownExternalOccupancy,
                        DirectoryPath = outputDirectory,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = deviceName,
                        Message = $"{occupancyNote}摄像头未能采集到有效图像，请检查隐私挡板或摄像头占用情况。"
                    }
                };
            }

            // 落盘前再检查取消状态，防止窗口关闭或外层超时后静默写入多余照片
            token.ThrowIfCancellationRequested();

            AnalyzeBgraBrightness(capturedBgra, imgWidth, imgHeight, out int avgLum, out int spread);
            bool isObstructed = avgLum >= 0 && avgLum <= 4 && spread >= 0 && spread <= 6;

            // 磁盘保存单独捕获异常，避免目录无写入权限 (UnauthorizedAccessException) 被误报为摄像头权限拒绝
            string savedFilePath;
            try
            {
                savedFilePath = SaveCleanPhotoJpeg(capturedBgra, imgWidth, imgHeight, outputDirectory);
            }
            catch (UnauthorizedAccessException ex)
            {
                sw.Stop();
                AppLogger.Warn($"[SmartLock] 保存照片失败（目标目录无写入权限: {outputDirectory}）", ex);
                return new RawPhotoCaptureOutput
                {
                    Result = new CameraPhotoCaptureResult
                    {
                        IsSuccess = false,
                        DirectoryPath = outputDirectory,
                        ImageWidth = imgWidth,
                        ImageHeight = imgHeight,
                        AverageLuminance = avgLum,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = deviceName,
                        Message = $"无法将照片保存到目录（无写入权限）：{outputDirectory}"
                    }
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                AppLogger.Warn($"[SmartLock] 保存照片到磁盘失败 ({outputDirectory})", ex);
                return new RawPhotoCaptureOutput
                {
                    Result = new CameraPhotoCaptureResult
                    {
                        IsSuccess = false,
                        DirectoryPath = outputDirectory,
                        ImageWidth = imgWidth,
                        ImageHeight = imgHeight,
                        AverageLuminance = avgLum,
                        ElapsedMilliseconds = sw.ElapsedMilliseconds,
                        DeviceName = deviceName,
                        Message = $"保存照片文件失败：{ex.Message}"
                    }
                };
            }

            string savedFileName = Path.GetFileName(savedFilePath);
            sw.Stop();

            AppLogger.Info($"[SmartLock] 手动拍照已保存无框原图: {savedFilePath} ({imgWidth}x{imgHeight}, 设备={deviceName}, 耗时={sw.ElapsedMilliseconds}ms)");

            return new RawPhotoCaptureOutput
            {
                PreviewBgraPixels = includePreviewImage ? capturedBgra : null,
                Result = new CameraPhotoCaptureResult
                {
                    IsSuccess = true,
                    IsCameraObstructed = isObstructed,
                    FilePath = savedFilePath,
                    FileName = savedFileName,
                    DirectoryPath = outputDirectory,
                    ImageWidth = imgWidth,
                    ImageHeight = imgHeight,
                    AverageLuminance = avgLum,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    DeviceName = deviceName,
                    Message = $"拍照成功，已保存至 {savedFilePath}"
                }
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            bool timedOut = !cancellationToken.IsCancellationRequested && hardTimeoutCts.IsCancellationRequested;
            return new RawPhotoCaptureOutput
            {
                Result = new CameraPhotoCaptureResult
                {
                    IsSuccess = false,
                    IsCanceled = !timedOut,
                    DirectoryPath = outputDirectory,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    DeviceName = deviceName,
                    Message = timedOut ? "摄像头采集超时，请重试。" : "拍照已取消。"
                }
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            sw.Stop();
            AppLogger.Warn("[SmartLock] 拍照时摄像头权限被拒绝", ex);
            return new RawPhotoCaptureOutput
            {
                Result = new CameraPhotoCaptureResult
                {
                    IsSuccess = false,
                    DirectoryPath = outputDirectory,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    DeviceName = deviceName,
                    Message = "摄像头权限被拒绝：请在 Windows 设置 → 隐私和安全性 → 摄像头 中允许桌面应用访问摄像头。"
                }
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            AppLogger.Warn($"[SmartLock] 手动拍照异常 (设备={deviceName})", ex);
            return new RawPhotoCaptureOutput
            {
                Result = new CameraPhotoCaptureResult
                {
                    IsSuccess = false,
                    DirectoryPath = outputDirectory,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    DeviceName = deviceName,
                    Message = $"拍照失败: {ex.Message}"
                }
            };
        }
        finally
        {
            latestWarmupBitmap?.Dispose();
            if (mediaCapture != null)
            {
                try { mediaCapture.Dispose(); } catch { }
            }
            _cameraLock.Release();
        }
    }

    /// <summary>
    /// 将原始 BGRA32 帧直接原子落盘为高质量无框 JPEG 照片（不绘制任何人脸框、关键点或水印）。
    /// </summary>
    internal static string SaveCleanPhotoJpeg(
        byte[] bgraPixels,
        int width,
        int height,
        string outputDirectory,
        DateTime? timestamp = null)
    {
        if (bgraPixels == null || width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            throw new ArgumentException("无效的图像像素数据或分辨率。");
        }

        Directory.CreateDirectory(outputDirectory);

        DateTime now = timestamp ?? DateTime.Now;
        string baseName = $"photo_{now:yyyyMMdd_HHmmss}";
        string fullPath = Path.Combine(outputDirectory, baseName + ".jpg");
        if (File.Exists(fullPath))
        {
            fullPath = Path.Combine(outputDirectory, $"{baseName}_{now:fff}.jpg");
            int suffix = 1;
            while (File.Exists(fullPath))
            {
                fullPath = Path.Combine(outputDirectory, $"{baseName}_{now:fff}_{suffix++}.jpg");
            }
        }

        string tempPath = fullPath + ".tmp";
        try
        {
            using var bitmap = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            var rect = new System.Drawing.Rectangle(0, 0, width, height);
            var bmpData = bitmap.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            try
            {
                int srcStride = width * 4;
                if (bmpData.Stride == srcStride)
                {
                    System.Runtime.InteropServices.Marshal.Copy(bgraPixels, 0, bmpData.Scan0, srcStride * height);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(bgraPixels, y * srcStride, bmpData.Scan0 + y * bmpData.Stride, srcStride);
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(bmpData);
            }

            var jpegCodec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);

            if (jpegCodec == null)
            {
                bitmap.Save(tempPath, System.Drawing.Imaging.ImageFormat.Jpeg);
            }
            else
            {
                using var encParams = new System.Drawing.Imaging.EncoderParameters(1);
                encParams.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
                bitmap.Save(tempPath, jpegCodec, encParams);
            }

            File.Move(tempPath, fullPath, overwrite: false);
            return fullPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch { }
            throw;
        }
    }

    private static BitmapSource? CreateCleanBitmapSource(byte[] bgraPixels, int width, int height)
    {
        try
        {
            var rawSource = BitmapSource.Create(
                width,
                height,
                96,
                96,
                PixelFormats.Bgra32,
                null,
                bgraPixels,
                width * 4);
            rawSource.Freeze();
            return rawSource;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 生成拍照无框预览图失败", ex);
            return null;
        }
    }

    private static void MarkWebcamEntryAsStale(string appKey, long startFileTime)
    {
        lock (_staleWebcamEntryLock)
        {
            if (_staleWebcamStartByApp.Count >= 64)
            {
                _staleWebcamStartByApp.Clear();
            }
            _staleWebcamStartByApp[appKey] = startFileTime;
        }
    }

    private static bool IsKnownStaleWebcamEntry(string appKey, long startFileTime)
    {
        lock (_staleWebcamEntryLock)
        {
            return _staleWebcamStartByApp.TryGetValue(appKey, out long cachedStart) && cachedStart == startFileTime;
        }
    }

    /// <summary>
    /// 通过 Windows 隐私能力存储 (CapabilityAccessManager\ConsentStore\webcam) 探测当前是否有“其他进程”正在使用摄像头：
    /// - 排除本进程自身路径；
    /// - 排除上次系统启动之前的残留记录；
    /// - 排除先前已被证实未出流的陈旧记录 (相同应用 + 相同 LastUsedTimeStart)；
    /// - 对桌面应用 (NonPackaged) 校验进程是否仍在运行；单条子键权限异常不影响其余项扫描。
    /// </summary>
    internal static bool IsAnotherProcessUsingWebcam(out string? activeAppKey, out long activeStartTime)
    {
        activeAppKey = null;
        activeStartTime = 0;

        const string webcamConsentSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";
        string? selfExePath = Environment.ProcessPath;
        long bootFileTimeUtc = (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64) - TimeSpan.FromMinutes(5)).ToFileTimeUtc();

        RegistryKey[] roots = [Registry.CurrentUser, Registry.LocalMachine];
        foreach (var root in roots)
        {
            try
            {
                using var webcamKey = root.OpenSubKey(webcamConsentSubKey, writable: false);
                if (webcamKey == null) continue;

                // 1. 检查 UWP / Packaged 应用（如 Windows 相机、Teams 新版等）
                foreach (string subName in webcamKey.GetSubKeyNames())
                {
                    if (string.Equals(subName, "NonPackaged", StringComparison.OrdinalIgnoreCase)) continue;

                    try
                    {
                        using var appKey = webcamKey.OpenSubKey(subName, writable: false);
                        if (appKey != null &&
                            TryGetActiveWebcamStartTime(appKey, bootFileTimeUtc, out long startTime) &&
                            !IsKnownStaleWebcamEntry(subName, startTime))
                        {
                            activeAppKey = subName;
                            activeStartTime = startTime;
                            return true;
                        }
                    }
                    catch { }
                }

                // 2. 检查传统 Win32 桌面应用（如微信、腾讯会议、Zoom、Chrome/Edge、OBS 等）
                using var nonPackagedKey = webcamKey.OpenSubKey("NonPackaged", writable: false);
                if (nonPackagedKey == null) continue;

                foreach (string subName in nonPackagedKey.GetSubKeyNames())
                {
                    try
                    {
                        string exePath = subName.Replace('#', '\\');
                        if (!string.IsNullOrEmpty(selfExePath) &&
                            (string.Equals(exePath, selfExePath, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(Path.GetFileName(exePath), Path.GetFileName(selfExePath), StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        using var appKey = nonPackagedKey.OpenSubKey(subName, writable: false);
                        if (appKey == null ||
                            !TryGetActiveWebcamStartTime(appKey, bootFileTimeUtc, out long startTime) ||
                            IsKnownStaleWebcamEntry(exePath, startTime))
                        {
                            continue;
                        }

                        string procName = Path.GetFileNameWithoutExtension(exePath);
                        if (!string.IsNullOrWhiteSpace(procName) && IsProcessCurrentlyRunning(procName))
                        {
                            activeAppKey = exePath;
                            activeStartTime = startTime;
                            return true;
                        }
                    }
                    catch { }
                }
            }
            catch
            {
                // 当前根键不可读时跳过并继续检查下一根键，绝不影响主流程
            }
        }

        return false;
    }

    private static bool TryGetActiveWebcamStartTime(RegistryKey appKey, long bootFileTimeUtc, out long startTime)
    {
        startTime = ReadFileTimeValue(appKey.GetValue("LastUsedTimeStart"));
        if (startTime <= 0 || startTime < bootFileTimeUtc) return false;

        object? stopObj = appKey.GetValue("LastUsedTimeStop");
        if (stopObj == null) return false;

        long stop = ReadFileTimeValue(stopObj);
        return stop == 0;
    }

    private static long ReadFileTimeValue(object? raw)
    {
        if (raw is long l) return l;
        if (raw is ulong ul) return unchecked((long)ul);
        if (raw is int i) return i;
        if (raw is byte[] bytes && bytes.Length >= 8) return BitConverter.ToInt64(bytes, 0);
        if (raw != null && long.TryParse(raw.ToString(), out long parsed)) return parsed;
        return -1;
    }

    private static bool IsProcessCurrentlyRunning(string processName)
    {
        Process[]? procs = null;
        try
        {
            procs = Process.GetProcessesByName(processName);
            return procs.Length > 0;
        }
        catch
        {
            return true;
        }
        finally
        {
            if (procs != null)
            {
                foreach (var p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
    }

    private static async Task<(bool Found, string DeviceId, string DeviceName)> ResolveTargetCameraDeviceAsync(
        string? preferredDeviceId,
        bool forceRefresh,
        CancellationToken token)
    {
        string normalizedQuery = preferredDeviceId ?? string.Empty;
        if (!forceRefresh)
        {
            lock (_deviceCacheLock)
            {
                if (_cachedResolvedDeviceId != null &&
                    _cachedResolvedDeviceName != null &&
                    string.Equals(_cachedPreferredDeviceQuery, normalizedQuery, StringComparison.OrdinalIgnoreCase))
                {
                    return (true, _cachedResolvedDeviceId, _cachedResolvedDeviceName);
                }
            }
        }

        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture).AsTask(token).ConfigureAwait(false);
        var enabledDevices = devices.Where(d => d.IsEnabled).ToList();
        if (enabledDevices.Count == 0)
        {
            return (false, string.Empty, string.Empty);
        }

        DeviceInformation? targetDevice = null;
        if (!string.IsNullOrWhiteSpace(preferredDeviceId))
        {
            targetDevice = enabledDevices.FirstOrDefault(d =>
                string.Equals(d.Id, preferredDeviceId, StringComparison.OrdinalIgnoreCase));
        }
        targetDevice ??= enabledDevices.FirstOrDefault(d => d.IsDefault)
                      ?? enabledDevices[0];

        string resolvedId = targetDevice.Id;
        string resolvedName = string.IsNullOrWhiteSpace(targetDevice.Name) ? "默认摄像头" : targetDevice.Name;

        lock (_deviceCacheLock)
        {
            _cachedPreferredDeviceQuery = normalizedQuery;
            _cachedResolvedDeviceId = resolvedId;
            _cachedResolvedDeviceName = resolvedName;
        }

        return (true, resolvedId, resolvedName);
    }

    private static void InvalidateDeviceCache()
    {
        lock (_deviceCacheLock)
        {
            _cachedPreferredDeviceQuery = null;
            _cachedResolvedDeviceId = null;
            _cachedResolvedDeviceName = null;
        }
        lock (_exclusiveIdleDevicesLock)
        {
            _exclusivePreferredWhenIdleDevices.Clear();
        }
    }

    private static async Task<(bool Ok, string ResolvedDeviceId, string DeviceName, bool IsSharedReadOnly, bool ProactiveSharedReadOnly, string? ActiveAppKey, long ActiveStartTime, string ErrorMessage, MediaCapture? Capture, bool HardwareMissing)>
        OpenMediaCaptureAsync(string? preferredDeviceId, bool forceExclusiveControl, CancellationToken token, bool readOnlyDetection = false)
    {
        var (found, targetDeviceId, deviceName) = await ResolveTargetCameraDeviceAsync(preferredDeviceId, forceRefresh: false, token).ConfigureAwait(false);
        if (!found)
        {
            return (false, string.Empty, string.Empty, false, false, null, 0, "未检测到任何摄像头硬件，请检查设备连接或驱动。", null, true);
        }

        // 后台巡检优先 SharedReadOnly；但若已证实当前摄像头空闲时 SharedReadOnly 无法出流且当前无已知外部占用，
        // 则直连 ExclusiveControl 省去约 900ms 空等；只要检测到外部会议/视频占用，必须始终走 SharedReadOnly 绝不抢占。
        string? activeAppKey = null;
        long activeStartTime = 0;
        bool knownExternalOccupancy = !forceExclusiveControl && IsAnotherProcessUsingWebcam(out activeAppKey, out activeStartTime);
        bool devicePrefersExclusiveWhenIdle = !knownExternalOccupancy && IsDeviceExclusivePreferredWhenIdle(targetDeviceId);
        if (!forceExclusiveControl && (knownExternalOccupancy || (readOnlyDetection && !devicePrefersExclusiveWhenIdle)))
        {
            if (knownExternalOccupancy)
            {
                AppLogger.Debug($"[SmartLock] 检测到其他进程正在使用摄像头 ({Path.GetFileName(activeAppKey)})，以 SharedReadOnly 只读共享模式接入");
            }
            var sharedCapture = new MediaCapture();
            try
            {
                var sharedSettings = new MediaCaptureInitializationSettings
                {
                    VideoDeviceId = targetDeviceId,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    MemoryPreference = MediaCaptureMemoryPreference.Auto,
                    SharingMode = MediaCaptureSharingMode.SharedReadOnly
                };
                await sharedCapture.InitializeAsync(sharedSettings).AsTask(token).ConfigureAwait(false);
                return (true, targetDeviceId, deviceName, true, knownExternalOccupancy, activeAppKey, activeStartTime, string.Empty, sharedCapture, false);
            }
            catch (OperationCanceledException)
            {
                sharedCapture.Dispose();
                throw;
            }
            catch
            {
                // 若主动 SharedReadOnly 初始化失败（例如对方是残留状态未实际开启流），记录陈旧时间戳并无缝回退 ExclusiveControl
                sharedCapture.Dispose();
                if (!string.IsNullOrEmpty(activeAppKey) && activeStartTime > 0)
                {
                    MarkWebcamEntryAsStale(activeAppKey, activeStartTime);
                }
            }
        }

        // 2. 录入、空闲独占快路径或共享初始化失败时使用 ExclusiveControl（若缓存设备 ID 因热插拔失效，自动刷新一次设备列表重试）
        for (int devAttempt = 0; devAttempt < 2; devAttempt++)
        {
            var mediaCapture = new MediaCapture();
            try
            {
                var initSettings = new MediaCaptureInitializationSettings
                {
                    VideoDeviceId = targetDeviceId,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                    SharingMode = MediaCaptureSharingMode.ExclusiveControl
                };
                await mediaCapture.InitializeAsync(initSettings).AsTask(token).ConfigureAwait(false);
                return (true, targetDeviceId, deviceName, false, false, null, 0, string.Empty, mediaCapture, false);
            }
            catch (OperationCanceledException)
            {
                mediaCapture.Dispose();
                throw;
            }
            catch (UnauthorizedAccessException)
            {
                mediaCapture.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                mediaCapture.Dispose();
                if (IsLikelySharingConflictException(ex))
                {
                    UnmarkDeviceExclusivePreferredWhenIdle(targetDeviceId);
                }
                else if (devAttempt == 0)
                {
                    InvalidateDeviceCache();
                    var refreshed = await ResolveTargetCameraDeviceAsync(preferredDeviceId, forceRefresh: true, token).ConfigureAwait(false);
                    if (!refreshed.Found)
                    {
                        return (false, string.Empty, string.Empty, false, false, null, 0, "未检测到任何摄像头硬件（设备可能已拔出或禁用）。", null, true);
                    }
                    if (!string.Equals(refreshed.DeviceId, targetDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        targetDeviceId = refreshed.DeviceId;
                        deviceName = refreshed.DeviceName;
                        continue;
                    }
                }

                if (forceExclusiveControl)
                {
                    throw;
                }
                break;
            }
        }

        // 3. 并发竞态兜底：若刚在毫秒间被其他应用抢先占用，降级为 SharedReadOnly 只读共享模式
        var fallbackCapture = new MediaCapture();
        try
        {
            var sharedSettings = new MediaCaptureInitializationSettings
            {
                VideoDeviceId = targetDeviceId,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Auto,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly
            };
            await fallbackCapture.InitializeAsync(sharedSettings).AsTask(token).ConfigureAwait(false);
            return (true, targetDeviceId, deviceName, true, false, null, 0, string.Empty, fallbackCapture, false);
        }
        catch
        {
            fallbackCapture.Dispose();
            throw;
        }
    }

    private static SoftwareBitmap EnsureBgraPremultipliedCopy(SoftwareBitmap rawBitmap)
    {
        return (rawBitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8 &&
                rawBitmap.BitmapAlphaMode == BitmapAlphaMode.Premultiplied)
            ? SoftwareBitmap.Copy(rawBitmap)
            : SoftwareBitmap.Convert(rawBitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
    }

    private static byte[] ExtractBgra32Pixels(SoftwareBitmap rawBitmap)
    {
        if (rawBitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8 &&
            rawBitmap.BitmapAlphaMode == BitmapAlphaMode.Premultiplied)
        {
            byte[] direct = new byte[rawBitmap.PixelWidth * rawBitmap.PixelHeight * 4];
            rawBitmap.CopyToBuffer(direct.AsBuffer());
            return direct;
        }

        using var converted = SoftwareBitmap.Convert(rawBitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        byte[] buffer = new byte[converted.PixelWidth * converted.PixelHeight * 4];
        converted.CopyToBuffer(buffer.AsBuffer());
        return buffer;
    }

    /// <summary>
    /// 按人脸相对画面宽度占比区分“电脑前在岗人脸”与“远景路人/背景人脸”。
    /// </summary>
    private static bool ClassifyFaces(
        IList<DetectedFace>? faces,
        int imageWidth,
        List<FaceBoxRect> nearBoxes,
        List<FaceBoxRect> farBoxes)
    {
        nearBoxes.Clear();
        farBoxes.Clear();

        if (faces == null || faces.Count == 0 || imageWidth <= 0)
        {
            return false;
        }

        double minNearWidthPx = Math.Max(36.0, imageWidth * MinNearFaceWidthRatio);

        foreach (var f in faces)
        {
            var rect = new FaceBoxRect(
                (int)f.FaceBox.X,
                (int)f.FaceBox.Y,
                (int)f.FaceBox.Width,
                (int)f.FaceBox.Height);

            if (f.FaceBox.Width >= minNearWidthPx)
            {
                nearBoxes.Add(rect);
            }
            else
            {
                farBoxes.Add(rect);
            }
        }

        return nearBoxes.Count > 0;
    }

    private static bool IsCpuFriendlySubtype(string? subtype) =>
        subtype == MediaEncodingSubtypes.Nv12 ||
        subtype == MediaEncodingSubtypes.Yuy2 ||
        subtype == MediaEncodingSubtypes.Bgra8;

    private static bool IsLikelySharingConflictException(Exception ex)
    {
        // 0x80070020: ERROR_SHARING_VIOLATION
        // 0xC00D3E86: MF_E_VIDEO_RECORDING_DEVICE_PREEMPTED
        return ex.HResult is unchecked((int)0x80070020) or unchecked((int)0xC00D3E86);
    }

    private static MediaFrameFormat? SelectPreferredFormat(IReadOnlyList<MediaFrameFormat> formats)
    {
        if (formats == null || formats.Count == 0) return null;

        static double GetFps(MediaFrameFormat f) =>
            f.FrameRate.Denominator > 0 ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0;

        static int GetSubtypePriority(string subtype) =>
            subtype == MediaEncodingSubtypes.Nv12 ? 0 :
            subtype == MediaEncodingSubtypes.Yuy2 ? 1 :
            subtype == MediaEncodingSubtypes.Bgra8 ? 2 : 10;

        var hdOrVga = formats
            .Where(f => f.VideoFormat != null && f.VideoFormat.Width >= 640 && f.VideoFormat.Width <= 1280)
            .OrderBy(f => GetSubtypePriority(f.Subtype))
            .ThenByDescending(f => GetFps(f) >= 24 ? 2 : (GetFps(f) >= 15 ? 1 : 0))
            .ThenBy(f => Math.Abs((int)f.VideoFormat.Width - 1280))
            .FirstOrDefault();
        if (hdOrVga != null) return hdOrVga;

        return formats
            .Where(f => f.VideoFormat != null && f.VideoFormat.Width >= 320)
            .OrderBy(f => GetSubtypePriority(f.Subtype))
            .ThenByDescending(f => GetFps(f) >= 24 ? 2 : (GetFps(f) >= 15 ? 1 : 0))
            .ThenBy(f => Math.Abs((int)f.VideoFormat.Width - 960))
            .FirstOrDefault();
    }

    /// <summary>
    /// 为手动拍照优选高清视频流格式（最高支持 1920x1080，兼容 USB 2.0 摄像头常见的 MJPG 1080p 与 NV12/YUY2/BGRA8）。
    /// </summary>
    private static MediaFrameFormat? SelectPreferredPhotoFormat(IReadOnlyList<MediaFrameFormat> formats)
    {
        if (formats == null || formats.Count == 0) return null;

        static double GetFps(MediaFrameFormat f) =>
            f.FrameRate.Denominator > 0 ? (double)f.FrameRate.Numerator / f.FrameRate.Denominator : 0;

        static bool IsPhotoFriendlySubtype(string? subtype) =>
            IsCpuFriendlySubtype(subtype) ||
            string.Equals(subtype, MediaEncodingSubtypes.Mjpg, StringComparison.OrdinalIgnoreCase);

        static int GetPhotoSubtypePriority(string? subtype) =>
            subtype == MediaEncodingSubtypes.Nv12 ? 0 :
            subtype == MediaEncodingSubtypes.Yuy2 ? 1 :
            subtype == MediaEncodingSubtypes.Bgra8 ? 2 :
            string.Equals(subtype, MediaEncodingSubtypes.Mjpg, StringComparison.OrdinalIgnoreCase) ? 3 : 10;

        var fullHdOrHd = formats
            .Where(f => f.VideoFormat != null &&
                        IsPhotoFriendlySubtype(f.Subtype) &&
                        f.VideoFormat.Width >= 1280 &&
                        f.VideoFormat.Width <= 1920 &&
                        GetFps(f) >= 10)
            .OrderByDescending(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
            .ThenBy(f => GetPhotoSubtypePriority(f.Subtype))
            .ThenByDescending(GetFps)
            .FirstOrDefault();
        if (fullHdOrHd != null) return fullHdOrHd;

        var mediumOrHigher = formats
            .Where(f => f.VideoFormat != null &&
                        IsPhotoFriendlySubtype(f.Subtype) &&
                        f.VideoFormat.Width >= 640 &&
                        f.VideoFormat.Width <= 1920)
            .OrderByDescending(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
            .ThenBy(f => GetPhotoSubtypePriority(f.Subtype))
            .ThenByDescending(GetFps)
            .FirstOrDefault();
        if (mediumOrHigher != null) return mediumOrHigher;

        return SelectPreferredFormat(formats);
    }

    private static void AnalyzeBgraBrightness(byte[] bgraPixels, int width, int height, out int avgLuminance, out int luminanceSpread)
    {
        AnalyzeBgraFrameMetrics(bgraPixels, width, height, out avgLuminance, out luminanceSpread, out _);
    }

    internal static void AnalyzeBgraFrameMetrics(
        byte[] bgraPixels,
        int width,
        int height,
        out int avgLuminance,
        out int luminanceSpread,
        out ulong pixelFingerprint)
    {
        avgLuminance = -1;
        luminanceSpread = -1;
        pixelFingerprint = 0;
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4) return;

        const ulong fnvOffsetBasis = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        ulong hash = fnvOffsetBasis;

        long sum = 0;
        int count = 0;
        int minVal = 255;
        int maxVal = 0;
        int stepX = Math.Max(1, width / 16);
        int stepY = Math.Max(1, height / 16);
        int stride = width * 4;

        for (int y = stepY / 2; y < height; y += stepY)
        {
            int rowOff = y * stride;
            for (int x = stepX / 2; x < width; x += stepX)
            {
                int idx = rowOff + x * 4;
                byte b = bgraPixels[idx];
                byte g = bgraPixels[idx + 1];
                byte r = bgraPixels[idx + 2];
                int yVal = (r * 77 + g * 150 + b * 29) >> 8;
                sum += yVal;
                if (yVal < minVal) minVal = yVal;
                if (yVal > maxVal) maxVal = yVal;
                count++;

                hash ^= b; hash *= fnvPrime;
                hash ^= g; hash *= fnvPrime;
                hash ^= r; hash *= fnvPrime;
            }
        }

        if (count > 0)
        {
            avgLuminance = (int)(sum / count);
            luminanceSpread = maxVal - minVal;
            pixelFingerprint = hash;
        }
    }

    private static void AnalyzeFrameBrightness(SoftwareBitmap bitmap, out int avgLuminance, out int luminanceSpread)
    {
        avgLuminance = -1;
        luminanceSpread = -1;

        try
        {
            int width = bitmap.PixelWidth;
            int height = bitmap.PixelHeight;
            if (width <= 0 || height <= 0) return;

            if (bitmap.BitmapPixelFormat == BitmapPixelFormat.Gray8 || bitmap.BitmapPixelFormat == BitmapPixelFormat.Nv12)
            {
                int bufferSize = bitmap.BitmapPixelFormat == BitmapPixelFormat.Nv12
                    ? (width * height * 3 / 2)
                    : (width * height);
                byte[] buffer = new byte[bufferSize];
                bitmap.CopyToBuffer(buffer.AsBuffer());
                long sum = 0;
                int count = 0;
                int minVal = 255;
                int maxVal = 0;
                int stepX = Math.Max(1, width / 16);
                int stepY = Math.Max(1, height / 16);
                for (int y = stepY / 2; y < height; y += stepY)
                {
                    int rowOffset = y * width;
                    for (int x = stepX / 2; x < width; x += stepX)
                    {
                        int v = buffer[rowOffset + x];
                        sum += v;
                        if (v < minVal) minVal = v;
                        if (v > maxVal) maxVal = v;
                        count++;
                    }
                }
                if (count > 0)
                {
                    avgLuminance = (int)(sum / count);
                    luminanceSpread = maxVal - minVal;
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// 将原始 BGRA32 像素数据转换为带人脸标注框、5 点关键点及身份标签的 WPF BitmapSource：
    /// 绿框 = 主人 / 在岗人脸，红框 = 非主人陌生人，虚线橙框 = 已忽略远景背景人脸
    /// </summary>
    private static BitmapSource? CreateAnnotatedBitmapSource(
        byte[] bgraPixels,
        int width,
        int height,
        IReadOnlyList<FaceBoxRect> nearFaceBoxes,
        IReadOnlyList<FaceBoxRect> farFaceBoxes,
        IReadOnlyList<VerifiedFaceInfo> verifiedFaces,
        bool isEnrollmentPreview)
    {
        try
        {
            var rawSource = BitmapSource.Create(
                width,
                height,
                96,
                96,
                PixelFormats.Bgra32,
                null,
                bgraPixels,
                width * 4);
            rawSource.Freeze();

            if (nearFaceBoxes.Count == 0 && farFaceBoxes.Count == 0 && verifiedFaces.Count == 0)
            {
                return rawSource;
            }

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(rawSource, new Rect(0, 0, width, height));

                double penThickness = Math.Max(3.0, width / 200.0);

                if (farFaceBoxes.Count > 0)
                {
                    var farPen = new System.Windows.Media.Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11)), Math.Max(2.0, penThickness * 0.75))
                    {
                        DashStyle = DashStyles.Dash
                    };
                    farPen.Freeze();
                    var farFill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(24, 245, 158, 11));
                    farFill.Freeze();

                    foreach (var box in farFaceBoxes)
                    {
                        dc.DrawRoundedRectangle(farFill, farPen, new Rect(box.X, box.Y, box.Width, box.Height), 4, 4);
                    }
                }

                if (verifiedFaces.Count > 0)
                {
                    var ownerPen = new System.Windows.Media.Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94)), penThickness);
                    ownerPen.Freeze();
                    var ownerFill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(30, 34, 197, 94));
                    ownerFill.Freeze();
                    var ownerBadgeBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(225, 21, 128, 61));
                    ownerBadgeBg.Freeze();

                    var strangerPen = new System.Windows.Media.Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68)), penThickness);
                    strangerPen.Freeze();
                    var strangerFill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(36, 239, 68, 68));
                    strangerFill.Freeze();
                    var strangerBadgeBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(225, 185, 28, 28));
                    strangerBadgeBg.Freeze();

                    var kpOwnerBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
                    kpOwnerBrush.Freeze();
                    var kpStrangerBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(251, 146, 60));
                    kpStrangerBrush.Freeze();

                    var typeface = new Typeface(new System.Windows.Media.FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                    double fontSize = Math.Max(14.0, width / 42.0);
                    double kpRadius = Math.Max(3.0, width / 260.0);

                    foreach (var face in verifiedFaces)
                    {
                        bool treatAsGreen = isEnrollmentPreview || face.IsOwner || face.Similarity < 0;
                        var rect = new Rect(face.Box.X, face.Box.Y, face.Box.Width, face.Box.Height);
                        dc.DrawRoundedRectangle(
                            treatAsGreen ? ownerFill : strangerFill,
                            treatAsGreen ? ownerPen : strangerPen,
                            rect,
                            6,
                            6);

                        foreach (var kp in face.Landmarks)
                        {
                            dc.DrawEllipse(treatAsGreen ? kpOwnerBrush : kpStrangerBrush, null, new System.Windows.Point(kp.X, kp.Y), kpRadius, kpRadius);
                        }

                        string labelText = isEnrollmentPreview
                            ? $"主人样本 (检出 {face.DetectionScore:P0})"
                            : (face.Similarity >= 0
                                ? (face.IsOwner ? $"主人 · 相似度 {face.Similarity:F2}" : $"非主人 · 相似度 {face.Similarity:F2}")
                                : $"在岗人脸 (检出 {face.DetectionScore:P0})");

                        var ft = new FormattedText(
                            labelText,
                            CultureInfo.CurrentUICulture,
                            System.Windows.FlowDirection.LeftToRight,
                            typeface,
                            fontSize,
                            System.Windows.Media.Brushes.White,
                            1.0);

                        double padX = 8;
                        double padY = 3;
                        double tagW = ft.Width + padX * 2;
                        double tagH = ft.Height + padY * 2;
                        double tagX = Math.Clamp(rect.X, 4, Math.Max(4, width - tagW - 4));
                        double tagY = rect.Y - tagH - 4 >= 4 ? rect.Y - tagH - 4 : Math.Min(rect.Bottom + 4, Math.Max(4, height - tagH - 4));

                        dc.DrawRoundedRectangle(treatAsGreen ? ownerBadgeBg : strangerBadgeBg, null, new Rect(tagX, tagY, tagW, tagH), 4, 4);
                        dc.DrawText(ft, new System.Windows.Point(tagX + padX, tagY + padY));
                    }
                }
                else if (nearFaceBoxes.Count > 0)
                {
                    var boxPen = new System.Windows.Media.Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94)), penThickness);
                    boxPen.Freeze();
                    var fillBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(36, 34, 197, 94));
                    fillBrush.Freeze();

                    foreach (var box in nearFaceBoxes)
                    {
                        dc.DrawRoundedRectangle(fillBrush, boxPen, new Rect(box.X, box.Y, box.Width, box.Height), 6, 6);
                    }
                }
            }

            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[SmartLock] 生成测试预览标注图失败", ex);
            return null;
        }
    }
}
