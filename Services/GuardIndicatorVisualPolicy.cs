using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

public enum GuardShieldGlyph
{
    None,
    Checkmark,
    Pause,
    Exclamation,
    Question
}

public enum GuardRingAnimationMode
{
    Static,
    PauseCountdown,
    Spinning,
    BreathingAlert
}

public readonly record struct GuardIndicatorVisualSpec(
    string ShieldFillHex,
    string ShieldStrokeHex,
    string GlyphStrokeHex,
    GuardShieldGlyph Glyph,
    string BaseRingHex,
    string AccentHex,
    string CapsuleBorderHex,
    GuardRingAnimationMode RingMode);

/// <summary>
/// 守护指示器视觉语义与微胶囊提示策略（纯逻辑，便于单元测试验证 7 状态一致性）。
/// </summary>
public static class GuardIndicatorVisualPolicy
{
    private static readonly TimeSpan DefaultToastDuration = TimeSpan.FromMilliseconds(2600);
    private static readonly TimeSpan FailedToastDuration = TimeSpan.FromMilliseconds(3600);
    private static readonly TimeSpan PauseDeadlineChangeThreshold = TimeSpan.FromSeconds(5);

    public static GuardIndicatorVisualSpec GetVisualSpec(SmartLockGuardVisualState state) => state switch
    {
        SmartLockGuardVisualState.Guarding => new GuardIndicatorVisualSpec(
            ShieldFillHex: "#CC22C55E",
            ShieldStrokeHex: "#D9064E3B",
            GlyphStrokeHex: "#FFFFFFFF",
            Glyph: GuardShieldGlyph.Checkmark,
            BaseRingHex: "#7322C55E",
            AccentHex: "#CC22C55E",
            CapsuleBorderHex: "#8022C55E",
            RingMode: GuardRingAnimationMode.Static),

        SmartLockGuardVisualState.Paused => new GuardIndicatorVisualSpec(
            ShieldFillHex: "#D9F59E0B",
            ShieldStrokeHex: "#D978350F",
            GlyphStrokeHex: "#FFFFFFFF",
            Glyph: GuardShieldGlyph.Pause,
            BaseRingHex: "#59F8FAFC",
            AccentHex: "#F2FBBF24",
            CapsuleBorderHex: "#8CF59E0B",
            RingMode: GuardRingAnimationMode.PauseCountdown),

        SmartLockGuardVisualState.Degraded => new GuardIndicatorVisualSpec(
            ShieldFillHex: "#D9F97316",
            ShieldStrokeHex: "#D97C2D12",
            GlyphStrokeHex: "#FFFFFFFF",
            Glyph: GuardShieldGlyph.Exclamation,
            BaseRingHex: "#B3FB923C",
            AccentHex: "#E6FB923C",
            CapsuleBorderHex: "#99F97316",
            RingMode: GuardRingAnimationMode.Static),

        SmartLockGuardVisualState.Failed => new GuardIndicatorVisualSpec(
            ShieldFillHex: "#E6EF4444",
            ShieldStrokeHex: "#E67F1D1D",
            GlyphStrokeHex: "#FFFFFFFF",
            Glyph: GuardShieldGlyph.Exclamation,
            BaseRingHex: "#E6F87171",
            AccentHex: "#F2F87171",
            CapsuleBorderHex: "#B3EF4444",
            RingMode: GuardRingAnimationMode.BreathingAlert),

        SmartLockGuardVisualState.Starting or SmartLockGuardVisualState.Recovering => new GuardIndicatorVisualSpec(
            ShieldFillHex: "#B3CBD5E1",
            ShieldStrokeHex: "#CC334155",
            GlyphStrokeHex: "#FFFFFFFF",
            Glyph: GuardShieldGlyph.None,
            BaseRingHex: "#5994A3B8",
            AccentHex: "#D9E2E8F0",
            CapsuleBorderHex: "#8094A3B8",
            RingMode: GuardRingAnimationMode.Spinning),

        _ => new GuardIndicatorVisualSpec(
            ShieldFillHex: "#CC64748B",
            ShieldStrokeHex: "#CC1E293B",
            GlyphStrokeHex: "#F8FAFC",
            Glyph: GuardShieldGlyph.Question,
            BaseRingHex: "#8094A3B8",
            AccentHex: "#9994A3B8",
            CapsuleBorderHex: "#8094A3B8",
            RingMode: GuardRingAnimationMode.Static)
    };

    public static string BuildCapsuleText(
        SmartLockGuardVisualState state,
        SmartLockGuardStatus? status,
        DateTime nowUtc)
    {
        return state switch
        {
            SmartLockGuardVisualState.Guarding => "隐私守护中",
            SmartLockGuardVisualState.Paused => BuildPausedCapsuleText(status, nowUtc),
            SmartLockGuardVisualState.Degraded => "保护退化",
            SmartLockGuardVisualState.Failed => "保护失效 · 点此重启",
            SmartLockGuardVisualState.Starting => "守护自检中",
            SmartLockGuardVisualState.Recovering => "守护恢复中",
            _ => "守护状态未知"
        };
    }

    public static TimeSpan GetCapsuleDuration(SmartLockGuardVisualState state) =>
        state == SmartLockGuardVisualState.Failed ? FailedToastDuration : DefaultToastDuration;

    public static bool ShouldAnimateShieldFlip(SmartLockGuardVisualState state, SmartLockGuardStatus? status) =>
        state == SmartLockGuardVisualState.Guarding && status?.IsAttentionVerifying == true;

    /// <summary>
    /// 判断本次状态刷新是否应触发微胶囊展开提示。
    /// 首次启动处于 Starting 时保持静默，待进入正式状态（如 Guarding/Paused/Failed）时再展开提示，避免闪烁打扰。
    /// </summary>
    public static bool ShouldTriggerCapsuleToast(
        bool hasPreviousState,
        SmartLockGuardVisualState previousState,
        SmartLockGuardVisualState currentState,
        DateTime? previousPauseUntilUtc,
        DateTime? currentPauseUntilUtc)
    {
        if (!hasPreviousState)
        {
            return currentState != SmartLockGuardVisualState.Starting;
        }

        if (currentState != previousState)
        {
            return currentState != SmartLockGuardVisualState.Starting;
        }

        if (currentState == SmartLockGuardVisualState.Paused &&
            currentPauseUntilUtc.HasValue)
        {
            DateTime currentNormalized = GuardIndicatorHealthPolicy.NormalizeUtc(currentPauseUntilUtc.Value);
            if (!previousPauseUntilUtc.HasValue) return true;
            DateTime previousNormalized = GuardIndicatorHealthPolicy.NormalizeUtc(previousPauseUntilUtc.Value);
            return Math.Abs((currentNormalized - previousNormalized).TotalSeconds) >= PauseDeadlineChangeThreshold.TotalSeconds;
        }

        return false;
    }

    private static string BuildPausedCapsuleText(SmartLockGuardStatus? status, DateTime nowUtc)
    {
        if (status?.PauseUntilUtc is null) return "离席锁屏已暂停";

        DateTime pauseUntilUtc = GuardIndicatorHealthPolicy.NormalizeUtc(status.PauseUntilUtc.Value);
        DateTime normalizedNow = GuardIndicatorHealthPolicy.NormalizeUtc(nowUtc);
        TimeSpan remaining = pauseUntilUtc - normalizedNow;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;

        int totalMinutes = Math.Max(0, (int)remaining.TotalMinutes);
        if (totalMinutes >= 60)
        {
            int hours = totalMinutes / 60;
            int mins = totalMinutes % 60;
            return $"已暂停 {hours}小时{mins:00}分";
        }

        return $"已暂停 {totalMinutes:00}:{remaining.Seconds:00}";
    }
}
