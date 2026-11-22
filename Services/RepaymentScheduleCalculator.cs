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
}
