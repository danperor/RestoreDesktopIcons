using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 晃动判定参数配置：
/// 三档均遵循人手自然舒适的 83~90ms/段 晃动节奏，通过折返次数、单段幅度、真实往返振荡距离与最低速度严格单调区分灵敏度。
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
        // 高灵敏：3 次折返（4 段，~90ms/段），轻快一晃即出；
        // 收紧窗口至 360ms + 135ms 停顿断链 + 往返振荡距离与速度门控，防止日常慢速办公与平移后微调误触
        CursorShakeSensitivity.High => new CursorShakeParameters(
            WindowMs: 360,
            RequiredReversals: 3,
            MinSegmentDistance: 36,
            MinOscillationDistance: 300,
            MinTotalDistance: 320,
            MinOscillationSpeed: 950,
            MaxGapMs: 135),

        // 低灵敏：5 次折返（6 段，~83ms/段），时间窗 500ms 符合人手自然大幅甩动，不再要求极限 8Hz 手速；
        // 通过更大的单段幅度、往返振荡距离与速度门槛实现强防误触
        CursorShakeSensitivity.Low => new CursorShakeParameters(
            WindowMs: 500,
            RequiredReversals: 5,
            MinSegmentDistance: 54,
            MinOscillationDistance: 560,
            MinTotalDistance: 620,
            MinOscillationSpeed: 1250,
            MaxGapMs: 160),

        // 标准（推荐默认）：延续最顺手的 4 次折返（5 段，~86ms/段）手感
        _ => new CursorShakeParameters(
            WindowMs: 430,
            RequiredReversals: 4,
            MinSegmentDistance: 42,
            MinOscillationDistance: 380,
            MinTotalDistance: 460,
            MinOscillationSpeed: 1100,
            MaxGapMs: 150)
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

    /// <summary>
    /// 计算固定逻辑尺寸浮层窗口的左上角物理像素坐标，确保中心锚点 (130, 130) DIP 精确对齐真实光标尖端。
    /// </summary>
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
/// 晃动鼠标检测算法内核（零 Win32 / 零 UI 依赖）：
/// 1. 4ms 时间桶合桶：兼容 125Hz~8000Hz 鼠标，滤除单毫秒传感器毛刺并将滑动窗口长度稳定控制在 <= 130 项；
/// 2. 4 轴（0° / 90° / 45° / 135°）独立波峰波谷极值法（ZigZag）：全面支持水平、垂直、斜向及画圈晃动，
///    且绝不让不达标的副轴微抖抢占已达标主轴；
/// 3. 真实往返振荡距离 2 * Min(正行程, 负行程) + 速度门控 + 手部停顿断链：彻底免疫单向甩鼠标、平移后微调凑单与慢速办公操作。
/// </summary>
public sealed class CursorShakeDetector
{
    public const int DefaultCooldownMs = 180;
    private const int CoalesceBucketMs = 4;
    private const int KeepAliveMaxGapFloorMs = 220;
    private const double DiagonalSegmentMultiplier = 1.15;
    private const double InvSqrt2 = 0.7071067811865476;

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
        bool Passed,
        int Reversals,
        double OscillationDistance,
        double TotalDistance,
        double SpeedPerSecond,
        long LastReversalSeq);

    private readonly List<MoveSample> _samples = new(160);
    private CursorShakeSensitivity _sensitivity;
    private CursorShakeParameters _parameters;
    private long _nextSeq;
    private long _lastTimestampMs = long.MinValue;
    private long _lastConsumedReversalSeq;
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

    /// <summary>
    /// 当前窗口内已合桶的采样数量（供单元测试验证高频鼠标合桶上限）。
    /// </summary>
    internal int SampleBucketCount => _samples.Count;

    public bool IsInCooldown(long nowMs) => nowMs < _cooldownUntilMs;

    /// <summary>
    /// 输入一条相对鼠标位移样本，返回是否触发放大或续期保活。
    /// </summary>
    public CursorShakeEvent RecordMove(long timestampMs, int dx, int dy, bool isCurrentlyActive)
    {
        if (dx == 0 && dy == 0)
            return CursorShakeEvent.None;

        if (timestampMs < _lastTimestampMs)
        {
            Reset();
        }
        _lastTimestampMs = timestampMs;

        // 冷却期内丢弃尾震样本，防止缩回完成后惯性二次弹起
        if (!isCurrentlyActive && timestampMs < _cooldownUntilMs)
            return CursorShakeEvent.None;

        AppendOrCoalesceSample(timestampMs, dx, dy);
        TrimExpiredSamples(timestampMs);

        int effectiveMaxGapMs = isCurrentlyActive
            ? Math.Max(_parameters.MaxGapMs, KeepAliveMaxGapFloorMs)
            : _parameters.MaxGapMs;
        double orthoMinSeg = _parameters.MinSegmentDistance;
        double diagMinSeg = Math.Ceiling(_parameters.MinSegmentDistance * DiagonalSegmentMultiplier);

        AxisEvaluation best = default;
        PickBetterPassingAxis(ref best, EvaluateAxis(AxisKind.X, orthoMinSeg, effectiveMaxGapMs));
        PickBetterPassingAxis(ref best, EvaluateAxis(AxisKind.Y, orthoMinSeg, effectiveMaxGapMs));
        PickBetterPassingAxis(ref best, EvaluateAxis(AxisKind.DiagPos, diagMinSeg, effectiveMaxGapMs));
        PickBetterPassingAxis(ref best, EvaluateAxis(AxisKind.DiagNeg, diagMinSeg, effectiveMaxGapMs));

        if (!best.Passed)
            return CursorShakeEvent.None;

        // 铁律：已消费过的历史折返绝不允许再次触发或保活（防止刚进入缩回/点击快收后微移 1px 二次反弹）
        if (best.LastReversalSeq <= _lastConsumedReversalSeq)
            return CursorShakeEvent.None;

        _lastConsumedReversalSeq = best.LastReversalSeq;
        return isCurrentlyActive ? CursorShakeEvent.KeepAlive : CursorShakeEvent.Triggered;
    }

    /// <summary>
    /// 动画彻底缩回并隐藏后（或点击快收时）调用，清空残留样本并启动短暂冷却期。
    /// </summary>
    public void NotifyShrinkCompleted(long timestampMs, int cooldownMs = DefaultCooldownMs)
    {
        ClearSamples();
        _cooldownUntilMs = timestampMs + Math.Max(0, cooldownMs);
    }

    /// <summary>
    /// 丢弃当前滑动窗口内的历史位移样本（用于按键按住拖拽、避让拦截或进入缩回期时隔离脏样本）；
    /// 不清除已生效的冷却截止时间。
    /// </summary>
    public void DiscardSamples()
    {
        ClearSamples();
    }

    /// <summary>
    /// 完全重置内部状态（禁用、锁屏、休眠等场景使用）。
    /// </summary>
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
    }

    private void AppendOrCoalesceSample(long timestampMs, int dx, int dy)
    {
        long seq = ++_nextSeq;
        if (_samples.Count > 0)
        {
            MoveSample last = _samples[^1];
            if (timestampMs - last.StartTimestampMs < CoalesceBucketMs)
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
        int reversals = 0;
        double posDist = 0.0;
        double negDist = 0.0;
        long lastReversalSeq = 0;

        long prevSampleEndMs = long.MinValue;
        long chainStartMs = long.MinValue;
        long chainEndMs = long.MinValue;

        for (int i = 0; i < _samples.Count; i++)
        {
            MoveSample sample = _samples[i];

            // 手部停顿超过 maxGapMs 时断开前段动作链，避免慢速分段办公操作被拼成一次晃动
            if (prevSampleEndMs != long.MinValue && sample.StartTimestampMs - prevSampleEndMs > maxGapMs)
            {
                pos = 0.0;
                minPos = 0.0;
                maxPos = 0.0;
                confirmedDir = 0;
                strokeStart = 0.0;
                extreme = 0.0;
                reversals = 0;
                posDist = 0.0;
                negDist = 0.0;
                lastReversalSeq = 0;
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
                }
                else if (maxPos - pos >= minSegmentDistance)
                {
                    confirmedDir = -1;
                    strokeStart = maxPos;
                    extreme = pos;
                }
            }
            else if (confirmedDir > 0)
            {
                if (pos > extreme)
                {
                    extreme = pos;
                }
                else if (extreme - pos >= minSegmentDistance)
                {
                    posDist += extreme - strokeStart;
                    reversals++;
                    lastReversalSeq = sample.Seq;
                    confirmedDir = -1;
                    strokeStart = extreme;
                    extreme = pos;
                }
            }
            else
            {
                if (pos < extreme)
                {
                    extreme = pos;
                }
                else if (pos - extreme >= minSegmentDistance)
                {
                    negDist += strokeStart - extreme;
                    reversals++;
                    lastReversalSeq = sample.Seq;
                    confirmedDir = 1;
                    strokeStart = extreme;
                    extreme = pos;
                }
            }
        }

        // 计入当前末段已确认方向的有效行程
        if (confirmedDir > 0)
        {
            posDist += Math.Max(0.0, extreme - strokeStart);
        }
        else if (confirmedDir < 0)
        {
            negDist += Math.Max(0.0, strokeStart - extreme);
        }

        double totalDistance = posDist + negDist;
        // 真实往返振荡距离 = 总路程 - |净位移| = 2 * min(正向总行程, 负向总行程)，免疫单向大平移凑单
        double oscillationDistance = 2.0 * Math.Min(posDist, negDist);
        long activeSpanMs = chainStartMs == long.MinValue
            ? 60
            : Math.Max(60, chainEndMs - chainStartMs);
        double speedPerSecond = oscillationDistance * 1000.0 / activeSpanMs;

        bool passed =
            reversals >= _parameters.RequiredReversals &&
            oscillationDistance >= _parameters.MinOscillationDistance &&
            totalDistance >= _parameters.MinTotalDistance &&
            speedPerSecond >= _parameters.MinOscillationSpeed;

        return new AxisEvaluation(
            passed,
            reversals,
            oscillationDistance,
            totalDistance,
            speedPerSecond,
            lastReversalSeq);
    }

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

    private static CursorShakeSensitivity NormalizeSensitivity(CursorShakeSensitivity value) =>
        Enum.IsDefined(value) ? value : CursorShakeSensitivity.Normal;
}

/// <summary>
/// 光标放大定位纯时间戳动画状态机（零 UI 依赖）：
/// Hidden -> Expanding(150ms, 轻微弹性) -> Holding(保活 300ms) -> Shrinking(常规 220ms / 点击快收 110ms) -> Hidden。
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

    private double _targetScale = DefaultScale;
    private CursorMagnifierPhase _phase = CursorMagnifierPhase.Hidden;
    private long _phaseStartMs;
    private long _holdUntilMs;
    private double _transitionStartScale = 1.0;
    private double _currentScale = 1.0;
    private double _transitionStartOpacity;
    private double _currentOpacity;
    private int _shrinkDurationMs = NormalShrinkDurationMs;

    public CursorMagnifierPhase Phase => _phase;
    public double CurrentScale => _currentScale;
    public double CurrentOpacity => _currentOpacity;
    public long HoldUntilMs => _holdUntilMs;
    public bool IsVisible => _phase != CursorMagnifierPhase.Hidden;
    public bool IsAcceptingKeepAlive => _phase is CursorMagnifierPhase.Expanding or CursorMagnifierPhase.Holding;

    public double TargetScale
    {
        get => _targetScale;
        set => _targetScale = ClampScale(value);
    }

    public static double ClampScale(double scale)
    {
        if (!double.IsFinite(scale))
            return DefaultScale;
        return Math.Clamp(scale, MinScale, MaxScale);
    }

    /// <summary>
    /// 触发晃动放大（若正在缩回则从当前缩放比例平滑反向弹起）。
    /// </summary>
    public void TriggerShake(long nowMs)
    {
        if (_phase is CursorMagnifierPhase.Expanding or CursorMagnifierPhase.Holding)
        {
            ExtendHold(nowMs);
            return;
        }

        if (_phase == CursorMagnifierPhase.Shrinking)
        {
            // 先按 nowMs 评估当前精确缩回状态，反向弹起时连续承接缩放与透明度，避免闪灭 1 帧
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

        _currentScale = _transitionStartScale;
        _currentOpacity = _transitionStartOpacity;
        _phaseStartMs = nowMs;
        _holdUntilMs = Math.Max(nowMs + HoldDurationMs, nowMs + ExpandDurationMs);
        _phase = CursorMagnifierPhase.Expanding;
    }

    /// <summary>
    /// 持续晃动期间刷新保活截止时间。
    /// </summary>
    public void ExtendHold(long nowMs)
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
    }

    /// <summary>
    /// 点击鼠标按键时触发快速缩回（110ms），不遮挡后续操作。
    /// </summary>
    public void TriggerClickShrink(long nowMs) => BeginShrink(nowMs, ClickShrinkDurationMs);

    /// <summary>
    /// 避让条件命中时触发常规平滑缩回（220ms）。
    /// </summary>
    public void TriggerNormalShrink(long nowMs) => BeginShrink(nowMs, NormalShrinkDurationMs);

    /// <summary>
    /// 锁屏/隐私遮罩/休眠/退出时立即复位隐藏。
    /// </summary>
    public void HideImmediate()
    {
        _phase = CursorMagnifierPhase.Hidden;
        _currentScale = 1.0;
        _transitionStartScale = 1.0;
        _currentOpacity = 0.0;
        _transitionStartOpacity = 0.0;
        _holdUntilMs = 0;
        _phaseStartMs = 0;
    }

    /// <summary>
    /// 按当前单调时间戳步进并返回渲染帧参数。
    /// </summary>
    public CursorMagnifierFrame Update(long nowMs)
    {
        if (_phase == CursorMagnifierPhase.Hidden)
        {
            return new CursorMagnifierFrame(CursorMagnifierPhase.Hidden, 1.0, 0.0, JustHidden: false);
        }

        if (_phase == CursorMagnifierPhase.Expanding)
        {
            double elapsed = Math.Max(0, nowMs - _phaseStartMs);
            if (elapsed >= ExpandDurationMs)
            {
                _currentScale = _targetScale;
                _currentOpacity = 1.0;
                _phase = CursorMagnifierPhase.Holding;
                if (nowMs >= _holdUntilMs)
                {
                    BeginShrink(_holdUntilMs, NormalShrinkDurationMs);
                    return EvaluateShrinkingFrame(nowMs);
                }
                return new CursorMagnifierFrame(CursorMagnifierPhase.Holding, _currentScale, 1.0, JustHidden: false);
            }

            double t = elapsed / ExpandDurationMs;
            double eased = EaseOutSubtleBack(t);
            _currentScale = Math.Max(1.0, _transitionStartScale + (_targetScale - _transitionStartScale) * eased);
            double fadeProgress = t < 0.25 ? t / 0.25 : 1.0;
            _currentOpacity = Math.Clamp(_transitionStartOpacity + (1.0 - _transitionStartOpacity) * fadeProgress, 0.0, 1.0);
            return new CursorMagnifierFrame(CursorMagnifierPhase.Expanding, _currentScale, _currentOpacity, JustHidden: false);
        }

        if (_phase == CursorMagnifierPhase.Holding)
        {
            _currentScale = _targetScale;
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

    private void BeginShrink(long nowMs, int durationMs)
    {
        if (_phase == CursorMagnifierPhase.Hidden)
            return;

        if (_phase == CursorMagnifierPhase.Shrinking)
        {
            // 若已在常规缩回途中收到点击事件，则按剩余比例切换为更快的点击缩回
            if (durationMs < _shrinkDurationMs)
            {
                double currentElapsed = Math.Max(0, nowMs - _phaseStartMs);
                double remainingRatio = Math.Clamp(1.0 - currentElapsed / Math.Max(1, _shrinkDurationMs), 0.0, 1.0);
                int fasterDuration = Math.Max(30, (int)Math.Round(durationMs * remainingRatio));
                _transitionStartScale = Math.Max(1.0, _currentScale);
                _phaseStartMs = nowMs;
                _shrinkDurationMs = fasterDuration;
            }
            return;
        }

        // 先根据 nowMs 计算当前精确缩放值，杜绝点击中断时缩放跳变
        if (_phase == CursorMagnifierPhase.Expanding)
        {
            double t = Math.Clamp((nowMs - _phaseStartMs) / (double)ExpandDurationMs, 0.0, 1.0);
            _currentScale = Math.Max(1.0, _transitionStartScale + (_targetScale - _transitionStartScale) * EaseOutSubtleBack(t));
        }
        else if (_phase == CursorMagnifierPhase.Holding)
        {
            _currentScale = _targetScale;
        }

        _transitionStartScale = Math.Max(1.0, _currentScale);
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
            _currentScale = 1.0;
            _transitionStartScale = 1.0;
            _currentOpacity = 0.0;
            _transitionStartOpacity = 0.0;
            _holdUntilMs = 0;
            return new CursorMagnifierFrame(CursorMagnifierPhase.Hidden, 1.0, 0.0, JustHidden: true);
        }

        double t = elapsed / _shrinkDurationMs;
        double eased = EaseInOutCubic(t);
        _currentScale = _transitionStartScale + (1.0 - _transitionStartScale) * eased;
        // 尾段 35% 平滑淡出，交接回系统原光标无闪烁
        double opacity = t < 0.65 ? 1.0 : Math.Clamp(1.0 - (t - 0.65) / 0.35, 0.0, 1.0);
        _currentOpacity = opacity;
        return new CursorMagnifierFrame(CursorMagnifierPhase.Shrinking, _currentScale, opacity, JustHidden: false);
    }

    // 轻微弹性 BackOut（s = 0.72 峰值约超调 2.6%，丝滑不夸张）
    private static double EaseOutSubtleBack(double t)
    {
        const double s = 0.72;
        const double c3 = s + 1.0;
        double tm1 = t - 1.0;
        return 1.0 + c3 * tm1 * tm1 * tm1 + s * tm1 * tm1;
    }

    private static double EaseInOutCubic(double t) =>
        t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;
}
