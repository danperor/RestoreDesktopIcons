using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows.Media.Imaging;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 陌生人入侵抓拍留证索引记录条目
/// </summary>
public sealed class IntruderEvidenceRecord
{
    public string Id { get; init; } = string.Empty;
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string FileName { get; init; } = string.Empty;
    public string TriggerScene { get; init; } = string.Empty;
    public double BestSimilarity { get; init; } = -1.0;
    public double Threshold { get; init; } = 0.45;
    public bool IsRead { get; set; }

    [JsonIgnore]
    public string TimeText => Timestamp.Date == DateTime.Today
        ? Timestamp.ToString("HH:mm:ss")
        : Timestamp.ToString("MM-dd HH:mm:ss");

    [JsonIgnore]
    public string FullTimeText => Timestamp.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonIgnore]
    public bool IsPoseUnconfirmed =>
        !string.IsNullOrEmpty(TriggerScene) &&
        TriggerScene.Contains("姿态未确认", StringComparison.Ordinal);

    [JsonIgnore]
    public string ScoreSummary => BestSimilarity >= 0
        ? $"相似度 {BestSimilarity:F2} < 阈值 {Threshold:F2}"
        : $"未匹配原主人 (阈值 {Threshold:F2})";
}

/// <summary>
/// 陌生人入侵抓拍留证后台管理服务：
/// - 严格遵循最小化采集原则：仅在确认为非主人人脸并触发拦截锁屏时调用；
/// - 零锁屏延迟：在后台线程池用 GDI+ 绘制红框/5点/时间戳信息条并落盘 JPEG（质量 85）；
/// - 自动容量控制：默认仅循环保留最近 20 条，超出时自动删除最旧证据图与索引；
/// - 懒创建目录：未实际产生留证前绝不在磁盘创建 intruder_captures 目录。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class IntruderEvidenceService
{
    public const int MaxStoredRecords = 20;

    private static readonly string StorageDir = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "intruder_captures");

    private static readonly string IndexFilePath = Path.Combine(StorageDir, "records.json");

    private static readonly object RecordsLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private static bool _loaded;
    private static readonly List<IntruderEvidenceRecord> _records = [];
    private static long _evidenceVersion;
    private static long _clearGeneration;

    /// <summary>
    /// 证据列表或未读状态变化时触发
    /// </summary>
    public static event Action? EvidenceChanged;

    public static string StorageDirectoryPath => StorageDir;
    public static long EvidenceVersion => Interlocked.Read(ref _evidenceVersion);

    /// <summary>
    /// 异步排队保存非主人入侵抓拍证据（不阻塞调用方，绝不拖慢 LockWorkStation 锁屏耗时）
    /// </summary>
    public static void EnqueueCapture(
        byte[] bgraPixels,
        int width,
        int height,
        IReadOnlyList<VerifiedFaceInfo> faces,
        string triggerScene,
        double bestSimilarity,
        double threshold)
    {
        if (bgraPixels == null || bgraPixels.Length < width * height * 4 || width <= 0 || height <= 0)
        {
            return;
        }

        // 复制人脸元数据快照，避免调用方后续修改集合
        var facesSnapshot = faces?.ToList() ?? [];
        _ = Task.Run(() =>
        {
            try
            {
                SaveCaptureCore(bgraPixels, width, height, facesSnapshot, triggerScene, bestSimilarity, threshold);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[SmartLock-Evidence] 后台保存入侵抓拍证据异常", ex);
            }
        });
    }

    /// <summary>
    /// 可等待版本的入侵抓拍保存入口（主要用于单元测试与诊断验证）
    /// </summary>
    public static Task<IntruderEvidenceRecord?> SaveCaptureAsync(
        byte[] bgraPixels,
        int width,
        int height,
        IReadOnlyList<VerifiedFaceInfo> faces,
        string triggerScene,
        double bestSimilarity,
        double threshold)
    {
        if (bgraPixels == null || bgraPixels.Length < width * height * 4 || width <= 0 || height <= 0)
        {
            return Task.FromResult<IntruderEvidenceRecord?>(null);
        }

        var facesSnapshot = faces?.ToList() ?? [];
        return Task.Run(() =>
        {
            try
            {
                return SaveCaptureCore(bgraPixels, width, height, facesSnapshot, triggerScene, bestSimilarity, threshold);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[SmartLock-Evidence] 保存入侵抓拍证据异常", ex);
                return null;
            }
        });
    }

    /// <summary>
    /// 获取全部留证记录（按时间倒序，最新在前），不自动创建目录
    /// </summary>
    public static IReadOnlyList<IntruderEvidenceRecord> GetRecords()
    {
        lock (RecordsLock)
        {
            EnsureLoadedLocked();
            return _records
                .Select(r => new IntruderEvidenceRecord
                {
                    Id = r.Id,
                    Timestamp = r.Timestamp,
                    FileName = r.FileName,
                    TriggerScene = r.TriggerScene,
                    BestSimilarity = r.BestSimilarity,
                    Threshold = r.Threshold,
                    IsRead = r.IsRead
                })
                .ToList();
        }
    }

    /// <summary>
    /// 获取当前未读入侵留证条数
    /// </summary>
    public static int GetUnreadCount()
    {
        lock (RecordsLock)
        {
            EnsureLoadedLocked();
            return _records.Count(r => !r.IsRead);
        }
    }

    /// <summary>
    /// 将单条记录标记为已读
    /// </summary>
    public static void MarkAsRead(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;

        bool changed = false;
        lock (RecordsLock)
        {
            EnsureLoadedLocked();
            var item = _records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            if (item != null && !item.IsRead)
            {
                item.IsRead = true;
                SaveIndexLocked();
                Interlocked.Increment(ref _evidenceVersion);
                changed = true;
            }
        }

        if (changed)
        {
            EvidenceChanged?.Invoke();
        }
    }

    /// <summary>
    /// 将全部记录标记为已读
    /// </summary>
    public static void MarkAllAsRead()
    {
        bool changed = false;
        lock (RecordsLock)
        {
            EnsureLoadedLocked();
            foreach (var r in _records)
            {
                if (!r.IsRead)
                {
                    r.IsRead = true;
                    changed = true;
                }
            }

            if (changed)
            {
                SaveIndexLocked();
                Interlocked.Increment(ref _evidenceVersion);
            }
        }

        if (changed)
        {
            EvidenceChanged?.Invoke();
        }
    }

    /// <summary>
    /// 删除单条入侵留证及其磁盘 JPEG 图片
    /// </summary>
    public static bool DeleteRecord(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        string? fileToDelete = null;
        lock (RecordsLock)
        {
            EnsureLoadedLocked();
            int idx = _records.FindIndex(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;

            fileToDelete = GetSafeFilePath(_records[idx].FileName);
            _records.RemoveAt(idx);
            SaveIndexLocked();
            Interlocked.Increment(ref _evidenceVersion);
        }

        TryDeleteFile(fileToDelete);
        EvidenceChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// 清空全部入侵留证记录与图片文件
    /// </summary>
    public static void ClearAll()
    {
        Interlocked.Increment(ref _clearGeneration);

        lock (RecordsLock)
        {
            EnsureLoadedLocked();
            foreach (var r in _records)
            {
                TryDeleteFile(GetSafeFilePath(r.FileName));
            }
            _records.Clear();

            try
            {
                if (File.Exists(IndexFilePath))
                {
                    File.Delete(IndexFilePath);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[SmartLock-Evidence] 删除入侵留证索引文件失败", ex);
            }

            // 在锁内顺带清理可能残留的孤立抓拍文件，彻底消除与并发新抓拍的竞态删除风险
            try
            {
                if (Directory.Exists(StorageDir))
                {
                    foreach (string orphan in Directory.EnumerateFiles(StorageDir, "intruder_*.jpg"))
                    {
                        TryDeleteFile(orphan);
                    }
                    foreach (string orphanTmp in Directory.EnumerateFiles(StorageDir, "intruder_*.tmp"))
                    {
                        TryDeleteFile(orphanTmp);
                    }
                }
            }
            catch { }

            Interlocked.Increment(ref _evidenceVersion);
        }

        EvidenceChanged?.Invoke();
        AppLogger.Info("[SmartLock-Evidence] 已清空全部入侵抓拍留证");
    }

    /// <summary>
    /// 获取单条记录对应图片的安全完整路径
    /// </summary>
    public static string? GetImageFullPath(IntruderEvidenceRecord? record)
    {
        if (record == null || string.IsNullOrWhiteSpace(record.FileName)) return null;
        return GetSafeFilePath(record.FileName);
    }

    /// <summary>
    /// 无文件句柄锁定地将本地 JPEG 留证加载为冻结 WPF BitmapImage（确保预览期间仍可随时删除原文件）
    /// </summary>
    public static BitmapImage? LoadBitmapForPreview(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

        try
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SmartLock-Evidence] 加载入侵抓拍预览图失败: {filePath}", ex);
            return null;
        }
    }

    private static IntruderEvidenceRecord? SaveCaptureCore(
        byte[] bgraPixels,
        int width,
        int height,
        IReadOnlyList<VerifiedFaceInfo> faces,
        string triggerScene,
        double bestSimilarity,
        double threshold)
    {
        long genBeforeRender = Interlocked.Read(ref _clearGeneration);
        DateTime now = DateTime.Now;
        string id = Guid.NewGuid().ToString("N")[..8];
        string fileName = $"intruder_{now:yyyyMMdd_HHmmss}_{id}.jpg";

        Directory.CreateDirectory(StorageDir);
        string fullPath = Path.Combine(StorageDir, fileName);
        string tempPath = fullPath + ".tmp";

        try
        {
            RenderAnnotatedJpeg(bgraPixels, width, height, faces, now, triggerScene, bestSimilarity, threshold, tempPath);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }

        List<string> prunedFiles = [];
        IntruderEvidenceRecord record;

        lock (RecordsLock)
        {
            // 若渲染期间用户执行了【清空全部】，立即丢弃本次滞后渲染产物
            if (genBeforeRender != Interlocked.Read(ref _clearGeneration))
            {
                TryDeleteFile(tempPath);
                return null;
            }

            try
            {
                File.Move(tempPath, fullPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
            EnsureLoadedLocked();

            string normalizedScene = string.IsNullOrWhiteSpace(triggerScene) ? "非主人拦截" : triggerScene.Trim();
            bool isPoseUnconfirmed = normalizedScene.Contains("姿态未确认", StringComparison.Ordinal);

            record = new IntruderEvidenceRecord
            {
                Id = id,
                Timestamp = now,
                FileName = fileName,
                TriggerScene = normalizedScene,
                BestSimilarity = Math.Round(bestSimilarity, 3),
                Threshold = Math.Round(threshold, 2),
                // 姿态未确认([0.32, 阈值))仅留存抓拍供主人回看识别角度，默认标为已读，不触发解锁红色托盘入侵报警
                IsRead = isPoseUnconfirmed
            };

            _records.Insert(0, record);

            while (_records.Count > MaxStoredRecords)
            {
                var oldest = _records[^1];
                _records.RemoveAt(_records.Count - 1);
                string? oldPath = GetSafeFilePath(oldest.FileName);
                if (oldPath != null) prunedFiles.Add(oldPath);
            }

            SaveIndexLocked();
            Interlocked.Increment(ref _evidenceVersion);
        }

        foreach (string oldFile in prunedFiles)
        {
            TryDeleteFile(oldFile);
        }

        AppLogger.Info($"[SmartLock-Evidence] 已保存入侵抓拍证据: {fileName} (场景={record.TriggerScene}, 相似度={bestSimilarity:F2}, 阈值={threshold:F2})");
        EvidenceChanged?.Invoke();
        return record;
    }

    private static void RenderAnnotatedJpeg(
        byte[] bgraPixels,
        int width,
        int height,
        IReadOnlyList<VerifiedFaceInfo> faces,
        DateTime timestamp,
        string triggerScene,
        double bestSimilarity,
        double threshold,
        string outputPath)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        var rect = new Rectangle(0, 0, width, height);
        BitmapData bmpData = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int srcStride = width * 4;
            if (bmpData.Stride == srcStride)
            {
                Marshal.Copy(bgraPixels, 0, bmpData.Scan0, srcStride * height);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(bgraPixels, y * srcStride, bmpData.Scan0 + y * bmpData.Stride, srcStride);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(bmpData);
        }

        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            int barHeight = Math.Clamp(height / 13, 34, 54);
            float strokeWidth = Math.Clamp(width / 260f, 2f, 4.5f);
            float tagFontSize = Math.Clamp(width / 78f, 10f, 15f);
            float barFontSize = Math.Clamp(width / 80f, 10f, 14.5f);
            float lmRadius = Math.Clamp(width / 300f, 2.2f, 4f);

            using var tagFont = new Font("Microsoft YaHei UI", tagFontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var barFont = new Font("Microsoft YaHei UI", barFontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var whiteBrush = new SolidBrush(Color.White);
            using var landmarkBrush = new SolidBrush(Color.FromArgb(235, 253, 224, 71));

            bool isPoseUnconfirmed = !string.IsNullOrEmpty(triggerScene) &&
                                     triggerScene.Contains("姿态未确认", StringComparison.Ordinal);

            foreach (var face in faces)
            {
                Color accentColor = face.IsOwner
                    ? Color.FromArgb(240, 34, 197, 94)
                    : (isPoseUnconfirmed
                        ? Color.FromArgb(245, 245, 158, 11)
                        : Color.FromArgb(245, 239, 68, 68));

                using var boxPen = new Pen(accentColor, strokeWidth);
                g.DrawRectangle(boxPen, face.Box.X, face.Box.Y, face.Box.Width, face.Box.Height);

                if (face.Landmarks is { Length: 5 })
                {
                    foreach (var pt in face.Landmarks)
                    {
                        g.FillEllipse(landmarkBrush, pt.X - lmRadius, pt.Y - lmRadius, lmRadius * 2f, lmRadius * 2f);
                    }
                }

                string label = face.IsOwner
                    ? $"主人 · {face.Similarity:F2}"
                    : (isPoseUnconfirmed
                        ? (face.Similarity >= 0 ? $"姿态未确认 · 相似度 {face.Similarity:F2}" : "姿态未确认")
                        : (face.Similarity >= 0 ? $"非主人 · 相似度 {face.Similarity:F2}" : "非主人"));

                SizeF textSize = g.MeasureString(label, tagFont);
                float padX = 7f;
                float padY = 3f;
                float tagW = textSize.Width + padX * 2f;
                float tagH = textSize.Height + padY * 2f;
                float tagX = Math.Clamp(face.Box.X, 4f, Math.Max(4f, width - tagW - 4f));
                float tagY = face.Box.Y - tagH - 4f;
                if (tagY < 4f)
                {
                    tagY = Math.Min(face.Box.Y + 4f, Math.Max(4f, height - barHeight - tagH - 4f));
                }

                using var tagBgBrush = new SolidBrush(Color.FromArgb(225, accentColor.R, accentColor.G, accentColor.B));
                g.FillRectangle(tagBgBrush, tagX, tagY, tagW, tagH);
                g.DrawString(label, tagFont, whiteBrush, tagX + padX, tagY + padY);
            }

            // 底部暗色信息条
            int barTop = Math.Max(0, height - barHeight);
            using var barBgBrush = new SolidBrush(Color.FromArgb(212, 15, 23, 42));
            g.FillRectangle(barBgBrush, 0, barTop, width, barHeight);

            using var accentLinePen = new Pen(
                isPoseUnconfirmed ? Color.FromArgb(230, 245, 158, 11) : Color.FromArgb(230, 239, 68, 68),
                2f);
            g.DrawLine(accentLinePen, 0, barTop, width, barTop);

            string barPrefix = isPoseUnconfirmed ? "[姿态未确认]" : "[入侵拦截]";
            string leftText = $"{barPrefix}  {timestamp:yyyy-MM-dd HH:mm:ss}  |  {triggerScene}";
            string rightText = bestSimilarity >= 0
                ? $"相似度 {bestSimilarity:F2} < 阈值 {threshold:F2}"
                : $"阈值 {threshold:F2}";

            SizeF leftSize = g.MeasureString(leftText, barFont);
            SizeF rightSize = g.MeasureString(rightText, barFont);
            float textY = barTop + (barHeight - leftSize.Height) / 2f;

            bool showRight = (width - rightSize.Width - 24f) > 160f;
            float leftMaxWidth = showRight
                ? Math.Max(120f, width - rightSize.Width - 32f)
                : Math.Max(80f, width - 24f);

            using var leftFormat = new StringFormat(StringFormatFlags.NoWrap)
            {
                Trimming = StringTrimming.EllipsisCharacter
            };
            g.DrawString(leftText, barFont, whiteBrush, new RectangleF(12f, textY, leftMaxWidth, barHeight), leftFormat);

            if (showRight)
            {
                using var scoreBrush = new SolidBrush(Color.FromArgb(255, 252, 165, 165));
                float rightX = Math.Max(12f + leftMaxWidth + 8f, width - rightSize.Width - 12f);
                g.DrawString(rightText, barFont, scoreBrush, rightX, textY);
            }
        }

        SaveJpegWithQuality(bitmap, outputPath, 85L);
    }

    private static void SaveJpegWithQuality(Bitmap bitmap, string outputPath, long quality)
    {
        var jpegCodec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

        if (jpegCodec == null)
        {
            bitmap.Save(outputPath, ImageFormat.Jpeg);
            return;
        }

        using var encParams = new EncoderParameters(1);
        encParams.Param[0] = new EncoderParameter(Encoder.Quality, quality);
        bitmap.Save(outputPath, jpegCodec, encParams);
    }

    private static void EnsureLoadedLocked()
    {
        if (_loaded) return;
        _loaded = true;

        if (!File.Exists(IndexFilePath)) return;

        try
        {
            string json = File.ReadAllText(IndexFilePath);
            var loaded = JsonSerializer.Deserialize<List<IntruderEvidenceRecord>>(json, JsonOptions);
            if (loaded == null) return;

            _records.Clear();
            foreach (var r in loaded.Take(MaxStoredRecords))
            {
                string? safePath = GetSafeFilePath(r.FileName);
                if (safePath != null && File.Exists(safePath))
                {
                    _records.Add(r);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SmartLock-Evidence] 读取入侵留证索引失败: {IndexFilePath}", ex);
        }
    }

    private static void SaveIndexLocked()
    {
        try
        {
            if (_records.Count == 0)
            {
                if (File.Exists(IndexFilePath))
                {
                    File.Delete(IndexFilePath);
                }
                return;
            }

            Directory.CreateDirectory(StorageDir);
            string tempFile = IndexFilePath + ".tmp";
            string json = JsonSerializer.Serialize(_records, JsonOptions);
            File.WriteAllText(tempFile, json);
            File.Move(tempFile, IndexFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SmartLock-Evidence] 写入入侵留证索引失败: {IndexFilePath}", ex);
        }
    }

    private static string? GetSafeFilePath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        string cleanName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(cleanName)) return null;
        return Path.Combine(StorageDir, cleanName);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[SmartLock-Evidence] 删除文件失败 ({path}): {ex.Message}");
        }
    }
}
