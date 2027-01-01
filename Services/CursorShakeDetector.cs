using System.Diagnostics;
using System.Threading;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 基于 QPC (Stopwatch) 的高精度单调毫秒时钟：
/// 彻底消除 Windows Environment.TickCount64 约 15.6ms 粗粒度阶梯造成的合桶抵消与高刷屏动画掉帧。
/// </summary>
public static class CursorShakeClock
{
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

    public static long GetNowMs() => (long)(Stopwatch.GetTimestamp() * TicksToMs);
}

/// <summary>
/// 晃动判定参数配置：
/// 三档均适配人手真实连续正弦晃动节奏（约 85~120ms/段），所有门槛严格满足 High < Normal < Low 单调区分。
/// </summary>
public readonly record struct CursorShakeParameters(
    int WindowMs,
    int RequiredReversals,
    int MinSegmentDistance,
    int MinOscillationDistance,
    int MinTotalDistance,
    int MinOscillationSpeed,
    int MaxGapMs)
{
    public static CursorShakeParameters ForSensitivity(CursorShakeSensitivity sensitivity) => sensitivity switch
    {
        // 高灵敏：3 次折返（4 段），560ms 窗兼容真实连续采样，140ms 停顿断链防慢速分段办公误触
        CursorShakeSensitivity.High => new CursorShakeParameters(
            WindowMs: 560,
            RequiredReversals: 3,
            MinSegmentDistance: 30,
            MinOscillationDistance: 240,
            MinTotalDistance: 260,
            MinOscillationSpeed: 720,
            MaxGapMs: 140),

        // 低灵敏：5 次折返（6 段），820ms 窗符合自然大幅甩动，高幅度与速度门槛强防误触
        CursorShakeSensitivity.Low => new CursorShakeParameters(
            WindowMs: 820,
            RequiredReversals: 5,
            MinSegmentDistance: 46,
            MinOscillationDistance: 480,
            MinTotalDistance: 540,
            MinOscillationSpeed: 900,
            MaxGapMs: 195),

        // 标准（推荐默认）：4 次折返（5 段），700ms 窗确保自然手速稳定触发
        _ => new CursorShakeParameters(
            WindowMs: 700,
            RequiredReversals: 4,
            MinSegmentDistance: 36,
            MinOscillationDistance: 300,
            MinTotalDistance: 360,
            MinOscillationSpeed: 760,
            MaxGapMs: 175)
    };
}

/// <summary>
/// 原始相对鼠标位移采样结果
/// </summary>
public enum CursorShakeEvent
{
    None = 0,
    Triggered = 1,
    KeepAlive = 2
}

/// <summary>
/// 单次相对位移评估结果（含触发事件与归一化晃动强度 [0, 1]，用于连续比例放大驱动）。
/// </summary>
public readonly record struct CursorShakeSample(
    CursorShakeEvent Event,
    double Intensity);

/// <summary>
/// 晃动检测未达标或拦截原因位掩码（零堆分配，供热路径传递至低噪音诊断日志）。
/// </summary>
[Flags]
public enum CursorShakeFailureFlags
{
    None = 0,
    ReversalsTooFew = 1 << 0,
    OscillationDistanceTooShort = 1 << 1,
    TotalDistanceTooShort = 1 << 2,
    SpeedTooLow = 1 << 3,
    TortuosityTooLow = 1 << 4,
    InCooldown = 1 << 5,
    AlreadyConsumed = 1 << 6
}

/// <summary>
/// 单次晃动评估诊断快照（零 Win32 / 零 UI 依赖，记录最佳候选轴与各项阈值对比）。
/// </summary>
public readonly record struct CursorShakeDiagnostics(
    int AxisId,
    bool Passed,
    int Reversals,
    int RequiredReversals,
    double OscillationDistance,
    int MinOscillationDistance,
    double TotalDistance,
    int MinTotalDistance,
    double SpeedPerSecond,
    int MinOscillationSpeed,
    long LastReversalSeq,
    CursorShakeFailureFlags FailureFlags)
{
    public string AxisName => AxisId switch
    {
        0 => "X",
        1 => "Y",
        2 => "Diag+",
        3 => "Diag-",
        4 => "2D",
        _ => "None"
    };

    public string FormatFailureReasons()
    {
        if (Passed && FailureFlags == CursorShakeFailureFlags.None)
            return "达标";

        if (FailureFlags == CursorShakeFailureFlags.None)
            return "未知";

        var parts = new List<string>(5);
        if ((FailureFlags & CursorShakeFailureFlags.InCooldown) != 0)
            parts.Add("冷却期内");
        if ((FailureFlags & CursorShakeFailureFlags.AlreadyConsumed) != 0)
            parts.Add("折返已消费");
        if ((FailureFlags & CursorShakeFailureFlags.ReversalsTooFew) != 0)
            parts.Add("折返不足");
        if ((FailureFlags & CursorShakeFailureFlags.OscillationDistanceTooShort) != 0)
            parts.Add("振荡距离不足");
        if ((FailureFlags & CursorShakeFailureFlags.TotalDistanceTooShort) != 0)
            parts.Add("总位移不足");
        if ((FailureFlags & CursorShakeFailureFlags.SpeedTooLow) != 0)
            parts.Add("速度不足");
        if ((FailureFlags & CursorShakeFailureFlags.TortuosityTooLow) != 0)
            parts.Add("曲折度不足");

        return parts.Count > 0 ? string.Join('+', parts) : "未达标";
    }
}

/// <summary>
/// 低噪音准触发诊断峰值追踪器（零 Win32 / 零 UI 依赖）：
/// 仅在检测到 Reversals >= 2 且未消费时暂存当前晃动尝试的最高进度峰值，
/// 待本次尝试真正断链结束（超过冲刷延迟）或被按键清样时才一次性吐出，避免成功晃动中途刷出噪音日志。
/// </summary>
public sealed class CursorShakeNearMissTracker
{
    public const int MinDiagnosticReversals = 2;

    private bool _hasPending;
    private CursorShakeDiagnostics _peak;
    private long _lastUpdateMs = long.MinValue;
    private long _lastPeakSeq;

    public bool HasPending => _hasPending;
    public CursorShakeDiagnostics PendingPeak => _peak;
    public long LastUpdateMs => _lastUpdateMs;

    /// <summary>
    /// 观察一条未触发评估结果；若此前已存在超时断链的未触发尝试，则通过 expiredPeak 吐出。
    /// 返回 true 表示当前存在待延时冲刷的准触发峰值。
    /// </summary>
    public bool ObserveNonTrigger(
        long nowMs,
        in CursorShakeDiagnostics diag,
        int maxGapMs,
        out CursorShakeDiagnostics expiredPeak,
        out bool hasExpiredPeak)
    {
        expiredPeak = default;
        hasExpiredPeak = false;

        if (_hasPending && _lastUpdateMs != long.MinValue && nowMs - _lastUpdateMs > maxGapMs)
        {
            expiredPeak = _peak;
            hasExpiredPeak = true;
            Clear();
        }

        if (!IsTrackableNearMiss(in diag))
        {
            return _hasPending;
        }

        if (!_hasPending || IsBetterPeak(in diag, in _peak) || diag.LastReversalSeq > _lastPeakSeq)
        {
            _peak = diag;
            _lastPeakSeq = diag.LastReversalSeq;
            _lastUpdateMs = nowMs;
            _hasPending = true;
        }

        return _hasPending;
    }

    /// <summary>
    /// 延时冲刷检查：若距最近一次准触发进展已满 flushDelayMs，则吐出并清空峰值。
    /// </summary>
    public bool TryFlushIfIdle(long nowMs, int flushDelayMs, out CursorShakeDiagnostics peak)
    {
        if (_hasPending && _lastUpdateMs != long.MinValue && nowMs - _lastUpdateMs >= flushDelayMs)
        {
            peak = _peak;
            Clear();
            return true;
        }

        peak = default;
        return false;
    }

    /// <summary>
    /// 按键清样前提取当前已累积的准触发峰值（仅当达准触发门槛时返回 true，避免日常点击刷屏）。
    /// </summary>
    public bool TryConsumeOnButtonDiscard(
        in CursorShakeDiagnostics currentDiag,
        out CursorShakeDiagnostics peak)
    {
        bool hasCandidate = _hasPending;
        CursorShakeDiagnostics best = _peak;

        if (IsTrackableNearMiss(in currentDiag))
        {
            if (!hasCandidate || IsBetterPeak(in currentDiag, in best))
            {
                best = currentDiag;
                hasCandidate = true;
            }
        }

        Clear();
        if (hasCandidate)
        {
            peak = best;
            return true;
        }

        peak = default;
        return false;
    }

    public void Clear()
    {
        _hasPending = false;
        _peak = default;
        _lastUpdateMs = long.MinValue;
        _lastPeakSeq = 0;
    }

    private static bool IsTrackableNearMiss(in CursorShakeDiagnostics diag)
    {
        if (diag.Passed ||
            diag.Reversals < MinDiagnosticReversals ||
            (diag.FailureFlags & (CursorShakeFailureFlags.AlreadyConsumed | CursorShakeFailureFlags.InCooldown)) != 0)
        {
            return false;
        }

        // >= 3 次折返一律记录；2 次折返仅在具备明显振荡幅度或速度时记录，过滤日常慢速办公移动噪音
        if (diag.Reversals >= 3)
            return true;

        return diag.OscillationDistance >= diag.MinOscillationDistance * 0.75 ||
               diag.SpeedPerSecond >= diag.MinOscillationSpeed * 0.85;
    }

    private static bool IsBetterPeak(in CursorShakeDiagnostics candidate, in CursorShakeDiagnostics current)
    {
        if (candidate.Reversals != current.Reversals)
            return candidate.Reversals > current.Reversals;
        if (Math.Abs(candidate.OscillationDistance - current.OscillationDistance) > 0.5)
            return candidate.OscillationDistance > current.OscillationDistance;
        return candidate.SpeedPerSecond > current.SpeedPerSecond + 1.0;
    }
}

/// <summary>
/// 光标放大定位浮层动画状态
/// </summary>
public enum CursorMagnifierPhase
{
    Hidden = 0,
    Expanding = 1,
    Holding = 2,
    Shrinking = 3
}

/// <summary>
/// 单帧光标放大动画评估结果
/// </summary>
public readonly record struct CursorMagnifierFrame(
    CursorMagnifierPhase Phase,
    double Scale,
    double Opacity,
    bool JustHidden);

/// <summary>
/// 混合 DPI 透明浮层 Hotspot 坐标对齐纯数学计算工具（零 Win32 / 零 UI 依赖）
/// </summary>
public static class CursorMagnifierGeometry
{
    public const double WindowDipSize = 260.0;
    public const double AnchorDipX = 130.0;
    public const double AnchorDipY = 130.0;

    public static (int WinPhysX, int WinPhysY) ComputeWindowTopLeftPhysical(
        int cursorPhysX,
        int cursorPhysY,
        double dpiScaleX,
        double dpiScaleY)
    {
        double sx = dpiScaleX > 0.1 && double.IsFinite(dpiScaleX) ? dpiScaleX : 1.0;
        double sy = dpiScaleY > 0.1 && double.IsFinite(dpiScaleY) ? dpiScaleY : 1.0;
        int winPhysX = cursorPhysX - (int)Math.Round(AnchorDipX * sx);
        int winPhysY = cursorPhysY - (int)Math.Round(AnchorDipY * sy);
        return (winPhysX, winPhysY);
    }
}

/// <summary>
/// 在线 RawCount -> 屏幕逻辑 DIP 增益校准器（零 Win32 依赖）：
/// - 始终只从 Raw Input 出数（绝不双倍计数，且顶住屏幕边缘时照常输出）；
/// - 仅在同 DPI 显示器、直线移动、未顶边、方向一致、比例位于合理物理区间 [0.15, 4.5] 内时用 EMA 平滑更新增益；
/// - 彻底免疫光标瞬移 (SetCursorPos) 与跨 DPI 接缝污染。
/// </summary>
public sealed class CursorDeltaCalibrator
{
    public const double MinGain = 0.40;
    public const double MaxGain = 2.60;
    private const double MinAcceptedRawRatio = 0.15;
    private const double MaxAcceptedRawRatio = 4.50;
    private const long CalibrationWindowMaxMs = 120;
    private const double MinRawPathForCalibration = 24.0;
    private const double MinLinearityRatio = 0.85;
    private const double MinScreenDipForCalibration = 10.0;
    private const double MinDirectionCosine = 0.80;
    private const double MinRawSpeedForCalibration = 600.0;
    private const double MinScreenDipSpeedForCalibration = 500.0;
    private const int DefaultDpiBucket = 100;

    private readonly Dictionary<int, (double Gain, bool HasCalibrated)> _gainByDpiBucket = new();
    private int _activeDpiBucket = DefaultDpiBucket;
    private double _currentGainSnapshot = 1.0;
    private bool _hasCalibratedSnapshot;
    private long _windowStartMs = long.MinValue;
    private int _startCursorPhysX;
    private int _startCursorPhysY;
    private double _startDpiScaleX = 1.0;
    private double _startDpiScaleY = 1.0;
    private bool _startNearMonitorEdge;
    private double _accumRawDx;
    private double _accumRawDy;
    private double _accumRawPath;
    private double _remX;
    private double _remY;

    public double CurrentGain => Volatile.Read(ref _currentGainSnapshot);
    public bool HasCalibrated => Volatile.Read(ref _hasCalibratedSnapshot);

    public void Reset()
    {
        _gainByDpiBucket.Clear();
        _activeDpiBucket = DefaultDpiBucket;
        Volatile.Write(ref _currentGainSnapshot, 1.0);
        Volatile.Write(ref _hasCalibratedSnapshot, false);
        ResetWindow();
        _remX = 0.0;
        _remY = 0.0;
    }

    public void ResetPendingWindow()
    {
        ResetWindow();
        _remX = 0.0;
        _remY = 0.0;
    }

    /// <summary>
    /// 必须先于 ObserveScreenSample 调用：使用当前活动 DPI 桶的校准增益将单帧原始位移换算为屏幕逻辑 DIP（保留小数残差防吞帧）。
    /// </summary>
    public (int NormDx, int NormDy) NormalizeRawDelta(int rawDx, int rawDy)
    {
        if (rawDx == 0 && rawDy == 0)
            return (0, 0);

        if (_windowStartMs != long.MinValue)
        {
            _accumRawDx += rawDx;
            _accumRawDy += rawDy;
            _accumRawPath += double.Hypot(rawDx, rawDy);
        }

        double currentGain = CurrentGain;
        double scaledX = rawDx * currentGain + _remX;
        double scaledY = rawDy * currentGain + _remY;
        int outX = (int)Math.Truncate(scaledX);
        int outY = (int)Math.Truncate(scaledY);
        _remX = scaledX - outX;
        _remY = scaledY - outY;
        return (outX, outY);
    }

    /// <summary>
    /// 后于 NormalizeRawDelta 调用（约每 40ms 一次），在高速、同屏非贴边、直线且方向一致时按 DPI 分桶平滑更新 Raw -> DIP 增益。
    /// </summary>
    public void ObserveScreenSample(
        long nowMs,
        int cursorPhysX,
        int cursorPhysY,
        double dpiScaleX,
        double dpiScaleY,
        bool isNearMonitorEdge = false)
    {
        double sx = dpiScaleX > 0.1 && double.IsFinite(dpiScaleX) ? dpiScaleX : 1.0;
        double sy = dpiScaleY > 0.1 && double.IsFinite(dpiScaleY) ? dpiScaleY : 1.0;
        int bucket = ComputeDpiBucket(sx, sy);
        _activeDpiBucket = bucket;
        var activeState = GetActiveBucketState();
        Volatile.Write(ref _currentGainSnapshot, activeState.Gain);
        Volatile.Write(ref _hasCalibratedSnapshot, activeState.HasCalibrated);

        if (_windowStartMs == long.MinValue)
        {
            StartWindow(nowMs, cursorPhysX, cursorPhysY, sx, sy, isNearMonitorEdge);
            return;
        }

        long elapsed = nowMs - _windowStartMs;
        if (elapsed < 0 || elapsed > CalibrationWindowMaxMs)
        {
            StartWindow(nowMs, cursorPhysX, cursorPhysY, sx, sy, isNearMonitorEdge);
            return;
        }

        // 跨不同 DPI 缩放的显示器接缝时丢弃本窗，防止换算失真（活动桶已切换为当前屏幕）
        if (Math.Abs(sx - _startDpiScaleX) > 0.01 || Math.Abs(sy - _startDpiScaleY) > 0.01)
        {
            StartWindow(nowMs, cursorPhysX, cursorPhysY, sx, sy, isNearMonitorEdge);
            return;
        }

        // 贴边半截断保护：起点或终点靠近显示器边缘时绝不学习，防止顶边截断拉低增益
        if (_startNearMonitorEdge || isNearMonitorEdge)
        {
            StartWindow(nowMs, cursorPhysX, cursorPhysY, sx, sy, isNearMonitorEdge);
            return;
        }

        if (_accumRawPath < MinRawPathForCalibration)
            return;

        double netRaw = double.Hypot(_accumRawDx, _accumRawDy);
        if (netRaw >= _accumRawPath * MinLinearityRatio && netRaw > 1.0)
        {
            double screenDipX = (cursorPhysX - _startCursorPhysX) / sx;
            double screenDipY = (cursorPhysY - _startCursorPhysY) / sy;
            double screenDistDip = double.Hypot(screenDipX, screenDipY);

            // 光标未顶边且达到有效移动速度才更新增益（隔离慢速 EPP 办公瞄准对增益的拉塌）
            long effectiveElapsedMs = Math.Max(elapsed, 16);
            double rawSpeedPerSec = netRaw * 1000.0 / effectiveElapsedMs;
            double screenSpeedDipPerSec = screenDistDip * 1000.0 / effectiveElapsedMs;

            if (screenDistDip >= MinScreenDipForCalibration &&
                rawSpeedPerSec >= MinRawSpeedForCalibration &&
                screenSpeedDipPerSec >= MinScreenDipSpeedForCalibration)
            {
                double cosAlign = (screenDipX * _accumRawDx + screenDipY * _accumRawDy) / (screenDistDip * netRaw);
                double rawRatio = screenDistDip / netRaw;

                // 方向一致且处于合理物理区间才学习，彻底过滤 SetCursorPos 瞬移污染
                if (cosAlign >= MinDirectionCosine &&
                    rawRatio >= MinAcceptedRawRatio &&
                    rawRatio <= MaxAcceptedRawRatio)
                {
                    double observed = Math.Clamp(rawRatio, MinGain, MaxGain);
                    var (prevGain, prevCalibrated) = GetActiveBucketState();
                    double nextGain = prevCalibrated
                        ? (prevGain * 0.80 + observed * 0.20)
                        : (prevGain * 0.50 + observed * 0.50);
                    _gainByDpiBucket[bucket] = (nextGain, true);
                    Volatile.Write(ref _currentGainSnapshot, nextGain);
                    Volatile.Write(ref _hasCalibratedSnapshot, true);
                }
            }
        }

        StartWindow(nowMs, cursorPhysX, cursorPhysY, sx, sy, isNearMonitorEdge);
    }

    private static int ComputeDpiBucket(double sx, double sy) =>
        Math.Clamp((int)Math.Round(Math.Max(sx, sy) * 100.0), 50, 500);

    private (double Gain, bool HasCalibrated) GetActiveBucketState() =>
        _gainByDpiBucket.TryGetValue(_activeDpiBucket, out var state) ? state : (1.0, false);

    private void StartWindow(long nowMs, int cursorPhysX, int cursorPhysY, double sx, double sy, bool isNearMonitorEdge)
    {
        _windowStartMs = nowMs;
        _startCursorPhysX = cursorPhysX;
        _startCursorPhysY = cursorPhysY;
        _startDpiScaleX = sx;
        _startDpiScaleY = sy;
        _startNearMonitorEdge = isNearMonitorEdge;
        _accumRawDx = 0.0;
        _accumRawDy = 0.0;
        _accumRawPath = 0.0;
    }

    private void ResetWindow()
    {
        _windowStartMs = long.MinValue;
        _startNearMonitorEdge = false;
        _accumRawDx = 0.0;
        _accumRawDy = 0.0;
        _accumRawPath = 0.0;
    }
}

/// <summary>
/// 晃动鼠标检测算法内核（零 Win32 / 零 UI 依赖）：
/// 1. 同向 4ms 合桶：兼容 125Hz~8000Hz 高回报率鼠标，且严禁跨方向反转合并，彻底消除折返波峰互相抵消；
/// 2. 4 轴（0°/90°/45°/135°）独立 ZigZag 极值法 + 360° 2D 路径曲折度（L/D）互补检测；
/// 3. 首次反转峰值后爆发速度门控：彻底免疫“先慢移寻标再猛晃”的速度稀释，同时保持对慢速办公与平移微调的强防误触；
/// 4. 输出连续晃动强度 Intensity ∈ [0.35, 1.0] 与平稳瞄准检测 IsRecentMotionCalm，支撑 macOS 级连续比例弹簧动效。
/// </summary>
public sealed class CursorShakeDetector
{
    public const int DefaultCooldownMs = 180;
    private const int CoalesceBucketMs = 4;
    private const int KeepAliveMaxGapFloorMs = 220;
    private const double DiagonalSegmentMultiplier = 1.15;
    private const double InvSqrt2 = 0.7071067811865476;
    private const double LeaveResetJitterThreshold = 6.0;
    private const int LeaveResetPauseMs = 50;
    private const double HighEnergyFastPathOscMultiplier = 2.0;
    private const double HighEnergyFastPathSpeedMultiplier = 2.2;
    private const double HighEnergyFastPathMinSymmetry = 0.55;

    private enum AxisKind
    {
        X = 0,
        Y = 1,
        DiagPos = 2,
        DiagNeg = 3
    }

    private readonly record struct MoveSample(
        long StartTimestampMs,
        long EndTimestampMs,
        long Seq,
        int Dx,
        int Dy);

    private readonly record struct AxisEvaluation(
        int AxisId,
        bool Passed,
        int Reversals,
        double OscillationDistance,
        double TotalDistance,
        double SpeedPerSecond,
        long LastReversalSeq,
        CursorShakeFailureFlags FailureFlags);

    private readonly List<MoveSample> _samples = new(220);
    private CursorShakeSensitivity _sensitivity;
    private CursorShakeParameters _parameters;
    private long _nextSeq;
    private long _lastTimestampMs = long.MinValue;
    private long _lastConsumedReversalSeq;
    private long _prevConsumedReversalSeq;
    private long _lastConfirmedReversalMs = long.MinValue;
    private long _prevConfirmedReversalMs = long.MinValue;
    private long _cooldownUntilMs = long.MinValue;

    public CursorShakeDetector(CursorShakeSensitivity sensitivity = CursorShakeSensitivity.Normal)
    {
        _sensitivity = NormalizeSensitivity(sensitivity);
        _parameters = CursorShakeParameters.ForSensitivity(_sensitivity);
    }

    public CursorShakeSensitivity Sensitivity
    {
        get => _sensitivity;
        set
        {
            var normalized = NormalizeSensitivity(value);
            if (_sensitivity != normalized)
            {
                _sensitivity = normalized;
                _parameters = CursorShakeParameters.ForSensitivity(normalized);
                ClearSamples();
            }
        }
    }

    public CursorShakeParameters Parameters => _parameters;
    public long CooldownUntilMs => _cooldownUntilMs;
    public double LastShakeIntensity { get; private set; }
    public CursorShakeDiagnostics LastDiagnostics { get; private set; }

    /// <summary>
    /// 当前窗口内已合桶的采样数量（供单元测试验证高频鼠标合桶上限）。
    /// </summary>
    internal int SampleBucketCount => _samples.Count;

    public bool IsInCooldown(long nowMs) => nowMs < _cooldownUntilMs;

    /// <summary>
    /// 兼容旧版调用入口：仅返回触发/保活事件。
    /// </summary>
    public CursorShakeEvent RecordMove(long timestampMs, int dx, int dy, bool isCurrentlyActive) =>
        EvaluateMove(timestampMs, dx, dy, isCurrentlyActive).Event;

    /// <summary>
    /// 输入一条归一化相对位移样本，返回触发/保活事件及归一化晃动强度 [0, 1]。
    /// </summary>
    public CursorShakeSample EvaluateMove(long timestampMs, int dx, int dy, bool isCurrentlyActive)
    {
        if (dx == 0 && dy == 0)
            return new CursorShakeSample(CursorShakeEvent.None, 0.0);

        if (timestampMs < _lastTimestampMs)
        {
            Reset();
        }
        _lastTimestampMs = timestampMs;

        // 冷却期内丢弃尾震样本，防止缩回完成后惯性二次弹起
        if (!isCurrentlyActive && timestampMs < _cooldownUntilMs)
        {
            LastDiagnostics = new CursorShakeDiagnostics(
                AxisId: -1,
                Passed: false,
                Reversals: 0,
                RequiredReversals: _parameters.RequiredReversals,
                OscillationDistance: 0.0,
                MinOscillationDistance: _parameters.MinOscillationDistance,
                TotalDistance: 0.0,
                MinTotalDistance: _parameters.MinTotalDistance,
                SpeedPerSecond: 0.0,
                MinOscillationSpeed: _parameters.MinOscillationSpeed,
                LastReversalSeq: 0,
                FailureFlags: CursorShakeFailureFlags.InCooldown);
            return new CursorShakeSample(CursorShakeEvent.None, 0.0);
        }

        AppendOrCoalesceSample(timestampMs, dx, dy);
        TrimExpiredSamples(timestampMs);

        int effectiveMaxGapMs = isCurrentlyActive
            ? Math.Max(_parameters.MaxGapMs, KeepAliveMaxGapFloorMs)
            : _parameters.MaxGapMs;
        double orthoMinSeg = _parameters.MinSegmentDistance;
        double diagMinSeg = Math.Ceiling(_parameters.MinSegmentDistance * DiagonalSegmentMultiplier);

        AxisEvaluation evalX = EvaluateAxis(AxisKind.X, orthoMinSeg, effectiveMaxGapMs);
        AxisEvaluation evalY = EvaluateAxis(AxisKind.Y, orthoMinSeg, effectiveMaxGapMs);
        AxisEvaluation evalDiagPos = EvaluateAxis(AxisKind.DiagPos, diagMinSeg, effectiveMaxGapMs);
        AxisEvaluation evalDiagNeg = EvaluateAxis(AxisKind.DiagNeg, diagMinSeg, effectiveMaxGapMs);
        AxisEvaluation eval2D = EvaluateTortuosity2D(effectiveMaxGapMs);

        AxisEvaluation best = default;
        PickBetterPassingAxis(ref best, evalX);
        PickBetterPassingAxis(ref best, evalY);
        PickBetterPassingAxis(ref best, evalDiagPos);
        PickBetterPassingAxis(ref best, evalDiagNeg);
        PickBetterPassingAxis(ref best, eval2D);

        if (!best.Passed)
        {
            AxisEvaluation bestDiag = evalX;
            PickBetterDiagnosticAxis(ref bestDiag, evalY);
            PickBetterDiagnosticAxis(ref bestDiag, evalDiagPos);
            PickBetterDiagnosticAxis(ref bestDiag, evalDiagNeg);
            PickBetterDiagnosticAxis(ref bestDiag, eval2D);
            LastDiagnostics = CreateDiagnostics(bestDiag, bestDiag.FailureFlags, passedOverride: false);
            return new CursorShakeSample(CursorShakeEvent.None, 0.0);
        }

        // 铁律：已消费过的历史折返绝不允许再次触发或保活
        if (best.LastReversalSeq <= _lastConsumedReversalSeq)
        {
            LastDiagnostics = CreateDiagnostics(best, CursorShakeFailureFlags.AlreadyConsumed, passedOverride: false);
            return new CursorShakeSample(CursorShakeEvent.None, 0.0);
        }

        _prevConsumedReversalSeq = _lastConsumedReversalSeq;
        _lastConsumedReversalSeq = best.LastReversalSeq;
        _prevConfirmedReversalMs = _lastConfirmedReversalMs;
        _lastConfirmedReversalMs = timestampMs;

        double distRatio = best.OscillationDistance / Math.Max(1.0, _parameters.MinOscillationDistance);
        double speedRatio = best.SpeedPerSecond / Math.Max(1.0, _parameters.MinOscillationSpeed);
        double revBonus = Math.Max(0, best.Reversals - _parameters.RequiredReversals) * 0.15;
        double intensity = Math.Clamp(
            0.45 + Math.Max(0.0, distRatio - 1.0) * 0.35 + Math.Max(0.0, speedRatio - 1.0) * 0.25 + revBonus,
            0.35,
            1.0);
        LastShakeIntensity = intensity;
        LastDiagnostics = CreateDiagnostics(best, CursorShakeFailureFlags.None, passedOverride: true);

        return new CursorShakeSample(
            isCurrentlyActive ? CursorShakeEvent.KeepAlive : CursorShakeEvent.Triggered,
            intensity);
    }

    /// <summary>
    /// 当触发因瞬时状态（如 Windows 键入时自动隐藏指针尚未恢复）被延迟时，回滚本次消费标记，
    /// 使下一帧指针显现后立刻触发而无需重新晃满一整轮。
    /// </summary>
    public void RollbackLastConsume()
    {
        _lastConsumedReversalSeq = _prevConsumedReversalSeq;
        _lastConfirmedReversalMs = _prevConfirmedReversalMs;
    }

    /// <summary>
    /// 判断用户是否已停晃并开始低速平稳地向目标按钮瞄准移动：
    /// 必须同时满足：距最近有效晃动折返 >= 140ms（绝不在晃动波峰误缩）+ 最近 120ms 存在单向平稳低速位移。
    /// </summary>
    public bool IsRecentMotionCalm(long nowMs)
    {
        if (_lastConfirmedReversalMs != long.MinValue && nowMs - _lastConfirmedReversalMs < 140)
            return false;

        long minTs = nowMs - 120;
        double sumDx = 0.0;
        double sumDy = 0.0;
        double pathLen = 0.0;
        int sampleCount = 0;
        long oldestTs = long.MaxValue;
        long newestTs = long.MinValue;

        for (int i = _samples.Count - 1; i >= 0; i--)
        {
            MoveSample s = _samples[i];
            if (s.EndTimestampMs < minTs)
                break;

            sumDx += s.Dx;
            sumDy += s.Dy;
            pathLen += double.Hypot(s.Dx, s.Dy);
            sampleCount++;
            if (s.StartTimestampMs < oldestTs) oldestTs = s.StartTimestampMs;
            if (s.EndTimestampMs > newestTs) newestTs = s.EndTimestampMs;
        }

        if (sampleCount < 2 || pathLen < 12.0)
            return false;

        long spanMs = newestTs - oldestTs;
        if (spanMs < 30)
            return false;

        double netDisp = double.Hypot(sumDx, sumDy);
        if (netDisp < pathLen * 0.80)
            return false;

        double speedPerSec = pathLen * 1000.0 / Math.Clamp(spanMs, 30.0, 120.0);
        return speedPerSec <= 550.0;
    }

    public void NotifyShrinkCompleted(long timestampMs, int cooldownMs = DefaultCooldownMs)
    {
        ClearSamples();
        _cooldownUntilMs = timestampMs + Math.Max(0, cooldownMs);
    }

    public void DiscardSamples()
    {
        ClearSamples();
    }

    public void Reset()
    {
        ClearSamples();
        _cooldownUntilMs = long.MinValue;
        _lastTimestampMs = long.MinValue;
    }

    private void ClearSamples()
    {
        if (_samples.Count > 0)
        {
            _samples.Clear();
        }
        _lastConsumedReversalSeq = 0;
        _prevConsumedReversalSeq = 0;
        _lastConfirmedReversalMs = long.MinValue;
        _prevConfirmedReversalMs = long.MinValue;
        LastShakeIntensity = 0.0;
        LastDiagnostics = default;
    }

    private void AppendOrCoalesceSample(long timestampMs, int dx, int dy)
    {
        long seq = ++_nextSeq;
        if (_samples.Count > 0)
        {
            MoveSample last = _samples[^1];
            bool sameTimeBucket = timestampMs - last.StartTimestampMs < CoalesceBucketMs;
            // 严禁跨主方向反转合并（防快速折返抵消），同时容忍 4000Hz/8000Hz 副轴 ±2px 传感器微颤防合桶碎片化
            long dot = (long)last.Dx * dx + (long)last.Dy * dy;
            bool xCompatible = (long)last.Dx * dx >= 0 || Math.Abs(dx) <= 2 || Math.Abs(last.Dx) <= 2;
            bool yCompatible = (long)last.Dy * dy >= 0 || Math.Abs(dy) <= 2 || Math.Abs(last.Dy) <= 2;
            bool sameDirection = dot >= 0 && xCompatible && yCompatible;
            if (sameTimeBucket && sameDirection)
            {
                _samples[^1] = new MoveSample(
                    last.StartTimestampMs,
                    timestampMs,
                    seq,
                    last.Dx + dx,
                    last.Dy + dy);
                return;
            }
        }

        _samples.Add(new MoveSample(timestampMs, timestampMs, seq, dx, dy));
    }

    private void TrimExpiredSamples(long nowMs)
    {
        long minTimestamp = nowMs - _parameters.WindowMs;
        int expiredCount = 0;
        while (expiredCount < _samples.Count && _samples[expiredCount].EndTimestampMs < minTimestamp)
        {
            expiredCount++;
        }

        if (expiredCount > 0)
        {
            _samples.RemoveRange(0, expiredCount);
        }
    }

    private AxisEvaluation EvaluateAxis(AxisKind axis, double minSegmentDistance, int maxGapMs)
    {
        double pos = 0.0;
        double minPos = 0.0;
        double maxPos = 0.0;
        int confirmedDir = 0;
        double strokeStart = 0.0;
        double extreme = 0.0;
        long extremeMs = long.MinValue;
        long leaveExtremeMs = long.MinValue;
        long firstPeakMs = long.MinValue;
        double postPeakDist = 0.0;
        int reversals = 0;
        double posDist = 0.0;
        double negDist = 0.0;
        long lastReversalSeq = 0;

        long prevSampleEndMs = long.MinValue;
        long prevAxisSampleEndMs = long.MinValue;
        long chainStartMs = long.MinValue;
        long chainEndMs = long.MinValue;

        for (int i = 0; i < _samples.Count; i++)
        {
            MoveSample sample = _samples[i];

            if (prevSampleEndMs != long.MinValue && sample.StartTimestampMs - prevSampleEndMs > maxGapMs)
            {
                pos = 0.0;
                minPos = 0.0;
                maxPos = 0.0;
                confirmedDir = 0;
                strokeStart = 0.0;
                extreme = 0.0;
                extremeMs = long.MinValue;
                leaveExtremeMs = long.MinValue;
                firstPeakMs = long.MinValue;
                postPeakDist = 0.0;
                reversals = 0;
                posDist = 0.0;
                negDist = 0.0;
                lastReversalSeq = 0;
                prevAxisSampleEndMs = long.MinValue;
                chainStartMs = long.MinValue;
                chainEndMs = long.MinValue;
            }
            prevSampleEndMs = sample.EndTimestampMs;

            double d = axis switch
            {
                AxisKind.X => sample.Dx,
                AxisKind.Y => sample.Dy,
                AxisKind.DiagPos => (sample.Dx + sample.Dy) * InvSqrt2,
                _ => (sample.Dx - sample.Dy) * InvSqrt2
            };

            if (Math.Abs(d) < 1e-6)
                continue;

            long axisGapMs = prevAxisSampleEndMs != long.MinValue
                ? sample.StartTimestampMs - prevAxisSampleEndMs
                : 0;
            prevAxisSampleEndMs = sample.EndTimestampMs;

            if (chainStartMs == long.MinValue)
            {
                chainStartMs = sample.StartTimestampMs;
            }
            chainEndMs = sample.EndTimestampMs;

            pos += d;

            if (confirmedDir == 0)
            {
                if (pos < minPos) minPos = pos;
                if (pos > maxPos) maxPos = pos;

                if (pos - minPos >= minSegmentDistance)
                {
                    confirmedDir = 1;
                    strokeStart = minPos;
                    extreme = pos;
                    extremeMs = sample.EndTimestampMs;
                    leaveExtremeMs = long.MinValue;
                }
                else if (maxPos - pos >= minSegmentDistance)
                {
                    confirmedDir = -1;
                    strokeStart = maxPos;
                    extreme = pos;
                    extremeMs = sample.EndTimestampMs;
                    leaveExtremeMs = long.MinValue;
                }
            }
            else if (confirmedDir > 0)
            {
                if (pos > extreme)
                {
                    extreme = pos;
                    extremeMs = sample.EndTimestampMs;
                    leaveExtremeMs = long.MinValue;
                }
                else
                {
                    double retraceBefore = extreme - (pos - d);
                    double retrace = extreme - pos;
                    // 若到达极值后先有轻微手部停稳微颤再短暂停顿（<= maxGapMs），重新起晃时重锚离峰时刻，防止停顿稀释爆发速度
                    if (leaveExtremeMs != long.MinValue &&
                        d < 0 &&
                        retraceBefore <= LeaveResetJitterThreshold &&
                        axisGapMs >= LeaveResetPauseMs)
                    {
                        leaveExtremeMs = sample.StartTimestampMs;
                    }

                    if (retrace >= minSegmentDistance)
                    {
                        double finishedLen = extreme - strokeStart;
                        posDist += finishedLen;
                        if (reversals == 0)
                        {
                            firstPeakMs = leaveExtremeMs != long.MinValue
                                ? leaveExtremeMs
                                : (extremeMs != long.MinValue ? extremeMs : sample.StartTimestampMs);
                        }
                        else
                        {
                            postPeakDist += finishedLen;
                        }

                        reversals++;
                        lastReversalSeq = sample.Seq;
                        confirmedDir = -1;
                        strokeStart = extreme;
                        extreme = pos;
                        extremeMs = sample.EndTimestampMs;
                        leaveExtremeMs = long.MinValue;
                    }
                    else if (d < 0 && leaveExtremeMs == long.MinValue)
                    {
                        leaveExtremeMs = sample.StartTimestampMs;
                    }
                }
            }
            else
            {
                if (pos < extreme)
                {
                    extreme = pos;
                    extremeMs = sample.EndTimestampMs;
                    leaveExtremeMs = long.MinValue;
                }
                else
                {
                    double retraceBefore = (pos - d) - extreme;
                    double retrace = pos - extreme;
                    if (leaveExtremeMs != long.MinValue &&
                        d > 0 &&
                        retraceBefore <= LeaveResetJitterThreshold &&
                        axisGapMs >= LeaveResetPauseMs)
                    {
                        leaveExtremeMs = sample.StartTimestampMs;
                    }

                    if (retrace >= minSegmentDistance)
                    {
                        double finishedLen = strokeStart - extreme;
                        negDist += finishedLen;
                        if (reversals == 0)
                        {
                            firstPeakMs = leaveExtremeMs != long.MinValue
                                ? leaveExtremeMs
                                : (extremeMs != long.MinValue ? extremeMs : sample.StartTimestampMs);
                        }
                        else
                        {
                            postPeakDist += finishedLen;
                        }

                        reversals++;
                        lastReversalSeq = sample.Seq;
                        confirmedDir = 1;
                        strokeStart = extreme;
                        extreme = pos;
                        extremeMs = sample.EndTimestampMs;
                        leaveExtremeMs = long.MinValue;
                    }
                    else if (d > 0 && leaveExtremeMs == long.MinValue)
                    {
                        leaveExtremeMs = sample.StartTimestampMs;
                    }
                }
            }
        }

        if (confirmedDir > 0)
        {
            double tail = Math.Max(0.0, extreme - strokeStart);
            posDist += tail;
            if (reversals > 0) postPeakDist += tail;
        }
        else if (confirmedDir < 0)
        {
            double tail = Math.Max(0.0, strokeStart - extreme);
            negDist += tail;
            if (reversals > 0) postPeakDist += tail;
        }

        double totalDistance = posDist + negDist;
        double oscillationDistance = 2.0 * Math.Min(posDist, negDist);
        double speedPerSecond;
        if (firstPeakMs != long.MinValue && reversals > 0)
        {
            long postPeakSpanMs = Math.Max(60, chainEndMs - firstPeakMs);
            double balancedPostPeak = Math.Min(postPeakDist, oscillationDistance);
            speedPerSecond = balancedPostPeak * 1000.0 / postPeakSpanMs;
        }
        else
        {
            long activeSpanMs = chainStartMs == long.MinValue
                ? 60
                : Math.Max(60, chainEndMs - chainStartMs);
            speedPerSecond = oscillationDistance * 1000.0 / activeSpanMs;
        }

        // 高能量快晃直通判定（仅 Normal/Low，严禁放宽至 < 3 次折返）：
        // 真实“左右快晃两下”（4 段 = 3 次折返）若振幅达 2.0x、速度达 2.2x 且往返对称度 >= 0.55，
        // 属于极其明确的刻意晃动（远高于日常办公 3 折返上限），无需再多甩半下即可首晃即出。
        bool fastPathPassed =
            _parameters.RequiredReversals >= 4 &&
            reversals >= _parameters.RequiredReversals - 1 &&
            oscillationDistance >= _parameters.MinOscillationDistance * HighEnergyFastPathOscMultiplier &&
            totalDistance >= _parameters.MinTotalDistance &&
            speedPerSecond >= _parameters.MinOscillationSpeed * HighEnergyFastPathSpeedMultiplier &&
            totalDistance > 1e-3 &&
            oscillationDistance >= totalDistance * HighEnergyFastPathMinSymmetry;

        CursorShakeFailureFlags failureFlags = CursorShakeFailureFlags.None;
        if (!fastPathPassed)
        {
            if (reversals < _parameters.RequiredReversals)
                failureFlags |= CursorShakeFailureFlags.ReversalsTooFew;
            if (oscillationDistance < _parameters.MinOscillationDistance)
                failureFlags |= CursorShakeFailureFlags.OscillationDistanceTooShort;
            if (totalDistance < _parameters.MinTotalDistance)
                failureFlags |= CursorShakeFailureFlags.TotalDistanceTooShort;
            if (speedPerSecond < _parameters.MinOscillationSpeed)
                failureFlags |= CursorShakeFailureFlags.SpeedTooLow;
        }

        bool passed = fastPathPassed || failureFlags == CursorShakeFailureFlags.None;

        return new AxisEvaluation(
            (int)axis,
            passed,
            reversals,
            oscillationDistance,
            totalDistance,
            speedPerSecond,
            lastReversalSeq,
            failureFlags);
    }

    /// <summary>
    /// 360° 各向同性路径曲折度（L / 包围盒对角线）互补评估：
    /// 覆盖画圈、椭圆、8 字形等不规则手腕晃动，且平滑画圈时参考方向仅在真正 >110° 反转时翻转，绝不随切线漂移。
    /// </summary>
    private AxisEvaluation EvaluateTortuosity2D(int maxGapMs)
    {
        double minSeg2D = Math.Ceiling(_parameters.MinSegmentDistance * DiagonalSegmentMultiplier);
        double px = 0.0;
        double py = 0.0;
        double minX = 0.0;
        double maxX = 0.0;
        double minY = 0.0;
        double maxY = 0.0;
        double pathLen = 0.0;

        double chunkDx = 0.0;
        double chunkDy = 0.0;
        bool hasRefDir = false;
        double refDirX = 0.0;
        double refDirY = 0.0;
        int turns = 0;
        long lastTurnSeq = 0;
        long firstTurnMs = long.MinValue;
        double postTurnPath = 0.0;

        long prevSampleEndMs = long.MinValue;
        long chainStartMs = long.MinValue;
        long chainEndMs = long.MinValue;

        for (int i = 0; i < _samples.Count; i++)
        {
            MoveSample sample = _samples[i];

            if (prevSampleEndMs != long.MinValue && sample.StartTimestampMs - prevSampleEndMs > maxGapMs)
            {
                px = 0.0;
                py = 0.0;
                minX = 0.0;
                maxX = 0.0;
                minY = 0.0;
                maxY = 0.0;
                pathLen = 0.0;
                chunkDx = 0.0;
                chunkDy = 0.0;
                hasRefDir = false;
                refDirX = 0.0;
                refDirY = 0.0;
                turns = 0;
                lastTurnSeq = 0;
                firstTurnMs = long.MinValue;
                postTurnPath = 0.0;
                chainStartMs = long.MinValue;
                chainEndMs = long.MinValue;
            }
            prevSampleEndMs = sample.EndTimestampMs;

            double stepLen = double.Hypot(sample.Dx, sample.Dy);
            if (stepLen < 1e-6)
                continue;

            if (chainStartMs == long.MinValue)
                chainStartMs = sample.StartTimestampMs;
            chainEndMs = sample.EndTimestampMs;

            px += sample.Dx;
            py += sample.Dy;
            if (px < minX) minX = px;
            if (px > maxX) maxX = px;
            if (py < minY) minY = py;
            if (py > maxY) maxY = py;

            pathLen += stepLen;
            if (turns > 0)
                postTurnPath += stepLen;

            chunkDx += sample.Dx;
            chunkDy += sample.Dy;
            double chunkLen = double.Hypot(chunkDx, chunkDy);
            if (chunkLen >= minSeg2D)
            {
                double ux = chunkDx / chunkLen;
                double uy = chunkDy / chunkLen;
                if (!hasRefDir)
                {
                    hasRefDir = true;
                    refDirX = ux;
                    refDirY = uy;
                }
                else
                {
                    double dot = ux * refDirX + uy * refDirY;
                    if (dot < -0.35)
                    {
                        if (turns == 0)
                            firstTurnMs = sample.StartTimestampMs;
                        turns++;
                        lastTurnSeq = sample.Seq;
                        refDirX = ux;
                        refDirY = uy;
                    }
                }

                chunkDx = 0.0;
                chunkDy = 0.0;
            }
        }

        double diag = double.Hypot(maxX - minX, maxY - minY);
        double tortuosity = diag > 1e-3 ? pathLen / diag : 0.0;
        double effectiveOsc = Math.Max(0.0, pathLen - diag);
        long activeSpanMs = chainStartMs == long.MinValue
            ? 60
            : Math.Max(60, chainEndMs - chainStartMs);
        double fullSpeed = effectiveOsc * 1000.0 / activeSpanMs;
        double postTurnSpeed = 0.0;
        if (firstTurnMs != long.MinValue && turns > 0)
        {
            long postSpan = Math.Max(60, chainEndMs - firstTurnMs);
            postTurnSpeed = Math.Min(postTurnPath, effectiveOsc) * 1000.0 / postSpan;
        }
        double speedPerSecond = Math.Max(fullSpeed, postTurnSpeed);

        CursorShakeFailureFlags failureFlags = CursorShakeFailureFlags.None;
        if (turns < _parameters.RequiredReversals)
            failureFlags |= CursorShakeFailureFlags.ReversalsTooFew;
        if (effectiveOsc < _parameters.MinOscillationDistance)
            failureFlags |= CursorShakeFailureFlags.OscillationDistanceTooShort;
        if (pathLen < _parameters.MinTotalDistance)
            failureFlags |= CursorShakeFailureFlags.TotalDistanceTooShort;
        if (speedPerSecond < _parameters.MinOscillationSpeed)
            failureFlags |= CursorShakeFailureFlags.SpeedTooLow;
        if (diag < _parameters.MinSegmentDistance * 1.4 || tortuosity < _parameters.RequiredReversals * 0.95)
            failureFlags |= CursorShakeFailureFlags.TortuosityTooLow;

        bool passed = failureFlags == CursorShakeFailureFlags.None;

        return new AxisEvaluation(
            4,
            passed,
            turns,
            effectiveOsc,
            pathLen,
            speedPerSecond,
            lastTurnSeq,
            failureFlags);
    }

    private CursorShakeDiagnostics CreateDiagnostics(
        in AxisEvaluation eval,
        CursorShakeFailureFlags failureFlags,
        bool passedOverride) =>
        new(
            eval.AxisId,
            passedOverride,
            eval.Reversals,
            _parameters.RequiredReversals,
            eval.OscillationDistance,
            _parameters.MinOscillationDistance,
            eval.TotalDistance,
            _parameters.MinTotalDistance,
            eval.SpeedPerSecond,
            _parameters.MinOscillationSpeed,
            eval.LastReversalSeq,
            failureFlags);

    private static void PickBetterPassingAxis(ref AxisEvaluation best, AxisEvaluation candidate)
    {
        if (!candidate.Passed)
            return;

        if (!best.Passed ||
            candidate.LastReversalSeq > best.LastReversalSeq ||
            (candidate.LastReversalSeq == best.LastReversalSeq &&
             candidate.OscillationDistance > best.OscillationDistance))
        {
            best = candidate;
        }
    }

    private static void PickBetterDiagnosticAxis(ref AxisEvaluation best, AxisEvaluation candidate)
    {
        if (candidate.Reversals != best.Reversals)
        {
            if (candidate.Reversals > best.Reversals)
            {
                best = candidate;
            }
            return;
        }

        if (Math.Abs(candidate.OscillationDistance - best.OscillationDistance) > 0.5)
        {
            if (candidate.OscillationDistance > best.OscillationDistance)
            {
                best = candidate;
            }
            return;
        }

        if (candidate.SpeedPerSecond > best.SpeedPerSecond)
        {
            best = candidate;
        }
    }

    private static CursorShakeSensitivity NormalizeSensitivity(CursorShakeSensitivity value) =>
        Enum.IsDefined(value) ? value : CursorShakeSensitivity.Normal;
}

/// <summary>
/// macOS 级连续能量比例放大 + 闭式解析临界阻尼弹簧动画器（零 UI 依赖，任意帧率无条件稳定）：
/// - 轻晃达门槛即按比例放大给足视觉反馈，持续/用力晃动通过解析弹簧丝滑推满至 TargetScale；
/// - 检测到平稳瞄准移动时（NotifyCalmMotion）在满足最短可视时长后提前柔和收拢，不挡按钮；
/// - 点击鼠标立即 110ms 快收，缩回中途再晃动平滑承接当前缩放与透明度零闪烁反弹。
/// </summary>
public sealed class CursorMagnifierAnimator
{
    public const double MinScale = 2.0;
    public const double MaxScale = 6.0;
    public const double DefaultScale = 4.0;

    public const int ExpandDurationMs = 150;
    public const int HoldDurationMs = 300;
    public const int NormalShrinkDurationMs = 220;
    public const int ClickShrinkDurationMs = 110;
    public const int CalmMotionMinVisibleMs = 160;
    public const int CalmMotionGraceMs = 90;

    private const double ExpandSpringOmega = 24.0;
    private const double HoldSpringOmega = 28.0;

    private double _targetScale = DefaultScale;
    private double _activeTargetScale = DefaultScale;
    private CursorMagnifierPhase _phase = CursorMagnifierPhase.Hidden;
    private long _phaseStartMs;
    private long _sessionStartMs;
    private long _lastUpdateMs;
    private long _holdUntilMs;
    private double _transitionStartScale = 1.0;
    private double _currentScale = 1.0;
    private double _scaleVelocity;
    private double _transitionStartOpacity;
    private double _shrinkStartOpacity = 1.0;
    private double _currentOpacity;
    private int _shrinkDurationMs = NormalShrinkDurationMs;

    public CursorMagnifierPhase Phase => _phase;
    public double CurrentScale => _currentScale;
    public double ActiveTargetScale => _activeTargetScale;
    public double CurrentOpacity => _currentOpacity;
    public long HoldUntilMs => _holdUntilMs;
    public bool IsVisible => _phase != CursorMagnifierPhase.Hidden;
    public bool IsAcceptingKeepAlive => _phase is CursorMagnifierPhase.Expanding or CursorMagnifierPhase.Holding;

    public double TargetScale
    {
        get => _targetScale;
        set
        {
            _targetScale = ClampScale(value);
            if (_phase == CursorMagnifierPhase.Hidden)
            {
                _activeTargetScale = _targetScale;
            }
            else if (_activeTargetScale > _targetScale)
            {
                _activeTargetScale = _targetScale;
            }
        }
    }

    public static double ClampScale(double scale)
    {
        if (!double.IsFinite(scale))
            return DefaultScale;
        return Math.Clamp(scale, MinScale, MaxScale);
    }

    /// <summary>
    /// 兼容旧签名：满强度（intensity = 1.0）触发晃动放大。
    /// </summary>
    public void TriggerShake(long nowMs) => TriggerShake(nowMs, intensity: 1.0);

    /// <summary>
    /// 按连续晃动强度 [0, 1] 触发比例放大（若正在缩回则从当前缩放与透明度平滑反向弹起）。
    /// </summary>
    public void TriggerShake(long nowMs, double intensity)
    {
        if (_phase is CursorMagnifierPhase.Expanding or CursorMagnifierPhase.Holding)
        {
            ExtendHold(nowMs, intensity);
            return;
        }

        if (_phase == CursorMagnifierPhase.Shrinking)
        {
            CursorMagnifierFrame currentShrink = EvaluateShrinkingFrame(nowMs);
            if (currentShrink.Phase == CursorMagnifierPhase.Hidden)
            {
                _transitionStartScale = 1.0;
                _transitionStartOpacity = 0.0;
            }
            else
            {
                _transitionStartScale = Math.Max(1.0, currentShrink.Scale);
                _transitionStartOpacity = Math.Clamp(currentShrink.Opacity, 0.0, 1.0);
            }
        }
        else
        {
            _transitionStartScale = 1.0;
            _transitionStartOpacity = 0.0;
        }

        _activeTargetScale = ComputeProportionalScale(intensity);
        _currentScale = _transitionStartScale;
        _scaleVelocity = 0.0;
        _currentOpacity = _transitionStartOpacity;
        _phaseStartMs = nowMs;
        _sessionStartMs = nowMs;
        _lastUpdateMs = nowMs;
        _holdUntilMs = Math.Max(nowMs + HoldDurationMs, nowMs + ExpandDurationMs);
        _phase = CursorMagnifierPhase.Expanding;
    }

    /// <summary>
    /// 兼容旧签名：满强度续期保活。
    /// </summary>
    public void ExtendHold(long nowMs) => ExtendHold(nowMs, intensity: 1.0);

    /// <summary>
    /// 持续晃动期间刷新保活截止时间，并在晃动更剧烈时连续抬升目标缩放倍数直至 TargetScale。
    /// </summary>
    public void ExtendHold(long nowMs, double intensity)
    {
        if (_phase == CursorMagnifierPhase.Hidden)
            return;

        long targetHoldUntil = nowMs + HoldDurationMs;
        if (_phase == CursorMagnifierPhase.Expanding)
        {
            targetHoldUntil = Math.Max(targetHoldUntil, _phaseStartMs + ExpandDurationMs);
        }

        if (targetHoldUntil > _holdUntilMs)
        {
            _holdUntilMs = targetHoldUntil;
        }

        double desired = ComputeProportionalScale(intensity);
        if (desired > _activeTargetScale)
        {
            _activeTargetScale = desired;
        }
    }

    /// <summary>
    /// 用户停晃并开始低速平稳瞄准目标时，在保护最短可视时长后提前柔和收拢，不挡视线。
    /// </summary>
    public void NotifyCalmMotion(long nowMs)
    {
        if (_phase != CursorMagnifierPhase.Holding)
            return;

        if (nowMs - _sessionStartMs < CalmMotionMinVisibleMs)
            return;

        long calmDeadline = nowMs + CalmMotionGraceMs;
        if (calmDeadline < _holdUntilMs)
        {
            _holdUntilMs = calmDeadline;
        }
    }

    public void TriggerClickShrink(long nowMs) => BeginShrink(nowMs, ClickShrinkDurationMs);

    public void TriggerNormalShrink(long nowMs) => BeginShrink(nowMs, NormalShrinkDurationMs);

    /// <summary>
    /// 浮层线程真正开始渲染首帧时调用：仅针对从 Hidden 态冷起的会话重锚起始时间戳，
    /// 避免跨线程投递延迟导致首帧跳过 1x 生长过程直接瞬移弹出。
    /// </summary>
    public void AnchorSessionStart(long nowMs)
    {
        if (_phase == CursorMagnifierPhase.Expanding &&
            _transitionStartScale <= 1.001 &&
            _transitionStartOpacity <= 0.001)
        {
            _phaseStartMs = nowMs;
            _sessionStartMs = nowMs;
            _lastUpdateMs = nowMs;
            _holdUntilMs = Math.Max(nowMs + HoldDurationMs, nowMs + ExpandDurationMs);
        }
    }

    public void HideImmediate()
    {
        _phase = CursorMagnifierPhase.Hidden;
        _activeTargetScale = _targetScale;
        _currentScale = 1.0;
        _transitionStartScale = 1.0;
        _scaleVelocity = 0.0;
        _currentOpacity = 0.0;
        _transitionStartOpacity = 0.0;
        _shrinkStartOpacity = 1.0;
        _holdUntilMs = 0;
        _phaseStartMs = 0;
        _sessionStartMs = 0;
        _lastUpdateMs = 0;
    }

    public CursorMagnifierFrame Update(long nowMs)
    {
        if (_phase == CursorMagnifierPhase.Hidden)
        {
            return new CursorMagnifierFrame(CursorMagnifierPhase.Hidden, 1.0, 0.0, JustHidden: false);
        }

        if (_phase == CursorMagnifierPhase.Expanding)
        {
            double elapsed = Math.Max(0, nowMs - _phaseStartMs);
            double dtSec = Math.Clamp((nowMs - _lastUpdateMs) / 1000.0, 0.0, 1.0);
            _lastUpdateMs = nowMs;

            if (elapsed >= ExpandDurationMs)
            {
                if (dtSec >= ExpandDurationMs / 1000.0 || Math.Abs(_currentScale - _activeTargetScale) < 0.02)
                {
                    _currentScale = _activeTargetScale;
                    _scaleVelocity = 0.0;
                }
                else
                {
                    StepCriticallyDampedSpring(ref _currentScale, ref _scaleVelocity, _activeTargetScale, ExpandSpringOmega, dtSec);
                    _currentScale = Math.Max(1.0, _currentScale);
                }

                _currentOpacity = 1.0;
                _phase = CursorMagnifierPhase.Holding;
                if (nowMs >= _holdUntilMs)
                {
                    BeginShrink(_holdUntilMs, NormalShrinkDurationMs);
                    return EvaluateShrinkingFrame(nowMs);
                }
                return new CursorMagnifierFrame(CursorMagnifierPhase.Holding, _currentScale, 1.0, JustHidden: false);
            }

            if (dtSec > 0.0)
            {
                StepCriticallyDampedSpring(ref _currentScale, ref _scaleVelocity, _activeTargetScale, ExpandSpringOmega, dtSec);
                _currentScale = Math.Max(1.0, _currentScale);
            }

            double t = elapsed / ExpandDurationMs;
            double fadeProgress = t < 0.25 ? t / 0.25 : 1.0;
            _currentOpacity = Math.Clamp(_transitionStartOpacity + (1.0 - _transitionStartOpacity) * fadeProgress, 0.0, 1.0);
            return new CursorMagnifierFrame(CursorMagnifierPhase.Expanding, _currentScale, _currentOpacity, JustHidden: false);
        }

        if (_phase == CursorMagnifierPhase.Holding)
        {
            double dtSec = Math.Clamp((nowMs - _lastUpdateMs) / 1000.0, 0.0, 1.0);
            _lastUpdateMs = nowMs;

            if (dtSec > 0.0)
            {
                if (dtSec >= 0.15)
                {
                    _currentScale = _activeTargetScale;
                    _scaleVelocity = 0.0;
                }
                else
                {
                    StepCriticallyDampedSpring(ref _currentScale, ref _scaleVelocity, _activeTargetScale, HoldSpringOmega, dtSec);
                    _currentScale = Math.Max(1.0, _currentScale);
                }
            }

            _currentOpacity = 1.0;
            if (nowMs >= _holdUntilMs)
            {
                BeginShrink(_holdUntilMs, NormalShrinkDurationMs);
                return EvaluateShrinkingFrame(nowMs);
            }
            return new CursorMagnifierFrame(CursorMagnifierPhase.Holding, _currentScale, 1.0, JustHidden: false);
        }

        return EvaluateShrinkingFrame(nowMs);
    }

    private double ComputeProportionalScale(double intensity)
    {
        double clamped = double.IsFinite(intensity) ? Math.Clamp(intensity, 0.0, 1.0) : 1.0;
        double minActiveScale = Math.Min(_targetScale, Math.Max(MinScale, 1.0 + (_targetScale - 1.0) * 0.55));
        return minActiveScale + (_targetScale - minActiveScale) * clamped;
    }

    /// <summary>
    /// 闭式解析临界阻尼弹簧：任意 dt > 0 无条件稳定，支持 60Hz/144Hz/240Hz 与大跨度单测跳跃。
    /// </summary>
    private static void StepCriticallyDampedSpring(
        ref double value,
        ref double velocity,
        double target,
        double omegaRadPerSec,
        double dtSeconds)
    {
        if (dtSeconds <= 0.0)
            return;

        double delta = value - target;
        double exp = Math.Exp(-omegaRadPerSec * dtSeconds);
        double c2 = velocity + omegaRadPerSec * delta;
        value = target + (delta + c2 * dtSeconds) * exp;
        velocity = (c2 - omegaRadPerSec * (delta + c2 * dtSeconds)) * exp;

        if (Math.Abs(value - target) < 0.0005 && Math.Abs(velocity) < 0.005)
        {
            value = target;
            velocity = 0.0;
        }
    }

    private void BeginShrink(long nowMs, int durationMs)
    {
        if (_phase == CursorMagnifierPhase.Hidden)
            return;

        if (_phase == CursorMagnifierPhase.Shrinking)
        {
            if (durationMs < _shrinkDurationMs)
            {
                CursorMagnifierFrame cur = EvaluateShrinkingFrame(nowMs);
                if (cur.Phase == CursorMagnifierPhase.Hidden)
                    return;

                double currentElapsed = Math.Max(0, nowMs - _phaseStartMs);
                double remainingRatio = Math.Clamp(1.0 - currentElapsed / Math.Max(1, _shrinkDurationMs), 0.0, 1.0);
                int fasterDuration = Math.Max(30, (int)Math.Round(durationMs * remainingRatio));
                _transitionStartScale = Math.Max(1.0, cur.Scale);
                _shrinkStartOpacity = Math.Clamp(cur.Opacity, 0.0, 1.0);
                _phaseStartMs = nowMs;
                _shrinkDurationMs = fasterDuration;
            }
            return;
        }

        // 先按 nowMs 步进弹簧获取精确缩放值，杜绝点击中断时缩放跳变
        double dtSec = Math.Clamp((nowMs - _lastUpdateMs) / 1000.0, 0.0, 1.0);
        if (dtSec > 0.0)
        {
            double omega = _phase == CursorMagnifierPhase.Expanding ? ExpandSpringOmega : HoldSpringOmega;
            StepCriticallyDampedSpring(ref _currentScale, ref _scaleVelocity, _activeTargetScale, omega, dtSec);
        }

        _lastUpdateMs = nowMs;
        _scaleVelocity = 0.0;
        _transitionStartScale = Math.Max(1.0, _currentScale);
        _shrinkStartOpacity = Math.Clamp(_currentOpacity, 0.0, 1.0);
        _phaseStartMs = nowMs;
        _shrinkDurationMs = Math.Max(1, durationMs);
        _phase = CursorMagnifierPhase.Shrinking;
    }

    private CursorMagnifierFrame EvaluateShrinkingFrame(long nowMs)
    {
        double elapsed = Math.Max(0, nowMs - _phaseStartMs);
        if (elapsed >= _shrinkDurationMs)
        {
            _phase = CursorMagnifierPhase.Hidden;
            _activeTargetScale = _targetScale;
            _currentScale = 1.0;
            _transitionStartScale = 1.0;
            _scaleVelocity = 0.0;
            _currentOpacity = 0.0;
            _transitionStartOpacity = 0.0;
            _shrinkStartOpacity = 1.0;
            _holdUntilMs = 0;
            return new CursorMagnifierFrame(CursorMagnifierPhase.Hidden, 1.0, 0.0, JustHidden: true);
        }

        double t = elapsed / _shrinkDurationMs;
        double eased = EaseInOutCubic(t);
        _currentScale = _transitionStartScale + (1.0 - _transitionStartScale) * eased;
        // 若由半透明状态中断或升级缩回，则从当前透明度单调平滑淡出，绝不闪回 1.0
        double opacity = _shrinkStartOpacity < 0.999
            ? Math.Clamp(_shrinkStartOpacity * (1.0 - t), 0.0, 1.0)
            : (t < 0.65 ? 1.0 : Math.Clamp(1.0 - (t - 0.65) / 0.35, 0.0, 1.0));
        _currentOpacity = opacity;
        return new CursorMagnifierFrame(CursorMagnifierPhase.Shrinking, _currentScale, opacity, JustHidden: false);
    }

    private static double EaseInOutCubic(double t) =>
        t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;
}
