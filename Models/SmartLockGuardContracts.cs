namespace RestoreDesktopIcons.Models;

public enum SmartLockProtectionState
{
    Guarding,
    Paused
}

public enum SmartLockGuardVisualState
{
    Starting,
    Guarding,
    Paused,
    Recovering,
    Degraded,
    Failed,
    Unknown
}

public sealed class SmartLockGuardStatus
{
    public long Sequence { get; set; }
    public DateTime HeartbeatUtc { get; set; }
    public DateTime MonitorLoopLastTickUtc { get; set; }
    public int ProcessId { get; set; }
    public SmartLockProtectionState ProtectionState { get; set; }
    public DateTime? PauseStartedUtc { get; set; }
    public DateTime? PauseUntilUtc { get; set; }
    public bool SelfCheckPassed { get; set; }
    public string? DegradedReason { get; set; }
    public bool ExplicitShutdown { get; set; }
    public bool IsAttentionVerifying { get; set; }
}

public sealed class SmartLockGuardCommand
{
    public string Command { get; set; } = string.Empty;
    public int? PauseMinutes { get; set; }
    public int ProcessId { get; set; }
}

public static class SmartLockGuardLimits
{
    public const int MinPauseMinutes = 1;
    public const int MaxPauseMinutes = 1440;
    public const int HeartbeatTimeoutSeconds = 3;
    public const int MonitorLoopTimeoutSeconds = 5;
    public const int MaxRestartAttemptsPerWindow = 3;
    public const int RestartWindowSeconds = 60;
}