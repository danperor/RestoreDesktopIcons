using System.Text;
using Cronos;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 随手备忘定时调度、Cronos 周期计算、暂搁改期、下次唤醒时刻与卡片指纹防抖纯逻辑引擎
/// （零 UI / 零系统时钟硬编码依赖，全面支持确定性单元测试）
/// </summary>
public static class TodoMemoScheduleEngine
{
    private static readonly string[] ChineseWeekDays = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    /// <summary>
    /// 判断单条备忘在指定时刻是否应当主动弹出桌面提醒
    /// </summary>
    public static bool ShouldTriggerPopup(TodoMemoItemModel item, DateTime now)
    {
        if (item == null)
            return false;

        if (item.Status != TodoMemoStatus.Active)
            return false;

        if (item.Mode is not (TodoMemoReminderMode.Scheduled or TodoMemoReminderMode.Recurring))
            return false;

        return item.RemindAt.HasValue && now >= item.RemindAt.Value;
    }

    /// <summary>
    /// 查询所有活跃定时/周期项中距离 now 最近的真实提醒时刻（供侧边栏/UI 摘要展示，不包含内部零点校时）
    /// </summary>
    public static DateTime? ComputeNextItemRemindAt(IEnumerable<TodoMemoItemModel> items, DateTime now)
    {
        DateTime? earliest = null;
        foreach (var item in items)
        {
            if (item == null || item.Status != TodoMemoStatus.Active)
                continue;
            if (item.Mode is not (TodoMemoReminderMode.Scheduled or TodoMemoReminderMode.Recurring))
                continue;
            if (!item.RemindAt.HasValue)
                continue;

            DateTime candidate = item.RemindAt.Value;
            if (candidate > now && (!earliest.HasValue || candidate < earliest.Value))
            {
                earliest = candidate;
            }
        }
        return earliest;
    }

    /// <summary>
    /// 计算全量待办中下一次严格晚于 now 的最早闹钟唤醒时刻（供 DesktopAlarmScheduler 精准预约单闹钟）：
    /// - 全为静默收纳或已完成时返回 null（0 空转）；
    /// - 存在活跃定时/周期项时，在所有未来 RemindAt 与次日 00:00:00（刷新“今天/明天/昨天”相对日期文案）之间取最早值。
    /// </summary>
    public static DateTime? ComputeNextWakeTime(IEnumerable<TodoMemoItemModel> items, DateTime now)
    {
        DateTime? earliest = null;
        bool hasAnyTimedActive = false;

        foreach (var item in items)
        {
            if (item == null || item.Status != TodoMemoStatus.Active)
                continue;
            if (item.Mode is not (TodoMemoReminderMode.Scheduled or TodoMemoReminderMode.Recurring))
                continue;
            if (!item.RemindAt.HasValue)
                continue;

            hasAnyTimedActive = true;
            DateTime candidate = item.RemindAt.Value;
            if (candidate > now && (!earliest.HasValue || candidate < earliest.Value))
            {
                earliest = candidate;
            }
        }

        if (hasAnyTimedActive)
        {
            DateTime nextMidnight = now.Date.AddDays(1);
            if (!earliest.HasValue || nextMidnight < earliest.Value)
            {
                earliest = nextMidnight;
            }
        }

        return earliest;
    }

    /// <summary>
    /// 筛选所有已到期（含休眠/关机期间逾期）的活跃备忘并按优先级与到期先后排序
    /// </summary>
    public static List<TodoMemoItemModel> SelectDueItems(IEnumerable<TodoMemoItemModel> items, DateTime now)
    {
        return items
            .Where(item => ShouldTriggerPopup(item, now))
            .OrderByDescending(item => item.Priority == TodoMemoPriority.High)
            .ThenBy(item => item.RemindAt!.Value)
            .ThenBy(item => item.CreatedAt)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 筛选手动一键唤出桌面浮窗时要展示的全部活跃备忘（已到期优先，其次重要标星、定时/周期靠前、静默收纳）
    /// </summary>
    public static List<TodoMemoItemModel> SelectManualPeekItems(IEnumerable<TodoMemoItemModel> items, DateTime now)
    {
        return items
            .Where(item => item != null && item.Status == TodoMemoStatus.Active)
            .OrderByDescending(item => ShouldTriggerPopup(item, now))
            .ThenByDescending(item => item.Priority == TodoMemoPriority.High)
            .ThenBy(item => item.Mode == TodoMemoReminderMode.SilentInbox ? 1 : 0)
            .ThenBy(item => item.RemindAt ?? DateTime.MaxValue)
            .ThenByDescending(item => item.UpdatedAt)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToList();
    }

    // ==================== Cronos 周期解析与表达式构造 ====================

    /// <summary>
    /// 解析标准 5 段（分 时 日 月 周）或 6 段（含秒）Cron 表达式
    /// </summary>
    public static bool TryParseCron(string? expression, out CronExpression? cron, out string? errorMessage)
    {
        cron = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(expression))
        {
            errorMessage = "请输入 Cron 表达式。";
            return false;
        }

        string normalized = string.Join(' ', expression.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        int fieldCount = normalized.Split(' ').Length;
        CronFormat format;

        if (fieldCount == 5)
        {
            format = CronFormat.Standard;
        }
        else if (fieldCount == 6)
        {
            format = CronFormat.IncludeSeconds;
        }
        else
        {
            errorMessage = $"Cron 表达式需为 5 段（分 时 日 月 周）或 6 段（含秒），当前为 {fieldCount} 段。";
            return false;
        }

        try
        {
            cron = CronExpression.Parse(normalized, format);
            return true;
        }
        catch (CronFormatException ex)
        {
            errorMessage = $"Cron 表达式格式有误：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 计算指定 Cron 表达式在 afterLocal 之后的下一次本地触发时间
    /// </summary>
    public static DateTime? GetNextCronOccurrence(
        string? expression,
        DateTime afterLocal,
        TimeZoneInfo? timeZone = null)
    {
        if (!TryParseCron(expression, out var cron, out _) || cron == null)
            return null;

        var tz = timeZone ?? TimeZoneInfo.Local;
        DateTime unspec = DateTime.SpecifyKind(afterLocal, DateTimeKind.Unspecified);
        TimeSpan offset = tz.GetUtcOffset(unspec);
        var fromDto = new DateTimeOffset(unspec, offset);

        DateTimeOffset? nextDto = cron.GetNextOccurrence(fromDto, tz, inclusive: false);
        return nextDto.HasValue ? DateTime.SpecifyKind(nextDto.Value.DateTime, DateTimeKind.Local) : null;
    }

    /// <summary>
    /// 获取未来最多 count 次 Cron 触发时间（供界面实时预览校验）
    /// </summary>
    public static List<DateTime> GetUpcomingCronOccurrences(
        string? expression,
        DateTime afterLocal,
        int count = 3,
        TimeZoneInfo? timeZone = null)
    {
        var list = new List<DateTime>(Math.Max(0, count));
        if (count <= 0) return list;

        DateTime cursor = afterLocal;
        for (int i = 0; i < count; i++)
        {
            DateTime? next = GetNextCronOccurrence(expression, cursor, timeZone);
            if (!next.HasValue) break;
            list.Add(next.Value);
            cursor = next.Value;
        }
        return list;
    }

    /// <summary>
    /// 根据常用周期预设生成标准 5 段 Cron 表达式
    /// </summary>
    public static string BuildPresetCronExpression(
        TodoRecurrenceKind kind,
        int hour,
        int minute,
        int dayOfWeek = 1,
        int dayOfMonth = 1)
    {
        int h = Math.Clamp(hour, 0, 23);
        int m = Math.Clamp(minute, 0, 59);
        int dow = Math.Clamp(dayOfWeek, 0, 6);
        int dom = Math.Clamp(dayOfMonth, 1, 31);

        return kind switch
        {
            TodoRecurrenceKind.Daily => $"{m} {h} * * *",
            TodoRecurrenceKind.Weekdays => $"{m} {h} * * 1-5",
            TodoRecurrenceKind.Weekly => $"{m} {h} * * {dow}",
            TodoRecurrenceKind.Monthly => $"{m} {h} {dom} * *",
            _ => $"{m} {h} * * *"
        };
    }

    /// <summary>
    /// 尝试从预设 Cron 反解析出界面表单字段（便于编辑已有周期项时回填）
    /// </summary>
    public static bool TryExtractPresetParameters(
        TodoRecurrenceKind kind,
        string? cronExpression,
        out int hour,
        out int minute,
        out int dayOfWeek,
        out int dayOfMonth)
    {
        hour = 9;
        minute = 0;
        dayOfWeek = 1;
        dayOfMonth = 1;

        if (kind == TodoRecurrenceKind.CustomCron || string.IsNullOrWhiteSpace(cronExpression))
            return false;

        var parts = cronExpression.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5)
            return false;

        if (!int.TryParse(parts[0], out minute) || minute < 0 || minute > 59) return false;
        if (!int.TryParse(parts[1], out hour) || hour < 0 || hour > 23) return false;

        if (kind == TodoRecurrenceKind.Weekly && int.TryParse(parts[4], out int parsedDow) && parsedDow >= 0 && parsedDow <= 6)
        {
            dayOfWeek = parsedDow;
        }
        else if (kind == TodoRecurrenceKind.Monthly && int.TryParse(parts[2], out int parsedDom) && parsedDom >= 1 && parsedDom <= 31)
        {
            dayOfMonth = parsedDom;
        }

        return true;
    }

    public static string DescribeRecurrence(TodoRecurrenceKind kind, string? cronExpression)
    {
        if (string.IsNullOrWhiteSpace(cronExpression))
            return "周期重复";

        if (kind != TodoRecurrenceKind.CustomCron &&
            TryExtractPresetParameters(kind, cronExpression, out int h, out int m, out int dow, out int dom))
        {
            return kind switch
            {
                TodoRecurrenceKind.Daily => $"每天 {h:D2}:{m:D2}",
                TodoRecurrenceKind.Weekdays => $"工作日 {h:D2}:{m:D2}",
                TodoRecurrenceKind.Weekly => $"每{ChineseWeekDays[dow]} {h:D2}:{m:D2}",
                TodoRecurrenceKind.Monthly => $"每月 {dom} 日 {h:D2}:{m:D2}",
                _ => $"Cron: {cronExpression.Trim()}"
            };
        }

        return $"Cron: {cronExpression.Trim()}";
    }

    // ==================== 状态转移（搁置 / 静默 / 周期推进 / 归档） ====================

    /// <summary>
    /// 搁置待办并设定下一次提醒时间：
    /// - 单次/静默项进入 Scheduled 并设新时间；
    /// - 周期项保留 Recurring 模式与 CronExpression，仅临时推迟本次提醒，不影响后续周期！
    /// </summary>
    public static void DeferTo(TodoMemoItemModel item, DateTime nextRemindAt, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(item);

        item.Status = TodoMemoStatus.Active;
        if (item.Mode != TodoMemoReminderMode.Recurring)
        {
            item.Mode = TodoMemoReminderMode.Scheduled;
        }
        item.RemindAt = nextRemindAt;
        item.CompletedAt = null;
        item.DeferCount++;
        item.UpdatedAt = now;
    }

    /// <summary>
    /// 将待办转为静默收纳（不再主动弹窗，可随时手动唤出或重新定时）
    /// </summary>
    public static void MoveToSilentInbox(TodoMemoItemModel item, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(item);

        item.Status = TodoMemoStatus.Active;
        item.Mode = TodoMemoReminderMode.SilentInbox;
        item.RemindAt = null;
        item.CronExpression = string.Empty;
        item.CompletedAt = null;
        item.UpdatedAt = now;
    }

    /// <summary>
    /// 标记完成：
    /// - 若为周期重复项且能算出下一次 Cron 时刻，则自动推进到下一个周期（返回 true，保持 Active）；
    /// - 否则直接归档为 Completed（返回 false）。
    /// </summary>
    public static bool CompleteOrAdvance(TodoMemoItemModel item, DateTime now, TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.Mode == TodoMemoReminderMode.Recurring && !string.IsNullOrWhiteSpace(item.CronExpression))
        {
            // 若提前完成（RemindAt > now），以 RemindAt 为锚点跳过当期直达下期；若到期/逾期完成，以 now 为锚点避免补弹历史积压
            DateTime anchor = item.RemindAt.HasValue && item.RemindAt.Value > now
                ? item.RemindAt.Value
                : now;

            DateTime? next = GetNextCronOccurrence(item.CronExpression, anchor, timeZone);
            if (next.HasValue)
            {
                item.Status = TodoMemoStatus.Active;
                item.RemindAt = next.Value;
                item.DeferCount = 0;
                item.CompletedOccurrencesCount++;
                item.LastCompletedAt = now;
                item.CompletedAt = null;
                item.UpdatedAt = now;
                return true;
            }
        }

        MarkCompleted(item, now);
        return false;
    }

    /// <summary>
    /// 强制归档为已完成（含永久停止某条周期任务）
    /// </summary>
    public static void MarkCompleted(TodoMemoItemModel item, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(item);

        item.Status = TodoMemoStatus.Completed;
        item.CompletedAt = now;
        item.LastCompletedAt = now;
        item.UpdatedAt = now;
    }

    /// <summary>
    /// 从已完成恢复为待处理（周期项自动按 Cron 重新计算下一次触发时刻）
    /// </summary>
    public static void RestoreToActive(
        TodoMemoItemModel item,
        DateTime? nextRemindAt,
        DateTime now,
        TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        item.Status = TodoMemoStatus.Active;
        item.CompletedAt = null;
        item.DeferCount = 0;

        if (nextRemindAt.HasValue)
        {
            if (item.Mode != TodoMemoReminderMode.Recurring)
                item.Mode = TodoMemoReminderMode.Scheduled;
            item.RemindAt = nextRemindAt.Value;
        }
        else if (item.Mode == TodoMemoReminderMode.Recurring && !string.IsNullOrWhiteSpace(item.CronExpression))
        {
            DateTime? next = GetNextCronOccurrence(item.CronExpression, now, timeZone);
            if (next.HasValue)
            {
                item.RemindAt = next.Value;
            }
            else
            {
                item.Mode = TodoMemoReminderMode.SilentInbox;
                item.RemindAt = null;
            }
        }
        else
        {
            item.Mode = TodoMemoReminderMode.SilentInbox;
            item.RemindAt = null;
        }

        item.UpdatedAt = now;
    }

    // ==================== 快捷预设（B07：相对偏移实时结算，防窗口停留过期） ====================

    public static IReadOnlyList<TodoQuickTimeOption> BuildQuickDeferOptions(DateTime now)
    {
        var options = new List<TodoQuickTimeOption>(7)
        {
            new("15 分钟后", TimeSpan.FromMinutes(15), null),
            new("30 分钟后", TimeSpan.FromMinutes(30), null),
            new("1 小时后", TimeSpan.FromHours(1), null),
            new("3 小时后", TimeSpan.FromHours(3), null)
        };

        DateTime today18 = now.Date.AddHours(18);
        if (today18 >= now.AddMinutes(15))
        {
            options.Add(new("今天 18:00", null, today18));
        }
        else
        {
            DateTime today21 = now.Date.AddHours(21);
            if (today21 >= now.AddMinutes(15))
            {
                options.Add(new("今晚 21:00", null, today21));
            }
        }

        options.Add(new("明天 09:00", null, now.Date.AddDays(1).AddHours(9)));
        options.Add(new("明天此时", TimeSpan.FromDays(1), null));

        return options;
    }

    public static IReadOnlyList<TodoQuickTimeOption> BuildQuickAddPresets(DateTime now)
    {
        var options = new List<TodoQuickTimeOption>(4)
        {
            new("30分钟后", TimeSpan.FromMinutes(30), null),
            new("2小时后", TimeSpan.FromHours(2), null)
        };

        DateTime today18 = now.Date.AddHours(18);
        if (today18 >= now.AddMinutes(15))
        {
            options.Add(new("今天 18:00", null, today18));
        }
        else
        {
            DateTime today21 = now.Date.AddHours(21);
            if (today21 >= now.AddMinutes(15))
            {
                options.Add(new("今晚 21:00", null, today21));
            }
        }

        options.Add(new("明天 09:00", null, now.Date.AddDays(1).AddHours(9)));
        return options;
    }

    // ==================== 卡片构建与指纹防抖（B01） ====================

    public static TodoAlertCardModel BuildAlertCard(TodoMemoItemModel item, DateTime now, bool isManualPeek)
    {
        bool isDue = ShouldTriggerPopup(item, now);
        string badge;
        string timeHint;
        string recurrenceSummary = item.Mode == TodoMemoReminderMode.Recurring
            ? DescribeRecurrence(item.RecurrenceKind, item.CronExpression)
            : string.Empty;

        if (item.Mode == TodoMemoReminderMode.SilentInbox)
        {
            badge = "静默收纳";
            timeHint = "暂不主动弹窗 · 随时可设提醒";
        }
        else if (item.RemindAt is DateTime remindAt)
        {
            if (isDue)
            {
                badge = item.Mode == TodoMemoReminderMode.Recurring ? "周期到点" : "到点提醒";
                timeHint = $"原定 {FormatFriendlyDateTime(remindAt, now)}";
            }
            else
            {
                badge = item.Mode == TodoMemoReminderMode.Recurring ? "周期计划中" : "定时待唤醒";
                timeHint = $"下次 {FormatFriendlyDateTime(remindAt, now)}";
            }
        }
        else
        {
            badge = "静默收纳";
            timeHint = "暂未设定提醒时间";
        }

        return new TodoAlertCardModel
        {
            ItemId = item.Id,
            Title = item.Title,
            Note = item.Note,
            Priority = item.Priority,
            Mode = item.Mode,
            RemindAt = item.RemindAt,
            RecurrenceSummary = recurrenceSummary,
            DeferCount = item.DeferCount,
            IsDueNow = isDue,
            IsManualPeek = isManualPeek,
            IsPreview = false,
            StageBadgeText = badge,
            TimeHintText = timeHint
        };
    }

    /// <summary>
    /// 生成浮窗展示快照指纹：仅当实际内容发生实质变化时才刷新 UI，杜绝无谓重建打断菜单与滚动条
    /// </summary>
    public static string ComputeCardsFingerprint(IReadOnlyList<TodoAlertCardModel> cards, bool isManualPeek)
    {
        const char fieldSep = '\u001F';
        const char recordSep = '\u001E';
        var sb = new StringBuilder(128);
        sb.Append(isManualPeek ? 'P' : 'D').Append(recordSep);
        foreach (var c in cards)
        {
            sb.Append(c.ItemId).Append(fieldSep)
              .Append(c.Title).Append(fieldSep)
              .Append(c.Note).Append(fieldSep)
              .Append((int)c.Priority).Append(fieldSep)
              .Append((int)c.Mode).Append(fieldSep)
              .Append(c.RemindAt?.Ticks ?? 0).Append(fieldSep)
              .Append(c.RecurrenceSummary).Append(fieldSep)
              .Append(c.DeferCount).Append(fieldSep)
              .Append(c.IsDueNow ? '1' : '0').Append(fieldSep)
              .Append(c.IsPreview ? '1' : '0').Append(fieldSep)
              .Append(c.StageBadgeText).Append(fieldSep)
              .Append(c.TimeHintText).Append(recordSep);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 生成当前已到期项 ID 集合签名，用于检测“未到点 → 已到点”状态跃迁并触发托盘/侧边栏/管理窗口同步刷新
    /// </summary>
    public static string ComputeDueSignature(IEnumerable<TodoMemoItemModel> items, DateTime now)
    {
        var due = SelectDueItems(items, now);
        if (due.Count == 0) return string.Empty;
        return string.Join(',', due.Select(i => $"{i.Id}@{i.RemindAt?.Ticks ?? 0}"));
    }

    public static string FormatFriendlyDateTime(DateTime target, DateTime now)
    {
        DateOnly targetDate = DateOnly.FromDateTime(target);
        DateOnly today = DateOnly.FromDateTime(now);

        if (targetDate == today)
            return $"今天 {target:HH:mm}";
        if (targetDate == today.AddDays(1))
            return $"明天 {target:HH:mm}";
        if (targetDate == today.AddDays(-1))
            return $"昨天 {target:HH:mm}";
        if (target.Year == now.Year)
            return target.ToString("MM/dd HH:mm");

        return target.ToString("yyyy/MM/dd HH:mm");
    }
}
