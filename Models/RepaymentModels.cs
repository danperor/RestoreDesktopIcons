using System.Text.Json.Serialization;

namespace RestoreDesktopIcons.Models;

/// <summary>
/// 信用账户类型
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RepaymentAccountType
{
    CreditCard,
    BankLoan
}

/// <summary>
/// 提醒所处的账期阶段
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RepaymentReminderStage
{
    /// <summary>
    /// 还款日前一天
    /// </summary>
    DayBefore,

    /// <summary>
    /// 还款日当天
    /// </summary>
    DueDay
}

/// <summary>
/// 单张信用卡或银行小额贷款配置项
/// </summary>
public class RepaymentItemModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public RepaymentAccountType AccountType { get; set; } = RepaymentAccountType.CreditCard;
    public string Name { get; set; } = string.Empty;
    public int RepaymentDay { get; set; } = 10;
    public int ReminderHour { get; set; } = 9;
    public int ReminderMinute { get; set; } = 0;
    public string Note { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// 单张卡在某一账期（yyyy-MM）下的用户处置状态
/// </summary>
public class RepaymentCycleStateModel
{
    public bool DayBeforeDismissed { get; set; }
    public bool DueDayDismissed { get; set; }
    public bool PaidForCycle { get; set; }
    public DateTime? SnoozeUntil { get; set; }
    public RepaymentReminderStage? SnoozedStage { get; set; }
}

/// <summary>
/// 信用守护持久化存储根对象
/// </summary>
public class RepaymentStoreModel
{
    public List<RepaymentItemModel> Items { get; set; } = [];
    public Dictionary<string, RepaymentCycleStateModel> CycleStates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public double? WidgetLeft { get; set; }
    public double? WidgetTop { get; set; }
}

/// <summary>
/// 单日日期规则命中结果
/// </summary>
public sealed record RepaymentTriggerMatch(
    RepaymentReminderStage Stage,
    string CycleKey,
    DateOnly DueDate);

/// <summary>
/// 展示在桌面悬浮卡片中的一条提醒数据
/// </summary>
public sealed class RepaymentAlertCardModel
{
    public required string ItemId { get; init; }
    public required RepaymentAccountType AccountType { get; init; }
    public required string Name { get; init; }
    public required int RepaymentDay { get; init; }
    public required string Note { get; init; }
    public required RepaymentReminderStage Stage { get; init; }
    public required string CycleKey { get; init; }
    public required DateOnly DueDate { get; init; }
    public bool IsPreview { get; init; }

    public string IconGlyph => AccountType == RepaymentAccountType.CreditCard ? "💳" : "🏦";
    public string TypeLabel => AccountType == RepaymentAccountType.CreditCard ? "信用卡" : "银行小贷";
    public string StageBadgeText => Stage == RepaymentReminderStage.DueDay ? "今天记得哦" : "明日小预告";
    public bool IsDueToday => Stage == RepaymentReminderStage.DueDay;

    public string SubtitleText
    {
        get
        {
            string dayInfo = $"每月 {RepaymentDay} 日 ({DueDate:MM/dd})";
            return string.IsNullOrWhiteSpace(Note)
                ? dayInfo
                : $"{Note.Trim()} · {dayInfo}";
        }
    }
}
