using System.Text.Json.Serialization;

namespace RestoreDesktopIcons.Models;

/// <summary>
/// 资源管理器点击守护历史记录类型
/// </summary>
public enum ExplorerPopupRecordType
{
    AutoRecovery,
    ManualRecovery,
    BlindSpotDiagnostic
}

/// <summary>
/// 资源管理器异常弹窗修复与盲区诊断历史记录条目（持久化至 explorer_popup_history.json）
/// </summary>
public class ExplorerPopupGuardRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public DateTime Timestamp { get; set; } = DateTime.Now;

    public ExplorerPopupRecordType RecordType { get; set; }

    public bool Succeeded { get; set; }

    public string Summary { get; set; } = string.Empty;

    public string ExplorerWindowTitle { get; set; } = "(无归属窗口)";

    public long PopupHwnd { get; set; }

    public string PopupRectText { get; set; } = string.Empty;

    public double VisibleSeconds { get; set; }

    public int ClickCount { get; set; }

    public string BeforeHitSummary { get; set; } = string.Empty;

    public string AfterHitSummary { get; set; } = string.Empty;

    public string EvidenceFileName { get; set; } = string.Empty;

    [JsonIgnore]
    public string FormattedTime => Timestamp.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonIgnore]
    public string RecordTypeLabel => RecordType switch
    {
        ExplorerPopupRecordType.AutoRecovery => "自动修复",
        ExplorerPopupRecordType.ManualRecovery => "手动修复",
        ExplorerPopupRecordType.BlindSpotDiagnostic => "盲区诊断",
        _ => "记录"
    };

    [JsonIgnore]
    public bool HasEvidence => !string.IsNullOrWhiteSpace(EvidenceFileName);

    [JsonIgnore]
    public string DisplayExplorerWindowTitle =>
        string.IsNullOrWhiteSpace(ExplorerWindowTitle) ? "(无归属窗口)" : ExplorerWindowTitle;

    [JsonIgnore]
    public string HitComparisonText
    {
        get
        {
            if (RecordType == ExplorerPopupRecordType.BlindSpotDiagnostic)
            {
                if (!string.IsNullOrWhiteSpace(BeforeHitSummary) && !string.IsNullOrWhiteSpace(AfterHitSummary))
                    return $"命中：{BeforeHitSummary}\n状态：{AfterHitSummary}";
                return string.IsNullOrWhiteSpace(BeforeHitSummary)
                    ? AfterHitSummary
                    : $"命中：{BeforeHitSummary}";
            }

            if (!string.IsNullOrWhiteSpace(BeforeHitSummary) && !string.IsNullOrWhiteSpace(AfterHitSummary))
                return $"隐藏前：{BeforeHitSummary}  →  隐藏后：{AfterHitSummary}";

            if (!string.IsNullOrWhiteSpace(BeforeHitSummary))
                return $"隐藏前：{BeforeHitSummary}";

            return string.Empty;
        }
    }

    [JsonIgnore]
    public bool HasHitComparison => !string.IsNullOrWhiteSpace(HitComparisonText);
}

/// <summary>
/// 资源管理器点击守护运行时状态快照
/// </summary>
public class ExplorerPopupGuardRuntimeStatus
{
    public bool IsMonitoringEnabled { get; set; }

    public bool IsRunning { get; set; }

    public bool EvidenceCaptureEnabled { get; set; }

    public int EvidenceMaxCount { get; set; } = 10;

    public int AutoRecoveredCount { get; set; }

    public int ManualRecoveredCount { get; set; }

    public DateTime? LastRecoveryTime { get; set; }
}

/// <summary>
/// 手动一键修复执行结果
/// </summary>
public class ManualRecoveryResult
{
    public int FoundPopupCount { get; set; }

    public int HiddenPopupCount { get; set; }

    public string Summary { get; set; } = string.Empty;

    public List<ExplorerPopupGuardRecord> Records { get; set; } = [];
}
