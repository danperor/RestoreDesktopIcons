using System.Text.Json.Serialization;

namespace RestoreDesktopIcons.Models;

/// <summary>
/// 备忘待办的提醒模式
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TodoMemoReminderMode
{
    /// <summary>
    /// 静默收纳：不主动弹窗，随时手动一键唤出查看
    /// </summary>
    SilentInbox,

    /// <summary>
    /// 单次定时提醒：平时静默隐身，到达或超过指定时间后弹出桌面独立浮窗
    /// </summary>
    Scheduled,

    /// <summary>
    /// 周期重复 / Cron 提醒：由 Cronos 计算每次触发时刻；当期搞定后自动推进至下个周期
    /// </summary>
    Recurring
}

/// <summary>
/// 周期重复预设类型（所有类型最终均生成标准 Cron 表达式由 Cronos 统一解析）
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TodoRecurrenceKind
{
    Daily,
    Weekdays,
    Weekly,
    Monthly,
    CustomCron
}

/// <summary>
/// 备忘待办状态
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TodoMemoStatus
{
    Active,
    Completed
}

/// <summary>
/// 备忘重要程度
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TodoMemoPriority
{
    Normal,
    High
}

/// <summary>
/// 全局快捷键修饰键（与 Win32 RegisterHotKey MOD_* 数值对齐）
/// </summary>
[Flags]
public enum TodoHotkeyModifiers : uint
{
    None = 0x0000,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008
}

/// <summary>
/// 单条随手备忘/暂搁待办数据项
/// </summary>
public class TodoMemoItemModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public TodoMemoPriority Priority { get; set; } = TodoMemoPriority.Normal;
    public TodoMemoStatus Status { get; set; } = TodoMemoStatus.Active;
    public TodoMemoReminderMode Mode { get; set; } = TodoMemoReminderMode.SilentInbox;

    /// <summary>
    /// 单次定时或周期重复当前周期的提醒时刻（支持暂搁临时推迟当前次，不破坏 CronExpression）
    /// </summary>
    public DateTime? RemindAt { get; set; }

    /// <summary>
    /// 周期重复预设类别（仅 Recurring 模式有效）
    /// </summary>
    public TodoRecurrenceKind RecurrenceKind { get; set; } = TodoRecurrenceKind.Daily;

    /// <summary>
    /// 标准 5 段或 6 段（含秒）Cron 表达式（仅 Recurring 模式有效，由 Cronos 解析）
    /// </summary>
    public string CronExpression { get; set; } = string.Empty;

    public int DeferCount { get; set; }
    public int CompletedOccurrencesCount { get; set; }
    public DateTime? LastCompletedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public DateTime? CompletedAt { get; set; }

    public TodoMemoItemModel Clone() => new()
    {
        Id = Id,
        Title = Title,
        Note = Note,
        Priority = Priority,
        Status = Status,
        Mode = Mode,
        RemindAt = RemindAt,
        RecurrenceKind = RecurrenceKind,
        CronExpression = CronExpression,
        DeferCount = DeferCount,
        CompletedOccurrencesCount = CompletedOccurrencesCount,
        LastCompletedAt = LastCompletedAt,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        CompletedAt = CompletedAt
    };
}

/// <summary>
/// 随手备忘持久化存储根对象
/// </summary>
public class TodoMemoStoreModel
{
    public List<TodoMemoItemModel> Items { get; set; } = [];
    public double? WidgetLeft { get; set; }
    public double? WidgetTop { get; set; }

    /// <summary>
    /// 是否启用全局快捷键呼出 3 秒速记条（默认关闭，避免按键冲突）
    /// </summary>
    public bool GlobalHotkeyEnabled { get; set; } = false;

    /// <summary>
    /// 全局快捷键修饰键组合（默认 Alt + Shift）
    /// </summary>
    public TodoHotkeyModifiers GlobalHotkeyModifiers { get; set; } = TodoHotkeyModifiers.Alt | TodoHotkeyModifiers.Shift;

    /// <summary>
    /// 全局快捷键主键名称（对应 System.Windows.Input.Key 枚举名，默认 M）
    /// </summary>
    public string GlobalHotkeyKey { get; set; } = "M";
}

/// <summary>
/// 快捷推迟/定时预设选项：区分“相对偏移型（实时结算防过期）”与“固定时刻锚点型（如今天 18:00）”
/// </summary>
public sealed record TodoQuickTimeOption(
    string Label,
    TimeSpan? RelativeOffset,
    DateTime? FixedTargetTime)
{
    public bool IsRelative => RelativeOffset.HasValue;

    public DateTime ResolveTargetTime(DateTime now) =>
        RelativeOffset.HasValue
            ? now.Add(RelativeOffset.Value)
            : (FixedTargetTime ?? now.AddMinutes(30));
}

/// <summary>
/// 展示在桌面独立备忘浮窗中的一条提醒卡片数据
/// </summary>
public sealed class TodoAlertCardModel
{
    public required string ItemId { get; init; }
    public required string Title { get; init; }
    public required string Note { get; init; }
    public required TodoMemoPriority Priority { get; init; }
    public required TodoMemoReminderMode Mode { get; init; }
    public DateTime? RemindAt { get; init; }
    public string RecurrenceSummary { get; init; } = string.Empty;
    public int DeferCount { get; init; }
    public bool IsDueNow { get; init; }
    public bool IsManualPeek { get; init; }
    public bool IsPreview { get; init; }
    public required string StageBadgeText { get; init; }
    public required string TimeHintText { get; init; }

    public bool IsHighPriority => Priority == TodoMemoPriority.High;
    public bool IsRecurring => Mode == TodoMemoReminderMode.Recurring;
    public bool IsUrgentVisual => IsDueNow || IsHighPriority;

    public string IconGlyph => Priority == TodoMemoPriority.High
        ? "⭐"
        : Mode switch
        {
            TodoMemoReminderMode.Recurring => "🔁",
            TodoMemoReminderMode.Scheduled => "⏰",
            _ => "📌"
        };

    public string DoneButtonText => IsRecurring ? "✅ 本期搞定" : "✅ 搞定了";

    public string DoneButtonToolTip => IsRecurring
        ? "完成本次周期任务并自动推进至下一次周期提醒"
        : "标记此待办已完成并归档";

    public string SubtitleText
    {
        get
        {
            var parts = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(Note))
                parts.Add(Note.Trim());
            if (!string.IsNullOrWhiteSpace(RecurrenceSummary))
                parts.Add(RecurrenceSummary);
            if (!string.IsNullOrWhiteSpace(TimeHintText))
                parts.Add(TimeHintText);
            if (DeferCount > 0 && !IsPreview)
                parts.Add($"已暂搁 {DeferCount} 次");

            return parts.Count > 0 ? string.Join(" · ", parts) : "随手备忘待处理";
        }
    }
}
