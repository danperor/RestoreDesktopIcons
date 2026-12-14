using System.Text;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 信用卡/小额贷款还款日期与账期状态计算引擎（纯无状态逻辑）
/// </summary>
public static class RepaymentScheduleCalculator
{
    /// <summary>
    /// 将用户配置的 1~31 号映射为指定年月的实际还款日期（大小月/闰年自动对齐月末）
    /// </summary>
    public static DateOnly ResolveDueDate(int year, int month, int repaymentDay)
    {
        int clampedDay = Math.Clamp(repaymentDay, 1, DateTime.DaysInMonth(year, month));
        return new DateOnly(year, month, clampedDay);
    }

    public static string BuildCycleStateKey(string itemId, string cycleKey) => $"{itemId}_{cycleKey}";

    /// <summary>
    /// 计算指定日期是否命中“提前一天”或“还款日当天”，并返回对应真实账期 Key（yyyy-MM）
    /// </summary>
    public static RepaymentTriggerMatch? EvaluateDate(RepaymentItemModel item, DateOnly today)
    {
        int safeDay = Math.Clamp(item.RepaymentDay, 1, 31);
        DateOnly dueThisMonth = ResolveDueDate(today.Year, today.Month, safeDay);

        if (today == dueThisMonth)
        {
            return new RepaymentTriggerMatch(
                RepaymentReminderStage.DueDay,
                dueThisMonth.ToString("yyyy-MM"),
                dueThisMonth);
        }

        DateOnly tomorrow = today.AddDays(1);
        if (tomorrow == dueThisMonth)
        {
            return new RepaymentTriggerMatch(
                RepaymentReminderStage.DayBefore,
                dueThisMonth.ToString("yyyy-MM"),
                dueThisMonth);
        }

        DateOnly nextMonth = today.AddMonths(1);
        DateOnly dueNextMonth = ResolveDueDate(nextMonth.Year, nextMonth.Month, safeDay);
        if (tomorrow == dueNextMonth)
        {
            return new RepaymentTriggerMatch(
                RepaymentReminderStage.DayBefore,
                dueNextMonth.ToString("yyyy-MM"),
                dueNextMonth);
        }

        return null;
    }

    /// <summary>
    /// 判断指定时间点该卡片是否应当浮出桌面提醒
    /// </summary>
    public static bool ShouldShowPopup(
        RepaymentItemModel item,
        RepaymentStoreModel store,
        DateTime now,
        out RepaymentTriggerMatch? match)
    {
        match = null;
        if (!item.IsEnabled)
            return false;

        DateOnly today = DateOnly.FromDateTime(now);
        match = EvaluateDate(item, today);
        if (match == null)
            return false;

        DateTime reminderStart = now.Date
            .AddHours(Math.Clamp(item.ReminderHour, 0, 23))
            .AddMinutes(Math.Clamp(item.ReminderMinute, 0, 59));

        if (now < reminderStart)
            return false;

        string stateKey = BuildCycleStateKey(item.Id, match.CycleKey);
        if (!store.CycleStates.TryGetValue(stateKey, out var state))
            return true;

        if (state.PaidForCycle)
            return false;

        if (match.Stage == RepaymentReminderStage.DayBefore && state.DayBeforeDismissed)
            return false;

        if (match.Stage == RepaymentReminderStage.DueDay && state.DueDayDismissed)
            return false;

        if (state.SnoozeUntil.HasValue &&
            state.SnoozedStage == match.Stage &&
            now < state.SnoozeUntil.Value)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 获取配置列表展示用的当前归属账期（跨月提前一天时自动归属到下月账期）
    /// </summary>
    public static string GetDisplayCycleKey(RepaymentItemModel item, DateOnly today)
    {
        var match = EvaluateDate(item, today);
        if (match != null)
            return match.CycleKey;

        return today.ToString("yyyy-MM");
    }

    /// <summary>
    /// 清理超过 3 个月的历史周期状态记录，保持存储文件精简
    /// </summary>
    public static void PruneOldCycleStates(RepaymentStoreModel store, DateOnly today)
    {
        string minCycleKey = today.AddMonths(-2).ToString("yyyy-MM");
        var expiredKeys = new List<string>();

        foreach (string key in store.CycleStates.Keys)
        {
            int sepIdx = key.LastIndexOf('_');
            if (sepIdx < 0 || sepIdx + 1 >= key.Length)
            {
                expiredKeys.Add(key);
                continue;
            }

            string cyclePart = key[(sepIdx + 1)..];
            if (cyclePart.Length == 7 && string.CompareOrdinal(cyclePart, minCycleKey) < 0)
            {
                expiredKeys.Add(key);
            }
        }

        foreach (string k in expiredKeys)
        {
            store.CycleStates.Remove(k);
        }
    }

    /// <summary>
    /// 计算信用守护全部启用项中下一次严格晚于 now 的最早唤醒时刻（供 DesktopAlarmScheduler 精准预约单闹钟）
    /// </summary>
    public static DateTime? ComputeNextWakeTime(RepaymentStoreModel store, DateTime now)
    {
        if (store?.Items == null || store.Items.Count == 0)
            return null;

        DateOnly today = DateOnly.FromDateTime(now);
        DateTime? earliest = null;

        void Consider(DateTime candidate)
        {
            if (candidate > now && (!earliest.HasValue || candidate < earliest.Value))
            {
                earliest = candidate;
            }
        }

        foreach (var item in store.Items)
        {
            if (!item.IsEnabled) continue;

            int hour = Math.Clamp(item.ReminderHour, 0, 23);
            int minute = Math.Clamp(item.ReminderMinute, 0, 59);

            var todayMatch = EvaluateDate(item, today);
            if (todayMatch != null)
            {
                string key = BuildCycleStateKey(item.Id, todayMatch.CycleKey);
                store.CycleStates.TryGetValue(key, out var state);

                if (state?.PaidForCycle != true)
                {
                    bool dismissed = (todayMatch.Stage == RepaymentReminderStage.DayBefore && state?.DayBeforeDismissed == true) ||
                                     (todayMatch.Stage == RepaymentReminderStage.DueDay && state?.DueDayDismissed == true);

                    if (!dismissed)
                    {
                        DateTime todayStart = now.Date.AddHours(hour).AddMinutes(minute);
                        if (todayStart > now)
                        {
                            Consider(todayStart);
                        }
                        else if (state?.SnoozeUntil is DateTime snoozeUntil &&
                                 state.SnoozedStage == todayMatch.Stage &&
                                 snoozeUntil > now)
                        {
                            Consider(snoozeUntil);
                        }
                    }

                    // 跨零点自动校时：当日命中提前预告或还款日且尚未还清时，预约次日 00:00:00，
                    // 确保过零点后自动隐藏已过期的「今天记得哦」或切换「明日小预告」阶段
                    Consider(now.Date.AddDays(1));
                }
            }

            // 同步预约下一账期“提前一天”或“当天”的首次触发时刻，确保跨零点或次日按时唤醒
            for (int offset = 1; offset <= 65; offset++)
            {
                DateOnly day = today.AddDays(offset);
                var futureMatch = EvaluateDate(item, day);
                if (futureMatch == null) continue;

                string futureKey = BuildCycleStateKey(item.Id, futureMatch.CycleKey);
                if (store.CycleStates.TryGetValue(futureKey, out var futureState) && futureState.PaidForCycle)
                    continue;

                DateTime wakeAt = day.ToDateTime(new TimeOnly(hour, minute));
                Consider(wakeAt);
                break;
            }
        }

        return earliest;
    }

    /// <summary>
    /// 生成信用提醒卡片快照指纹（防止重复重建卡片打断交互菜单）
    /// </summary>
    public static string ComputeCardsFingerprint(IReadOnlyList<RepaymentAlertCardModel> cards)
    {
        const char fieldSep = '\u001F';
        const char recordSep = '\u001E';
        var sb = new StringBuilder(128);
        foreach (var c in cards)
        {
            sb.Append(c.ItemId).Append(fieldSep)
              .Append(c.Name).Append(fieldSep)
              .Append(c.Note).Append(fieldSep)
              .Append((int)c.Stage).Append(fieldSep)
              .Append(c.CycleKey).Append(fieldSep)
              .Append(c.DueDate.DayNumber).Append(fieldSep)
              .Append(c.IsPreview ? '1' : '0').Append(recordSep);
        }
        return sb.ToString();
    }
}
