using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 2D 浮点像素坐标点（用于人脸 5 点关键点：左眼、右眼、鼻尖、左嘴角、右嘴角）
/// </summary>
public readonly record struct FaceLandmarkPoint(float X, float Y);

/// <summary>
/// YuNet 检出的人脸框、置信度、5 点关键点及 1:1 认主核验结果
/// </summary>
public sealed class VerifiedFaceInfo
{
    public FaceBoxRect Box { get; init; }
    public float DetectionScore { get; init; }
    public FaceLandmarkPoint[] Landmarks { get; init; } = [];
    public bool IsNearFace { get; init; }
    public bool IsOwner { get; init; }
    public double Similarity { get; init; }
    public string MatchedSampleLabel { get; init; } = string.Empty;
}

/// <summary>
/// 单帧本地 ONNX 人脸检测 + 5 点对齐 + 1:1 认主综合分析结果
/// </summary>
public sealed class FrameOwnerVerificationResult
{
    public bool IsModelReady { get; init; }
    public bool HasEnrolledOwner { get; init; }
    public IReadOnlyList<VerifiedFaceInfo> NearFaces { get; init; } = [];
    public IReadOnlyList<VerifiedFaceInfo> FarFaces { get; init; } = [];
    public bool HasNearFace => NearFaces.Count > 0;
    public bool IsOwnerMatched { get; init; }
    public bool IsStrangerDetected => HasEnrolledOwner && HasNearFace && !IsOwnerMatched;
    public double BestSimilarity { get; init; } = -1.0;
    public string MatchedSampleLabel { get; init; } = string.Empty;
    public long InferenceMilliseconds { get; init; }
}

/// <summary>
/// 主人人脸特征样本元数据（仅用于 UI 展示，不包含任何图像，特征向量仅存内存中或 DPAPI 密文文件）
/// </summary>
public sealed class OwnerFaceSampleSummary
{
    public string Id { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public DateTime EnrolledAt { get; init; }
}

/// <summary>
/// 基于 Microsoft.ML.OnnxRuntime 的纯本地超轻量 1:1 主人人脸识别服务：
/// - 检测与 5 点关键点：OpenCV Zoo YuNet (face_detection_yunet_2023mar.onnx, ~227 KB, CPU ~6-10ms)
/// - 特征提取与比对：InsightFace MobileFaceNet ArcFace (w600k_mbf.onnx, ~13.6 MB, 512 维向量, CPU ~12-20ms)
/// - 隐私安全：绝不保存任何照片原图，仅使用 Windows DPAPI (CurrentUser) 加密保存 512 维浮点特征向量。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class FaceOwnerRecognitionService
{
    private const string YuNetFileName = "face_detection_yunet_2023mar.onnx";
    private const string ArcFaceFileName = "w600k_mbf.onnx";
    private const string ExpectedModelTag = "w600k_mbf_v1";

    private const int YuNetInputSize = 640;
    private const int ArcFaceInputSize = 112;
    private const float DefaultDetectionThreshold = 0.65f;
    private const float DefaultNmsThreshold = 0.30f;

    public const int MaxEnrolledSamples = 10;

    /// <summary>
    /// 标准 ArcFace 112x112 5 点对齐参考模板坐标（对应 YuNet 输出顺序：图左眼、图右眼、鼻尖、图左嘴角、图右嘴角）
    /// </summary>
    private static readonly (float X, float Y)[] ArcFaceRefPoints =
    [
        (38.2946f, 51.6963f),
        (73.5318f, 51.5014f),
        (56.0252f, 71.7366f),
        (41.5493f, 92.3655f),
        (70.7299f, 92.2041f)
    ];

    private static readonly byte[] ProfileEntropy = Encoding.UTF8.GetBytes("RestoreDesktopIcons.SmartLock.OwnerProfile.v1");

    private static readonly string ProfileFilePath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "owner_face_profile.dat");

    private static readonly JsonSerializerOptions ProfileJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private static readonly object SessionLock = new();
    private static readonly ReaderWriterLockSlim SessionRwLock = new();
    private static readonly object ProfileLock = new();

    private static volatile InferenceSession? _yunetSession;
    private static volatile InferenceSession? _arcfaceSession;
    private static string _yunetInputName = "input";
    private static string _arcfaceInputName = "input.1";
    private static bool _isShutdown;
    private static int _warmupQueued;

    // 路径探测缓存：避免 250ms UI 定时器高频触发磁盘 File.Exists / FileInfo 同步 IO
    private static readonly object ModelPathCacheLock = new();
    private static string? _cachedYuNetPath;
    private static string? _cachedArcFacePath;
    private static DateTime _lastMissingModelProbeUtc = DateTime.MinValue;

    public const double MinSimilarityForAdditionalSample = 0.30;

    private static bool _profileLoaded;
    private static readonly List<OwnerFaceSampleRecord> _ownerSamples = [];

    private sealed class OwnerFaceSampleRecord
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public DateTime EnrolledAt { get; set; }
        public float[] Embedding { get; set; } = [];
    }

    private sealed class OwnerProfileEnvelope
    {
        public int Version { get; set; } = 1;
        public string ModelTag { get; set; } = ExpectedModelTag;
        public List<OwnerFaceSampleRecord> Samples { get; set; } = [];
    }

    private readonly record struct RawDetection(
        float X,
        float Y,
        float Width,
        float Height,
        float Score,
        FaceLandmarkPoint[] Landmarks);

    /// <summary>
    /// 当前是否已检测到完整的本地 ONNX 认主模型文件（带路径缓存，避免 250ms UI 定时器高频触发磁盘 IO）
    /// </summary>
    public static bool IsModelAvailable => GetCachedModelPaths().Available;

    /// <summary>
    /// 已录入的主人人脸特征样本数量
    /// </summary>
    public static int EnrolledSampleCount
    {
        get
        {
            EnsureProfileLoaded();
            lock (ProfileLock)
            {
                return _ownerSamples.Count;
            }
        }
    }

    /// <summary>
    /// 获取模型状态可读描述
    /// </summary>
    public static string GetModelStatusSummary()
    {
        string? yunet = ResolveModelPath(YuNetFileName);
        string? arcface = ResolveModelPath(ArcFaceFileName);
        if (yunet != null && arcface != null)
        {
            return "本地 ONNX 模型就绪 (YuNet + MobileFaceNet)";
        }

        var missing = new List<string>();
        if (yunet == null) missing.Add(YuNetFileName);
        if (arcface == null) missing.Add(ArcFaceFileName);
        return $"缺少模型文件: {string.Join(", ", missing)}";
    }

    /// <summary>
    /// 获取已录入的主人样本摘要列表（不含特征值）
    /// </summary>
    public static IReadOnlyList<OwnerFaceSampleSummary> GetEnrolledSamples()
    {
        EnsureProfileLoaded();
        lock (ProfileLock)
        {
            return _ownerSamples
                .Select(s => new OwnerFaceSampleSummary
                {
                    Id = s.Id,
                    Label = s.Label,
                    EnrolledAt = s.EnrolledAt
                })
                .ToList();
        }
    }

    /// <summary>
    /// 添加一个已 L2 归一化的主人人脸 512 维特征样本并 DPAPI 加密持久化。
    /// 若已有主人样本且新样本与已有样本差异过大（最高相似度 &lt; 0.30），将拒绝追加以防止误录他人或被他人污染样本库。
    /// </summary>
    public static (bool Added, int TotalCount, double MaxSimilarityWithExisting, string RejectReason) AddOwnerSample(
        float[] embedding,
        string? label = null)
    {
        if (embedding == null || embedding.Length == 0)
        {
            return (false, EnrolledSampleCount, -1.0, "人脸特征向量无效。");
        }

        float[] normalized = NormalizeL2(embedding);
        EnsureProfileLoaded();

        lock (ProfileLock)
        {
            double maxSim = -1.0;
            foreach (var existing in _ownerSamples)
            {
                if (existing.Embedding.Length == normalized.Length)
                {
                    double sim = ComputeCosineSimilarity(existing.Embedding, normalized);
                    if (sim > maxSim) maxSim = sim;
                }
            }

            if (_ownerSamples.Count > 0 && maxSim < MinSimilarityForAdditionalSample)
            {
                string reason = $"新采集人脸与已录入原主人差异过大（相似度仅 {maxSim:F2} < {MinSimilarityForAdditionalSample:F2}），已拒绝追加！若需更换主人请先点击【清空】原有样本。";
                AppLogger.Warn($"[SmartLock-ONNX] {reason}");
                return (false, _ownerSamples.Count, maxSim, reason);
            }

            if (_ownerSamples.Count >= MaxEnrolledSamples)
            {
                // 超过上限时淘汰最早的 1 条样本，保持样本库常新
                _ownerSamples.RemoveAt(0);
            }

            int nextIndex = _ownerSamples.Count + 1;
            string effectiveLabel = string.IsNullOrWhiteSpace(label)
                ? $"样本 #{nextIndex}"
                : label.Trim();

            _ownerSamples.Add(new OwnerFaceSampleRecord
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Label = effectiveLabel,
                EnrolledAt = DateTime.Now,
                Embedding = normalized
            });

            SaveProfileToDiskLocked();
            AppLogger.Info($"[SmartLock-ONNX] 已录入主人人脸特征样本「{effectiveLabel}」，当前共 {_ownerSamples.Count} 个样本");
            return (true, _ownerSamples.Count, maxSim, string.Empty);
        }
    }

    /// <summary>
    /// 按样本 ID 删除单条主人人脸特征样本，并立即更新（或在清空时删除）本地 DPAPI 密文文件
    /// </summary>
    public static bool RemoveOwnerSample(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        EnsureProfileLoaded();
        lock (ProfileLock)
        {
            int idx = _ownerSamples.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;

            var removed = _ownerSamples[idx];
            _ownerSamples.RemoveAt(idx);

            if (_ownerSamples.Count == 0)
            {
                try
                {
                    if (File.Exists(ProfileFilePath))
                    {
                        File.Delete(ProfileFilePath);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("[SmartLock-ONNX] 删除空的主人人脸特征文件失败", ex);
                }
            }
            else
            {
                SaveProfileToDiskLocked();
            }

            AppLogger.Info($"[SmartLock-ONNX] 已删除单条主人人脸样本「{removed.Label}」(Id={removed.Id})，剩余 {_ownerSamples.Count} 个样本");
            return true;
        }
    }

    /// <summary>
    /// 清空全部已录入的主人人脸特征样本并删除本地密文文件
    /// </summary>
    public static void ClearOwnerProfile()
    {
        EnsureProfileLoaded();
        lock (ProfileLock)
        {
            _ownerSamples.Clear();
            try
            {
                if (File.Exists(ProfileFilePath))
                {
                    File.Delete(ProfileFilePath);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[SmartLock-ONNX] 删除主人人脸特征文件失败", ex);
            }
        }
        AppLogger.Info("[SmartLock-ONNX] 已清空全部主人人脸样本");
    }

    /// <summary>
    /// 在后台线程池异步预热加载 YuNet 与 MobileFaceNet ONNX 模型（消除程序启动后首次摄像头验主的 ~600ms 模型加载抖动）
    /// </summary>
    public static void WarmupSessionsInBackground()
    {
        if (_isShutdown || (_yunetSession != null && _arcfaceSession != null))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _warmupQueued, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (!_isShutdown)
                {
                    EnsureSessionsLoaded();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"[SmartLock-ONNX] 后台预热 ONNX 会话异常: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _warmupQueued, 0);
            }
        });
    }

    /// <summary>
    /// 释放 ONNX Runtime 推理会话（应用退出时调用，通过写锁等待进行中的推理安全返回，杜绝原生内存并发释放崩溃）
    /// </summary>
    public static void Shutdown()
    {
        SessionRwLock.EnterWriteLock();
        try
        {
            lock (SessionLock)
            {
                _isShutdown = true;
                try { _yunetSession?.Dispose(); } catch { }
                try { _arcfaceSession?.Dispose(); } catch { }
                _yunetSession = null;
                _arcfaceSession = null;
            }
        }
        finally
        {
            SessionRwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// 对单帧 BGRA32 图像执行：YuNet 人脸与 5 点检测 -> 近/远景过滤 -> 5 点仿射对齐 -> MobileFaceNet 特征提取 -> 主人 1:1 余弦比对
    /// </summary>
    public static FrameOwnerVerificationResult VerifyFrame(
        byte[] bgraPixels,
        int width,
        int height,
        double minNearFaceWidthRatio,
        double ownerThreshold)
    {
        EnsureProfileLoaded();

        if (!EnsureSessionsLoaded())
        {
            return new FrameOwnerVerificationResult
            {
                IsModelReady = false,
                HasEnrolledOwner = EnrolledSampleCount > 0
            };
        }

        List<OwnerFaceSampleRecord> ownerSnapshot;
        lock (ProfileLock)
        {
            ownerSnapshot = _ownerSamples.ToList();
        }

        bool hasOwner = ownerSnapshot.Count > 0;
        var sw = Stopwatch.StartNew();

        var detections = DetectFacesCore(bgraPixels, width, height, DefaultDetectionThreshold, DefaultNmsThreshold);
        double minNearWidthPx = Math.Max(36.0, width * minNearFaceWidthRatio);

        var nearFaces = new List<VerifiedFaceInfo>();
        var farFaces = new List<VerifiedFaceInfo>();

        bool anyOwnerMatched = false;
        double overallBestSimilarity = -1.0;
        string overallMatchedLabel = string.Empty;

        foreach (var det in detections)
        {
            var box = new FaceBoxRect(
                Math.Clamp((int)MathF.Round(det.X), 0, Math.Max(0, width - 1)),
                Math.Clamp((int)MathF.Round(det.Y), 0, Math.Max(0, height - 1)),
                Math.Clamp((int)MathF.Round(det.Width), 1, width),
                Math.Clamp((int)MathF.Round(det.Height), 1, height));

            bool isNear = det.Width >= minNearWidthPx;
            if (!isNear)
            {
                farFaces.Add(new VerifiedFaceInfo
                {
                    Box = box,
                    DetectionScore = det.Score,
                    Landmarks = det.Landmarks,
                    IsNearFace = false,
                    IsOwner = false,
                    Similarity = -1.0
                });
                continue;
            }

            bool faceIsOwner = false;
            double faceBestSim = -1.0;
            string faceMatchedLabel = string.Empty;

            if (hasOwner && det.Landmarks.Length == 5)
            {
                float[]? emb = ExtractEmbeddingCore(bgraPixels, width, height, det.Landmarks);
                if (emb != null)
                {
                    foreach (var sample in ownerSnapshot)
                    {
                        if (sample.Embedding.Length != emb.Length) continue;
                        double sim = ComputeCosineSimilarity(emb, sample.Embedding);
                        if (sim > faceBestSim)
                        {
                            faceBestSim = sim;
                            faceMatchedLabel = sample.Label;
                        }
                    }

                    faceIsOwner = faceBestSim >= ownerThreshold;
                    if (faceBestSim > overallBestSimilarity)
                    {
                        overallBestSimilarity = faceBestSim;
                        overallMatchedLabel = faceMatchedLabel;
                    }
                    if (faceIsOwner)
                    {
                        anyOwnerMatched = true;
                    }
                }
            }

            nearFaces.Add(new VerifiedFaceInfo
            {
                Box = box,
                DetectionScore = det.Score,
                Landmarks = det.Landmarks,
                IsNearFace = true,
                IsOwner = faceIsOwner,
                Similarity = faceBestSim,
                MatchedSampleLabel = faceMatchedLabel
            });
        }

        sw.Stop();

        return new FrameOwnerVerificationResult
        {
            IsModelReady = true,
            HasEnrolledOwner = hasOwner,
            NearFaces = nearFaces,
            FarFaces = farFaces,
            IsOwnerMatched = anyOwnerMatched,
            BestSimilarity = overallBestSimilarity,
            MatchedSampleLabel = overallMatchedLabel,
            InferenceMilliseconds = sw.ElapsedMilliseconds
        };
    }

    /// <summary>
    /// 从单帧 BGRA32 图像中检测人脸并提取用于录入的 512 维主人特征向量（要求画面中有且仅有 1 张近距离清晰人脸）
    /// </summary>
    public static (bool Success, string Message, float[]? Embedding, VerifiedFaceInfo? PrimaryFace, IReadOnlyList<VerifiedFaceInfo> AllNearFaces, IReadOnlyList<VerifiedFaceInfo> FarFaces, long ElapsedMs)
        ExtractEnrollmentCandidate(
            byte[] bgraPixels,
            int width,
            int height,
            double minNearFaceWidthRatio)
    {
        if (!EnsureSessionsLoaded())
        {
            return (false, GetModelStatusSummary(), null, null, [], [], 0);
        }

        var sw = Stopwatch.StartNew();
        var detections = DetectFacesCore(bgraPixels, width, height, scoreThreshold: 0.72f, nmsThreshold: DefaultNmsThreshold);
        double minNearWidthPx = Math.Max(48.0, width * Math.Max(minNearFaceWidthRatio, 0.08));

        var nearFaces = new List<VerifiedFaceInfo>();
        var farFaces = new List<VerifiedFaceInfo>();

        foreach (var det in detections)
        {
            var box = new FaceBoxRect(
                Math.Clamp((int)MathF.Round(det.X), 0, Math.Max(0, width - 1)),
                Math.Clamp((int)MathF.Round(det.Y), 0, Math.Max(0, height - 1)),
                Math.Clamp((int)MathF.Round(det.Width), 1, width),
                Math.Clamp((int)MathF.Round(det.Height), 1, height));

            var info = new VerifiedFaceInfo
            {
                Box = box,
                DetectionScore = det.Score,
                Landmarks = det.Landmarks,
                IsNearFace = det.Width >= minNearWidthPx,
                IsOwner = true,
                Similarity = 1.0
            };

            if (info.IsNearFace)
                nearFaces.Add(info);
            else
                farFaces.Add(info);
        }

        if (nearFaces.Count == 0)
        {
            sw.Stop();
            return (false, "未检测到清晰的近距离正脸，请面向摄像头并保持正常坐姿距离。", null, null, nearFaces, farFaces, sw.ElapsedMilliseconds);
        }

        if (nearFaces.Count > 1)
        {
            sw.Stop();
            return (false, $"检测到 {nearFaces.Count} 张近距离人脸，请确保录入时镜头前只有您本人。", null, null, nearFaces, farFaces, sw.ElapsedMilliseconds);
        }

        var primary = nearFaces[0];
        if (primary.Landmarks.Length != 5)
        {
            sw.Stop();
            return (false, "人脸关键点定位不完整，请正对摄像头后重试。", null, primary, nearFaces, farFaces, sw.ElapsedMilliseconds);
        }

        float[]? embedding = ExtractEmbeddingCore(bgraPixels, width, height, primary.Landmarks);
        sw.Stop();

        if (embedding == null)
        {
            return (false, "人脸特征提取失败，请调整角度与光线后重试。", null, primary, nearFaces, farFaces, sw.ElapsedMilliseconds);
        }

        return (true, $"成功提取人脸 512 维特征 (置信度 {primary.DetectionScore:P0}，推理 {sw.ElapsedMilliseconds}ms)", embedding, primary, nearFaces, farFaces, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// 计算两个已 L2 归一化特征向量的余弦相似度 [-1, 1]
    /// </summary>
    public static double ComputeCosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length == 0 || a.Length != b.Length) return -1.0;

        double dot = 0.0;
        double normA = 0.0;
        double normB = 0.0;
        for (int i = 0; i < a.Length; i++)
        {
            double va = a[i];
            double vb = b[i];
            dot += va * vb;
            normA += va * va;
            normB += vb * vb;
        }

        double denom = Math.Sqrt(normA) * Math.Sqrt(normB);
        if (denom <= 1e-12) return -1.0;
        return Math.Clamp(dot / denom, -1.0, 1.0);
    }

    private static (bool Available, string? YuNetPath, string? ArcFacePath) GetCachedModelPaths(bool forceRefresh = false)
    {
        if (!forceRefresh && _cachedYuNetPath != null && _cachedArcFacePath != null)
        {
            return (true, _cachedYuNetPath, _cachedArcFacePath);
        }

        lock (ModelPathCacheLock)
        {
            if (!forceRefresh && _cachedYuNetPath != null && _cachedArcFacePath != null)
            {
                return (true, _cachedYuNetPath, _cachedArcFacePath);
            }

            if (!forceRefresh && (DateTime.UtcNow - _lastMissingModelProbeUtc).TotalSeconds < 5.0)
            {
                return (false, _cachedYuNetPath, _cachedArcFacePath);
            }

            _cachedYuNetPath = ResolveModelPath(YuNetFileName);
            _cachedArcFacePath = ResolveModelPath(ArcFaceFileName);
            bool ok = _cachedYuNetPath != null && _cachedArcFacePath != null;
            if (!ok)
            {
                _lastMissingModelProbeUtc = DateTime.UtcNow;
            }
            return (ok, _cachedYuNetPath, _cachedArcFacePath);
        }
    }

    private static string? ResolveModelPath(string fileName)
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Assets", "Models", fileName),
            Path.Combine(baseDir, "Models", fileName),
            Path.Combine(baseDir, fileName)
        ];

        foreach (string path in candidates)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 1024)
            {
                return path;
            }
        }
        return null;
    }

    private static bool EnsureSessionsLoaded()
    {
        if (_yunetSession != null && _arcfaceSession != null) return true;

        lock (SessionLock)
        {
            if (_isShutdown) return false;
            if (_yunetSession != null && _arcfaceSession != null) return true;

            var (available, yunetPath, arcfacePath) = GetCachedModelPaths(forceRefresh: true);
            if (!available || yunetPath == null || arcfacePath == null)
            {
                AppLogger.Warn($"[SmartLock-ONNX] {GetModelStatusSummary()}");
                return false;
            }

            InferenceSession? yunet = null;
            InferenceSession? arcface = null;
            try
            {
                int threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
                using var opts = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    IntraOpNumThreads = threads,
                    InterOpNumThreads = 1,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
                };

                yunet = new InferenceSession(yunetPath, opts);
                arcface = new InferenceSession(arcfacePath, opts);

                _yunetInputName = yunet.InputNames.FirstOrDefault() ?? "input";
                _arcfaceInputName = arcface.InputNames.FirstOrDefault() ?? "input.1";
                _yunetSession = yunet;
                _arcfaceSession = arcface;

                AppLogger.Info($"[SmartLock-ONNX] 本地 ONNX 模型加载成功 (CPU threads={threads}, YuNet={Path.GetFileName(yunetPath)}, ArcFace={Path.GetFileName(arcfacePath)})");
                return true;
            }
            catch (Exception ex)
            {
                try { arcface?.Dispose(); } catch { }
                try { yunet?.Dispose(); } catch { }
                AppLogger.Error("[SmartLock-ONNX] 初始化 ONNX Runtime 推理会话失败", ex);
                return false;
            }
        }
    }

    private static List<RawDetection> DetectFacesCore(
        byte[] bgraPixels,
        int width,
        int height,
        float scoreThreshold,
        float nmsThreshold)
    {
        var session = _yunetSession;
        if (session == null || width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            return [];
        }

        // 1. 等比缩放至 640x640 (左上对齐，右下补零)，保持 BGR 通道顺序及原始 [0, 255] float32 值域（与 OpenCV FaceDetectorYN 完全一致）
        float scale = MathF.Min((float)YuNetInputSize / width, (float)YuNetInputSize / height);
        int scaledW = Math.Clamp((int)MathF.Round(width * scale), 1, YuNetInputSize);
        int scaledH = Math.Clamp((int)MathF.Round(height * scale), 1, YuNetInputSize);

        const int planeSize = YuNetInputSize * YuNetInputSize;
        float[] inputData = new float[3 * planeSize];

        float invScale = 1.0f / scale;
        int maxSrcX = width - 1;
        int maxSrcY = height - 1;
        int strideBytes = width * 4;

        for (int dy = 0; dy < scaledH; dy++)
        {
            float sy = (dy + 0.5f) * invScale - 0.5f;
            if (sy < 0f) sy = 0f;
            else if (sy > maxSrcY) sy = maxSrcY;

            int y0 = (int)sy;
            int y1 = Math.Min(y0 + 1, maxSrcY);
            float wy1 = sy - y0;
            float wy0 = 1.0f - wy1;

            int row0 = y0 * strideBytes;
            int row1 = y1 * strideBytes;
            int dstRow = dy * YuNetInputSize;

            for (int dx = 0; dx < scaledW; dx++)
            {
                float sx = (dx + 0.5f) * invScale - 0.5f;
                if (sx < 0f) sx = 0f;
                else if (sx > maxSrcX) sx = maxSrcX;

                int x0 = (int)sx;
                int x1 = Math.Min(x0 + 1, maxSrcX);
                float wx1 = sx - x0;
                float wx0 = 1.0f - wx1;

                int idx00 = row0 + x0 * 4;
                int idx01 = row0 + x1 * 4;
                int idx10 = row1 + x0 * 4;
                int idx11 = row1 + x1 * 4;

                float w00 = wy0 * wx0;
                float w01 = wy0 * wx1;
                float w10 = wy1 * wx0;
                float w11 = wy1 * wx1;

                // BGRA 字节序：+0=B, +1=G, +2=R
                float b = bgraPixels[idx00] * w00 + bgraPixels[idx01] * w01 + bgraPixels[idx10] * w10 + bgraPixels[idx11] * w11;
                float g = bgraPixels[idx00 + 1] * w00 + bgraPixels[idx01 + 1] * w01 + bgraPixels[idx10 + 1] * w10 + bgraPixels[idx11 + 1] * w11;
                float r = bgraPixels[idx00 + 2] * w00 + bgraPixels[idx01 + 2] * w01 + bgraPixels[idx10 + 2] * w10 + bgraPixels[idx11 + 2] * w11;

                int dstIdx = dstRow + dx;
                inputData[dstIdx] = b;
                inputData[planeSize + dstIdx] = g;
                inputData[2 * planeSize + dstIdx] = r;
            }
        }

        var tensor = new DenseTensor<float>(inputData, [1, 3, YuNetInputSize, YuNetInputSize]);
        var inputs = new List<NamedOnnxValue>(1)
        {
            NamedOnnxValue.CreateFromTensor(_yunetInputName, tensor)
        };

        var candidates = new List<RawDetection>();
        SessionRwLock.EnterReadLock();
        try
        {
            var activeSession = _yunetSession;
            if (_isShutdown || activeSession == null) return [];

            using var outputs = activeSession.Run(inputs);
            var outputMap = new Dictionary<string, DenseTensor<float>>(StringComparer.Ordinal);
            foreach (var o in outputs)
            {
                if (o.Value is DenseTensor<float> dt)
                {
                    outputMap[o.Name] = dt;
                }
            }

            // 2. 解码三个多尺度特征层 (stride = 8, 16, 32)，完全对齐 OpenCV FaceDetectorYN::postProcess
            int[] strides = [8, 16, 32];

            foreach (int stride in strides)
            {
                if (!outputMap.TryGetValue($"cls_{stride}", out var clsTensor) ||
                    !outputMap.TryGetValue($"obj_{stride}", out var objTensor) ||
                    !outputMap.TryGetValue($"bbox_{stride}", out var bboxTensor) ||
                    !outputMap.TryGetValue($"kps_{stride}", out var kpsTensor))
                {
                    continue;
                }

                var clsBuf = clsTensor.Buffer.Span;
                var objBuf = objTensor.Buffer.Span;
                var bboxBuf = bboxTensor.Buffer.Span;
                var kpsBuf = kpsTensor.Buffer.Span;

                int cols = YuNetInputSize / stride;
                int rows = YuNetInputSize / stride;
                int anchorCount = Math.Min(
                    cols * rows,
                    Math.Min(
                        Math.Min(clsBuf.Length, objBuf.Length),
                        Math.Min(bboxBuf.Length / 4, kpsBuf.Length / 10)));

                for (int idx = 0; idx < anchorCount; idx++)
                {
                    float cls = Math.Clamp(clsBuf[idx], 0f, 1f);
                    float obj = Math.Clamp(objBuf[idx], 0f, 1f);
                    float score = MathF.Sqrt(cls * obj);
                    if (score < scoreThreshold) continue;

                    int r = idx / cols;
                    int c = idx % cols;

                    int bOff = idx * 4;
                    float cx = (c + bboxBuf[bOff]) * stride;
                    float cy = (r + bboxBuf[bOff + 1]) * stride;
                    float bw = MathF.Exp(bboxBuf[bOff + 2]) * stride;
                    float bh = MathF.Exp(bboxBuf[bOff + 3]) * stride;

                    float x1 = (cx - bw * 0.5f) * invScale;
                    float y1 = (cy - bh * 0.5f) * invScale;
                    float fw = bw * invScale;
                    float fh = bh * invScale;

                    if (fw <= 4f || fh <= 4f) continue;

                    var landmarks = new FaceLandmarkPoint[5];
                    int kOff = idx * 10;
                    for (int n = 0; n < 5; n++)
                    {
                        float lx = (c + kpsBuf[kOff + n * 2]) * stride * invScale;
                        float ly = (r + kpsBuf[kOff + n * 2 + 1]) * stride * invScale;
                        landmarks[n] = new FaceLandmarkPoint(lx, ly);
                    }

                    candidates.Add(new RawDetection(x1, y1, fw, fh, score, landmarks));
                }
            }
        }
        finally
        {
            SessionRwLock.ExitReadLock();
        }

        if (candidates.Count <= 1) return candidates;

        // 3. 标准 IoU NMS 去重
        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var kept = new List<RawDetection>(Math.Min(candidates.Count, 16));
        bool[] suppressed = new bool[candidates.Count];

        for (int i = 0; i < candidates.Count; i++)
        {
            if (suppressed[i]) continue;
            var cur = candidates[i];
            kept.Add(cur);

            for (int j = i + 1; j < candidates.Count; j++)
            {
                if (suppressed[j]) continue;
                if (ComputeIoU(cur, candidates[j]) > nmsThreshold)
                {
                    suppressed[j] = true;
                }
            }
        }

        return kept;
    }

    /// <summary>
    /// 通过 5 点解析相似变换将人脸仿射对齐至 112x112 RGB [-1, 1] 张量，再由 w600k_mbf.onnx 提取 L2 归一化 512 维特征向量
    /// </summary>
    private static float[]? ExtractEmbeddingCore(
        byte[] bgraPixels,
        int width,
        int height,
        FaceLandmarkPoint[] landmarks)
    {
        var session = _arcfaceSession;
        if (session == null || landmarks.Length != 5 || width <= 0 || height <= 0)
        {
            return null;
        }

        // 1. 解析求解 2D 最小二乘相似变换 (旋转 + 等比缩放 + 平移，与 OpenCV estimateAffinePartial2D 一致)
        double meanSrcX = 0, meanSrcY = 0, meanDstX = 0, meanDstY = 0;
        for (int i = 0; i < 5; i++)
        {
            meanSrcX += landmarks[i].X;
            meanSrcY += landmarks[i].Y;
            meanDstX += ArcFaceRefPoints[i].X;
            meanDstY += ArcFaceRefPoints[i].Y;
        }
        meanSrcX /= 5.0;
        meanSrcY /= 5.0;
        meanDstX /= 5.0;
        meanDstY /= 5.0;

        double denom = 0.0;
        double numA = 0.0;
        double numB = 0.0;
        for (int i = 0; i < 5; i++)
        {
            double px = landmarks[i].X - meanSrcX;
            double py = landmarks[i].Y - meanSrcY;
            double qx = ArcFaceRefPoints[i].X - meanDstX;
            double qy = ArcFaceRefPoints[i].Y - meanDstY;

            denom += px * px + py * py;
            numA += px * qx + py * qy;
            numB += px * qy - py * qx;
        }

        if (denom < 1e-6) return null;

        double a = numA / denom;
        double b = numB / denom;
        double tx = meanDstX - (a * meanSrcX - b * meanSrcY);
        double ty = meanDstY - (b * meanSrcX + a * meanSrcY);

        double det = a * a + b * b;
        if (det < 1e-8) return null;

        double invA = a / det;
        double invB = b / det;

        // 2. 逆向双线性插值生成 112x112 RGB NCHW 张量并归一化至 [-1, 1]： (pixel - 127.5) / 127.5
        const int planeSize = ArcFaceInputSize * ArcFaceInputSize;
        float[] inputData = new float[3 * planeSize];
        int strideBytes = width * 4;
        int maxSrcX = width - 1;
        int maxSrcY = height - 1;

        for (int v = 0; v < ArcFaceInputSize; v++)
        {
            double dv = v - ty;
            int dstRow = v * ArcFaceInputSize;

            for (int u = 0; u < ArcFaceInputSize; u++)
            {
                double du = u - tx;
                double sx = invA * du + invB * dv;
                double sy = -invB * du + invA * dv;

                float r = 0f, g = 0f, bl = 0f;
                if (sx >= 0.0 && sx <= maxSrcX && sy >= 0.0 && sy <= maxSrcY)
                {
                    int x0 = (int)sx;
                    int y0 = (int)sy;
                    int x1 = Math.Min(x0 + 1, maxSrcX);
                    int y1 = Math.Min(y0 + 1, maxSrcY);
                    float wx1 = (float)(sx - x0);
                    float wy1 = (float)(sy - y0);
                    float wx0 = 1.0f - wx1;
                    float wy0 = 1.0f - wy1;

                    int row0 = y0 * strideBytes;
                    int row1 = y1 * strideBytes;
                    int idx00 = row0 + x0 * 4;
                    int idx01 = row0 + x1 * 4;
                    int idx10 = row1 + x0 * 4;
                    int idx11 = row1 + x1 * 4;

                    float w00 = wy0 * wx0;
                    float w01 = wy0 * wx1;
                    float w10 = wy1 * wx0;
                    float w11 = wy1 * wx1;

                    bl = bgraPixels[idx00] * w00 + bgraPixels[idx01] * w01 + bgraPixels[idx10] * w10 + bgraPixels[idx11] * w11;
                    g = bgraPixels[idx00 + 1] * w00 + bgraPixels[idx01 + 1] * w01 + bgraPixels[idx10 + 1] * w10 + bgraPixels[idx11 + 1] * w11;
                    r = bgraPixels[idx00 + 2] * w00 + bgraPixels[idx01 + 2] * w01 + bgraPixels[idx10 + 2] * w10 + bgraPixels[idx11 + 2] * w11;
                }

                int dstIdx = dstRow + u;
                // w600k_mbf.onnx 输入通道顺序为 RGB，[-1, 1]
                inputData[dstIdx] = (r - 127.5f) / 127.5f;
                inputData[planeSize + dstIdx] = (g - 127.5f) / 127.5f;
                inputData[2 * planeSize + dstIdx] = (bl - 127.5f) / 127.5f;
            }
        }

        var tensor = new DenseTensor<float>(inputData, [1, 3, ArcFaceInputSize, ArcFaceInputSize]);
        var inputs = new List<NamedOnnxValue>(1)
        {
            NamedOnnxValue.CreateFromTensor(_arcfaceInputName, tensor)
        };

        float[]? raw = null;
        SessionRwLock.EnterReadLock();
        try
        {
            var activeSession = _arcfaceSession;
            if (_isShutdown || activeSession == null) return null;

            using var outputs = activeSession.Run(inputs);
            var first = outputs.FirstOrDefault();
            if (first?.Value is DenseTensor<float> embTensor)
            {
                raw = embTensor.Buffer.ToArray();
            }
        }
        finally
        {
            SessionRwLock.ExitReadLock();
        }

        return raw is { Length: > 0 } ? NormalizeL2(raw) : null;
    }

    private static float[] NormalizeL2(float[] vector)
    {
        double sumSq = 0.0;
        for (int i = 0; i < vector.Length; i++)
        {
            double v = vector[i];
            if (!double.IsFinite(v)) return new float[vector.Length];
            sumSq += v * v;
        }

        float[] result = new float[vector.Length];
        double norm = Math.Sqrt(sumSq);
        if (!double.IsFinite(norm) || norm <= 1e-12) return result;

        float invNorm = (float)(1.0 / norm);
        for (int i = 0; i < vector.Length; i++)
        {
            result[i] = vector[i] * invNorm;
        }
        return result;
    }

    private static float ComputeIoU(in RawDetection a, in RawDetection b)
    {
        float x1 = MathF.Max(a.X, b.X);
        float y1 = MathF.Max(a.Y, b.Y);
        float x2 = MathF.Min(a.X + a.Width, b.X + b.Width);
        float y2 = MathF.Min(a.Y + a.Height, b.Y + b.Height);

        float interW = MathF.Max(0f, x2 - x1);
        float interH = MathF.Max(0f, y2 - y1);
        float inter = interW * interH;
        if (inter <= 0f) return 0f;

        float union = a.Width * a.Height + b.Width * b.Height - inter;
        return union > 0f ? inter / union : 0f;
    }

    private static void EnsureProfileLoaded()
    {
        if (_profileLoaded) return;

        lock (ProfileLock)
        {
            if (_profileLoaded) return;
            _profileLoaded = true;

            if (!File.Exists(ProfileFilePath)) return;

            try
            {
                byte[] encrypted = File.ReadAllBytes(ProfileFilePath);
                byte[] plain = ProtectedData.Unprotect(encrypted, ProfileEntropy, DataProtectionScope.CurrentUser);
                string json = Encoding.UTF8.GetString(plain);
                var envelope = JsonSerializer.Deserialize<OwnerProfileEnvelope>(json, ProfileJsonOptions);
                if (envelope != null &&
                    string.Equals(envelope.ModelTag, ExpectedModelTag, StringComparison.Ordinal) &&
                    envelope.Samples != null)
                {
                    _ownerSamples.Clear();
                    foreach (var s in envelope.Samples)
                    {
                        if (s.Embedding is { Length: > 0 })
                        {
                            _ownerSamples.Add(s);
                        }
                    }
                    AppLogger.Info($"[SmartLock-ONNX] 已加载加密保存的主人人脸样本共 {_ownerSamples.Count} 个");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[SmartLock-ONNX] 读取本地主人人脸特征文件失败（可能更换了 Windows 账户或文件损坏）", ex);
            }
        }
    }

    private static void SaveProfileToDiskLocked()
    {
        try
        {
            var envelope = new OwnerProfileEnvelope
            {
                Version = 1,
                ModelTag = ExpectedModelTag,
                Samples = _ownerSamples.ToList()
            };

            string json = JsonSerializer.Serialize(envelope, ProfileJsonOptions);
            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] encrypted = ProtectedData.Protect(plain, ProfileEntropy, DataProtectionScope.CurrentUser);

            string tempFile = ProfileFilePath + ".tmp";
            File.WriteAllBytes(tempFile, encrypted);
            File.Move(tempFile, ProfileFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("[SmartLock-ONNX] 保存加密主人人脸特征文件失败", ex);
        }
    }
}
