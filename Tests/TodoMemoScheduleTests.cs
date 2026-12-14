#if DEBUG
using System.Text;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;

namespace RestoreDesktopIcons.Tests;

/// <summary>
/// 随手备忘调度、Cronos 周期计算、暂搁改期与卡片指纹防抖单元测试：
/// 零 UI、零文件系统、零实时时钟依赖。
/// </summary>
internal static class TodoMemoScheduleTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static (int Passed, int Failed, string Report) RunAll()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("T01_静默收纳模式永不主动弹窗_但可在手动唤出列表中正常查看", T01_SilentInboxNeverAutoPopsButAppearsInManualPeek),
            ("T02_定时提醒边界判定_未到点静默_到点及逾期立即触发", T02_ScheduledExactAndOverdueTriggerBoundary),
            ("T03_搁置待办重设下次提醒时间_立即静默并在新时间到达后再次触发", T03_DeferResetsTriggerAndFiresAgainAtNextTime),
            ("T04_定时转静默_标记完成与撤回恢复全链路状态流转", T04_SilentCompleteAndRestoreLifecycle),
            ("T05_到期卡片优先级与时间排序稳定性校验", T05_DueAndManualPeekSortingDeterminism),
            ("T06_全天候边界时刻快捷预设与相对偏移延迟结算防过期", T06_QuickTimePresetsAndLiveRelativeResolution),
            ("T07_Cronos周期解析_工作日跨周末_6段含秒与非法格式拦截", T07_CronosParsingPresetsAndValidation),
            ("T08_周期重复完成推进_按期完成_提前完成_逾期多天完成不积压", T08_RecurringCompleteAdvancesCleanlyInAllScenarios),
            ("T09_周期项暂搁仅推迟当期_保留CronExpression完成后正常回归周期", T09_RecurringDeferPreservesCronAndResumesNextCycle),
            ("T10_浮窗指纹防抖与到点跃迁签名检测", T10_FingerprintDeduplicationAndDueSignatureTransition),
            ("T11_信用守护ComputeNextWakeTime精准唤醒时刻计算", T11_RepaymentNextWakeTimeCalculation),
            ("T12_信用与备忘跨零点00点自动唤醒_不留过期卡片且更新相对日期文案", T12_MidnightRolloverWakePreventsStaleCardsAndLabels),
            ("T13_含冒号分号标题指纹防碰撞与转静默清空Cron一致性", T13_ControlCharFingerprintAndSilentCronCleanup)
        };

        int passed = 0;
        int failed = 0;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"TodoMemoScheduleEngine & Cronos 单元测试报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine("============================================================");

        foreach (var (name, run) in tests)
        {
            try
            {
                run();
                passed++;
                sb.AppendLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                sb.AppendLine($"[FAIL] {name}");
                sb.AppendLine($"       -> {ex.Message}");
            }
        }

        sb.AppendLine("------------------------------------------------------------");
        sb.AppendLine($"备忘与周期调度测试总计: {tests.Length} 项 | 通过: {passed} | 失败: {failed}");
        sb.AppendLine("============================================================");
        return (passed, failed, sb.ToString());
    }

    private static void T01_SilentInboxNeverAutoPopsButAppearsInManualPeek()
    {
        var now = new DateTime(2026, 12, 9, 10, 0, 0);
        var silent = new TodoMemoItemModel
        {
            Id = "m1",
            Title = "整理老项目归档目录",
            Mode = TodoMemoReminderMode.SilentInbox,
            RemindAt = null,
            Status = TodoMemoStatus.Active,
            CreatedAt = now.AddDays(-2)
        };

        Assert(!TodoMemoScheduleEngine.ShouldTriggerPopup(silent, now), "静默收纳项在当前时刻不应主动弹窗");
        Assert(!TodoMemoScheduleEngine.ShouldTriggerPopup(silent, now.AddYears(1)), "静默收纳项在任意未来时刻都不应主动弹窗");
        Assert(TodoMemoScheduleEngine.ComputeNextWakeTime([silent], now) == null, "仅静默收纳项时下次唤醒时刻应为 null（0 空转）");

        var due = TodoMemoScheduleEngine.SelectDueItems([silent], now);
        Assert(due.Count == 0, "到期列表不应包含静默收纳项");

        var peek = TodoMemoScheduleEngine.SelectManualPeekItems([silent], now);
        Assert(peek.Count == 1 && peek[0].Id == "m1", "手动一键唤出列表应包含静默收纳项");
    }

    private static void T02_ScheduledExactAndOverdueTriggerBoundary()
    {
        var remindAt = new DateTime(2026, 12, 9, 14, 30, 0);
        var item = new TodoMemoItemModel
        {
            Id = "s1",
            Title = "提交采购合同审批",
            Mode = TodoMemoReminderMode.Scheduled,
            RemindAt = remindAt,
            Status = TodoMemoStatus.Active
        };

        Assert(!TodoMemoScheduleEngine.ShouldTriggerPopup(item, remindAt.AddSeconds(-1)), "差 1 秒到点时不应提前弹窗");
        Assert(TodoMemoScheduleEngine.ComputeNextWakeTime([item], remindAt.AddSeconds(-1)) == remindAt, "未到点时应精准预约 remindAt");
        Assert(TodoMemoScheduleEngine.ShouldTriggerPopup(item, remindAt), "精确到点时刻应立即触发");
        Assert(TodoMemoScheduleEngine.ComputeNextItemRemindAt([item], remindAt) == null, "已到点项不应作为未来提醒展示在侧边栏");
        Assert(TodoMemoScheduleEngine.ComputeNextWakeTime([item], remindAt) == remindAt.Date.AddDays(1),
            "已到点活跃项只预约次日 00:00 零点刷新相对日期文案，绝不返回 <= now 导致紧循环");
        Assert(TodoMemoScheduleEngine.ShouldTriggerPopup(item, remindAt.AddHours(5)), "休眠/关机错过后开机逾期 5 小时仍应补弹提醒");
    }

    private static void T03_DeferResetsTriggerAndFiresAgainAtNextTime()
    {
        var t0 = new DateTime(2026, 12, 9, 10, 0, 0);
        var item = new TodoMemoItemModel
        {
            Id = "d1",
            Title = "联系供应商确认发货单",
            Mode = TodoMemoReminderMode.Scheduled,
            RemindAt = t0,
            Status = TodoMemoStatus.Active
        };

        Assert(TodoMemoScheduleEngine.ShouldTriggerPopup(item, t0), "首次到点应触发");

        var tNext = t0.AddHours(2);
        TodoMemoScheduleEngine.DeferTo(item, tNext, t0.AddMinutes(1));

        Assert(item.Mode == TodoMemoReminderMode.Scheduled, "搁置设定时间后应为定时提醒模式");
        Assert(item.DeferCount == 1, "搁置次数应递增为 1");
        Assert(!TodoMemoScheduleEngine.ShouldTriggerPopup(item, t0.AddMinutes(1)), "搁置后应立即隐身不再触发");
        Assert(!TodoMemoScheduleEngine.ShouldTriggerPopup(item, tNext.AddSeconds(-1)), "新时间未到前应保持静默");
        Assert(TodoMemoScheduleEngine.ShouldTriggerPopup(item, tNext), "到达新设定的下次提醒时间后必须再次弹出");

        var tTomorrow = new DateTime(2026, 12, 10, 9, 0, 0);
        TodoMemoScheduleEngine.DeferTo(item, tTomorrow, tNext.AddMinutes(2));
        Assert(item.DeferCount == 2, "二次搁置后次数应为 2");
        Assert(!TodoMemoScheduleEngine.ShouldTriggerPopup(item, tNext.AddHours(3)), "二次搁置期间保持静默");
        Assert(TodoMemoScheduleEngine.ShouldTriggerPopup(item, tTomorrow), "次日 09:00 再次准确唤醒");
    }

    private static void T04_SilentCompleteAndRestoreLifecycle()
    {
        var now = new DateTime(2026, 12, 9, 15, 0, 0);
        var item = new TodoMemoItemModel
        {
            Id = "l1",
            Title = "更新服务器证书",
            Mode = TodoMemoReminderMode.Scheduled,
            RemindAt = now,
            Status = TodoMemoStatus.Active
        };

        TodoMemoScheduleEngine.MoveToSilentInbox(item, now);
        Assert(item.Mode == TodoMemoReminderMode.SilentInbox && item.RemindAt == null, "转为静默收纳后应清空定时时间");
        Assert(!TodoMemoScheduleEngine.ShouldTriggerPopup(item, now.AddHours(1)), "转为静默后不再主动弹窗");

        bool advanced = TodoMemoScheduleEngine.CompleteOrAdvance(item, now.AddMinutes(10));
        Assert(!advanced && item.Status == TodoMemoStatus.Completed && item.CompletedAt.HasValue, "普通待办完成应归档为 Completed");
        Assert(TodoMemoScheduleEngine.SelectManualPeekItems([item], now.AddMinutes(11)).Count == 0, "已完成项不应再出现在活跃浮窗中");

        var nextTime = now.AddHours(3);
        TodoMemoScheduleEngine.RestoreToActive(item, nextTime, now.AddMinutes(15));
        Assert(item.Status == TodoMemoStatus.Active && item.CompletedAt == null, "恢复后应回到活跃状态");
        Assert(item.Mode == TodoMemoReminderMode.Scheduled && item.RemindAt == nextTime, "带时间恢复应进入定时模式");
        Assert(TodoMemoScheduleEngine.ShouldTriggerPopup(item, nextTime), "恢复后的新提醒时间到点应正常触发");
    }

    private static void T05_DueAndManualPeekSortingDeterminism()
    {
        var now = new DateTime(2026, 12, 9, 16, 0, 0);
        var items = new List<TodoMemoItemModel>
        {
            new() { Id = "normal_late", Title = "普通晚到点", Priority = TodoMemoPriority.Normal, Mode = TodoMemoReminderMode.Scheduled, RemindAt = now.AddMinutes(-5) },
            new() { Id = "normal_early", Title = "普通早到点", Priority = TodoMemoPriority.Normal, Mode = TodoMemoReminderMode.Scheduled, RemindAt = now.AddMinutes(-60) },
            new() { Id = "high_late", Title = "重要晚到点", Priority = TodoMemoPriority.High, Mode = TodoMemoReminderMode.Scheduled, RemindAt = now.AddMinutes(-2) },
            new() { Id = "high_early", Title = "重要早到点", Priority = TodoMemoPriority.High, Mode = TodoMemoReminderMode.Scheduled, RemindAt = now.AddMinutes(-30) },
            new() { Id = "future_high", Title = "重要未到期", Priority = TodoMemoPriority.High, Mode = TodoMemoReminderMode.Scheduled, RemindAt = now.AddHours(2) },
            new() { Id = "silent_normal", Title = "静默收纳项", Priority = TodoMemoPriority.Normal, Mode = TodoMemoReminderMode.SilentInbox }
        };

        var due = TodoMemoScheduleEngine.SelectDueItems(items, now);
        Assert(due.Count == 4, "应精准筛出 4 条已到期项");
        Assert(due[0].Id == "high_early", "第 1 位应为重要且最早到期");
        Assert(due[1].Id == "high_late", "第 2 位应为重要且较晚到期");
        Assert(due[2].Id == "normal_early", "第 3 位应为普通且最早到期");
        Assert(due[3].Id == "normal_late", "第 4 位应为普通且较晚到期");

        var peek = TodoMemoScheduleEngine.SelectManualPeekItems(items, now);
        Assert(peek.Count == 6, "手动唤出应包含全部 6 条活跃项");
        Assert(peek[0].Id == "high_early", "手动唤出首位应为已到期重要项");
        Assert(peek[4].Id == "future_high", "未到期重要定时项应排在普通静默收纳项之前");
        Assert(peek[5].Id == "silent_normal", "普通静默收纳项排在末尾");
    }

    private static void T06_QuickTimePresetsAndLiveRelativeResolution()
    {
        DateTime[] probes =
        [
            new(2026, 12, 9, 0, 5, 0),
            new(2026, 12, 9, 9, 0, 0),
            new(2026, 12, 9, 17, 50, 0),
            new(2026, 12, 9, 18, 0, 0),
            new(2026, 12, 9, 20, 50, 0),
            new(2026, 12, 9, 23, 55, 0)
        ];

        foreach (var probe in probes)
        {
            var deferOpts = TodoMemoScheduleEngine.BuildQuickDeferOptions(probe);
            Assert(deferOpts.Count >= 5, $"时刻 {probe:HH:mm} 快捷搁置选项数量不足");
            foreach (var opt in deferOpts)
            {
                DateTime resolved = opt.ResolveTargetTime(probe);
                Assert(resolved > probe,
                    $"时刻 {probe:HH:mm} 生成的快捷搁置项「{opt.Label}」({resolved:yyyy-MM-dd HH:mm}) 未严格晚于当前时间");
            }

            // B07 核心验证：窗口打开 45 分钟后再结算相对偏移预设「30分钟后」，依然严格晚于当前实时时刻！
            var addPresets = TodoMemoScheduleEngine.BuildQuickAddPresets(probe);
            var relative30 = addPresets.First(o => o.IsRelative);
            DateTime laterNow = probe.AddMinutes(45);
            DateTime liveResolved = relative30.ResolveTargetTime(laterNow);
            Assert(liveResolved == laterNow.AddMinutes(30) && liveResolved > laterNow,
                "相对偏移型预设应在保存瞬间按实时时间结算，绝不因窗口久置变过去时间");
        }
    }

    private static void T07_CronosParsingPresetsAndValidation()
    {
        // 1. 预设构造与反解析
        string weekdaysCron = TodoMemoScheduleEngine.BuildPresetCronExpression(TodoRecurrenceKind.Weekdays, 9, 30);
        Assert(weekdaysCron == "30 9 * * 1-5", $"工作日 Cron 不符: {weekdaysCron}");
        Assert(TodoMemoScheduleEngine.TryExtractPresetParameters(TodoRecurrenceKind.Weekdays, weekdaysCron, out int h, out int m, out _, out _)
               && h == 9 && m == 30, "预设反解析应准确还原 09:30");

        // 2. 周五 10:00 之后的下一个工作日 09:30 应自动跳过周六日直达下周一！
        // 2026-12-11 是周五
        var fridayMorning = new DateTime(2026, 12, 11, 10, 0, 0);
        DateTime? nextWorkday = TodoMemoScheduleEngine.GetNextCronOccurrence(weekdaysCron, fridayMorning, TimeZoneInfo.Utc);
        Assert(nextWorkday == new DateTime(2026, 12, 14, 9, 30, 0),
            $"周五 10:00 后下一个工作日应为周一 2026-12-14 09:30，实际={nextWorkday}");

        // 3. 6 段含秒 Cron 表达式支持
        var baseTime = new DateTime(2026, 12, 9, 10, 0, 10);
        DateTime? nextSec = TodoMemoScheduleEngine.GetNextCronOccurrence("*/15 * * * * *", baseTime, TimeZoneInfo.Utc);
        Assert(nextSec == new DateTime(2026, 12, 9, 10, 0, 15), $"6 段含秒 Cron 应命中 10:00:15，实际={nextSec}");

        // 4. 非法表达式拦截
        Assert(!TodoMemoScheduleEngine.TryParseCron("99 * * * *", out _, out _), "非法分钟 99 应拦截");
        Assert(!TodoMemoScheduleEngine.TryParseCron("* * *", out _, out _), "不足 5 段应拦截");
        Assert(!TodoMemoScheduleEngine.TryParseCron("", out _, out _), "空表达式应拦截");
    }

    private static void T08_RecurringCompleteAdvancesCleanlyInAllScenarios()
    {
        var tz = TimeZoneInfo.Utc;
        string daily9 = "0 9 * * *";

        // 场景 A：按期完成（09:00 到点，09:15 点本期搞定 -> 次日 09:00）
        var itemA = new TodoMemoItemModel
        {
            Id = "rA",
            Title = "每日晨会检查",
            Mode = TodoMemoReminderMode.Recurring,
            RecurrenceKind = TodoRecurrenceKind.Daily,
            CronExpression = daily9,
            RemindAt = new DateTime(2026, 12, 9, 9, 0, 0),
            Status = TodoMemoStatus.Active
        };
        bool advA = TodoMemoScheduleEngine.CompleteOrAdvance(itemA, new DateTime(2026, 12, 9, 9, 15, 0), tz);
        Assert(advA && itemA.Status == TodoMemoStatus.Active, "周期项完成应自动滚入下期且保持 Active");
        Assert(itemA.RemindAt == new DateTime(2026, 12, 10, 9, 0, 0), $"按期完成应推进到次日 09:00，实际={itemA.RemindAt}");
        Assert(itemA.CompletedOccurrencesCount == 1, "累计完成期数应为 1");

        // 场景 B：提前完成（08:30 提前手动完成今天 09:00 的任务 -> 跳过今天 09:00 直达明天 09:00）
        var itemB = new TodoMemoItemModel
        {
            Id = "rB",
            Title = "提前搞定日报",
            Mode = TodoMemoReminderMode.Recurring,
            RecurrenceKind = TodoRecurrenceKind.Daily,
            CronExpression = daily9,
            RemindAt = new DateTime(2026, 12, 9, 9, 0, 0),
            Status = TodoMemoStatus.Active
        };
        TodoMemoScheduleEngine.CompleteOrAdvance(itemB, new DateTime(2026, 12, 9, 8, 30, 0), tz);
        Assert(itemB.RemindAt == new DateTime(2026, 12, 10, 9, 0, 0), $"提前完成应直接跳过今天 09:00 推至明天 09:00，实际={itemB.RemindAt}");

        // 场景 C：出差逾期 3 天（原定 12/06 09:00，12/09 10:00 回来点搞定 -> 直接推进到 12/10 09:00 不重复弹 07/08/09）
        var itemC = new TodoMemoItemModel
        {
            Id = "rC",
            Title = "出差回来核对",
            Mode = TodoMemoReminderMode.Recurring,
            RecurrenceKind = TodoRecurrenceKind.Daily,
            CronExpression = daily9,
            RemindAt = new DateTime(2026, 12, 6, 9, 0, 0),
            Status = TodoMemoStatus.Active
        };
        TodoMemoScheduleEngine.CompleteOrAdvance(itemC, new DateTime(2026, 12, 9, 10, 0, 0), tz);
        Assert(itemC.RemindAt == new DateTime(2026, 12, 10, 9, 0, 0), $"逾期多天完成应推至明天 09:00，实际={itemC.RemindAt}");
    }

    private static void T09_RecurringDeferPreservesCronAndResumesNextCycle()
    {
        var tz = TimeZoneInfo.Utc;
        var item = new TodoMemoItemModel
        {
            Id = "rDefer",
            Title = "每周五周报",
            Mode = TodoMemoReminderMode.Recurring,
            RecurrenceKind = TodoRecurrenceKind.Weekly,
            CronExpression = "0 17 * * 5",
            RemindAt = new DateTime(2026, 12, 11, 17, 0, 0), // 周五 17:00
            Status = TodoMemoStatus.Active
        };

        // 周五 17:05 暂时没空，暂搁 2 小时到 19:05
        var snoozeTo = new DateTime(2026, 12, 11, 19, 5, 0);
        TodoMemoScheduleEngine.DeferTo(item, snoozeTo, new DateTime(2026, 12, 11, 17, 5, 0));

        Assert(item.Mode == TodoMemoReminderMode.Recurring, "周期项暂搁后必须保持 Recurring 模式");
        Assert(item.CronExpression == "0 17 * * 5", "周期项暂搁绝不能破坏原有 CronExpression");
        Assert(item.RemindAt == snoozeTo && item.DeferCount == 1, "当期提醒应暂搁至 19:05 且暂搁次数为 1");

        // 19:10 完成本期 -> 应回到正常下周五 12/18 17:00，且 DeferCount 清零
        TodoMemoScheduleEngine.CompleteOrAdvance(item, new DateTime(2026, 12, 11, 19, 10, 0), tz);
        Assert(item.RemindAt == new DateTime(2026, 12, 18, 17, 0, 0), $"完成后应回归下周五 17:00，实际={item.RemindAt}");
        Assert(item.DeferCount == 0, "进入新周期后暂搁次数应归零");
    }

    private static void T10_FingerprintDeduplicationAndDueSignatureTransition()
    {
        var t0 = new DateTime(2026, 12, 9, 14, 0, 0);
        var item = new TodoMemoItemModel
        {
            Id = "fp1",
            Title = "发报价单",
            Mode = TodoMemoReminderMode.Scheduled,
            RemindAt = t0.AddMinutes(10),
            Status = TodoMemoStatus.Active
        };

        string sigBefore = TodoMemoScheduleEngine.ComputeDueSignature([item], t0);
        string sigAfter = TodoMemoScheduleEngine.ComputeDueSignature([item], t0.AddMinutes(10));
        Assert(sigBefore == string.Empty && !string.IsNullOrEmpty(sigAfter), "跨过到点时刻必须产生不同的到期签名以通知托盘与侧边栏刷新");

        var card1 = TodoMemoScheduleEngine.BuildAlertCard(item, t0.AddMinutes(10), isManualPeek: false);
        var card2 = TodoMemoScheduleEngine.BuildAlertCard(item, t0.AddMinutes(11), isManualPeek: false);
        string fp1 = TodoMemoScheduleEngine.ComputeCardsFingerprint([card1], false);
        string fp2 = TodoMemoScheduleEngine.ComputeCardsFingerprint([card2], false);
        Assert(fp1 == fp2, "同一天内内容未变时卡片指纹应保持稳定，避免无谓清空重建打断交互菜单");

        item.Note = "补充了新价格";
        var card3 = TodoMemoScheduleEngine.BuildAlertCard(item, t0.AddMinutes(11), isManualPeek: false);
        string fp3 = TodoMemoScheduleEngine.ComputeCardsFingerprint([card3], false);
        Assert(fp3 != fp2, "备注变化后指纹必须改变以触发 UI 刷新");
    }

    private static void T11_RepaymentNextWakeTimeCalculation()
    {
        var store = new RepaymentStoreModel
        {
            Items =
            [
                new RepaymentItemModel
                {
                    Id = "card1",
                    Name = "招行信用卡",
                    RepaymentDay = 10,
                    ReminderHour = 9,
                    ReminderMinute = 0,
                    IsEnabled = true
                }
            ]
        };

        // 12月9日 08:00（提前一天 09:00 之前） -> 下次唤醒应精准为 12月9日 09:00
        var morning = new DateTime(2026, 12, 9, 8, 0, 0);
        DateTime? wake1 = RepaymentScheduleCalculator.ComputeNextWakeTime(store, morning);
        Assert(wake1 == new DateTime(2026, 12, 9, 9, 0, 0), $"提前一天早上应预约当日 09:00，实际={wake1}");

        // 12月9日 09:30 用户延后 30 分钟至 10:00 -> 下次唤醒应精准为 10:00
        store.CycleStates["card1_2026-12"] = new RepaymentCycleStateModel
        {
            SnoozeUntil = new DateTime(2026, 12, 9, 10, 0, 0),
            SnoozedStage = RepaymentReminderStage.DayBefore
        };
        DateTime? wake2 = RepaymentScheduleCalculator.ComputeNextWakeTime(store, new DateTime(2026, 12, 9, 9, 30, 0));
        Assert(wake2 == new DateTime(2026, 12, 9, 10, 0, 0), $"延后中应精准预约 SnoozeUntil 10:00，实际={wake2}");

        // 标记 2026-12 本月已还 -> 下次唤醒应直达 2027-01-09 09:00（下月提前一天）
        store.CycleStates["card1_2026-12"].PaidForCycle = true;
        DateTime? wake3 = RepaymentScheduleCalculator.ComputeNextWakeTime(store, new DateTime(2026, 12, 9, 10, 5, 0));
        Assert(wake3 == new DateTime(2027, 1, 9, 9, 0, 0), $"本月已还后应精准预约下月提前一天 2027-01-09 09:00，实际={wake3}");
    }

    private static void T12_MidnightRolloverWakePreventsStaleCardsAndLabels()
    {
        // 1. 信用守护：12月10日还款日当天 10:00 浮窗已弹出（未还清）-> 必须预约 12月11日 00:00:00 自动清除过期卡片！
        var creditStore = new RepaymentStoreModel
        {
            Items =
            [
                new RepaymentItemModel
                {
                    Id = "c_midnight",
                    Name = "中行信用卡",
                    RepaymentDay = 10,
                    ReminderHour = 9,
                    ReminderMinute = 0,
                    IsEnabled = true
                }
            ]
        };
        var dueDayMorning = new DateTime(2026, 12, 10, 10, 0, 0);
        DateTime? creditMidnightWake = RepaymentScheduleCalculator.ComputeNextWakeTime(creditStore, dueDayMorning);
        Assert(creditMidnightWake == new DateTime(2026, 12, 11, 0, 0, 0),
            $"还款日当天弹窗后必须预约次日 00:00:00 零点清窗，实际={creditMidnightWake}");

        // 2. 随手备忘：有 3 天后的定时项 -> UI 展示时刻仍是 3 天后，而单闹钟唤醒为次日 00:00 刷新「明天/今天」文案
        var now = new DateTime(2026, 12, 9, 14, 0, 0);
        var threeDaysLater = new DateTime(2026, 12, 12, 9, 30, 0);
        var todo = new TodoMemoItemModel
        {
            Id = "t_midnight",
            Title = "提交季度汇报",
            Mode = TodoMemoReminderMode.Scheduled,
            RemindAt = threeDaysLater,
            Status = TodoMemoStatus.Active
        };
        Assert(TodoMemoScheduleEngine.ComputeNextItemRemindAt([todo], now) == threeDaysLater,
            "侧边栏展示的真实下次提醒时刻应为 12/12 09:30，不能被内部零点校时污染");
        Assert(TodoMemoScheduleEngine.ComputeNextWakeTime([todo], now) == new DateTime(2026, 12, 10, 0, 0, 0),
            "单闹钟应在次日 00:00:00 唤醒刷新相对日期文案");
    }

    private static void T13_ControlCharFingerprintAndSilentCronCleanup()
    {
        var now = new DateTime(2026, 12, 9, 10, 0, 0);

        // 1. 含冒号与分号的易碰撞标题/备注组合必须产生不同指纹
        var itemA = new TodoMemoItemModel { Id = "1", Title = "A:B", Note = "C", Mode = TodoMemoReminderMode.SilentInbox };
        var itemB = new TodoMemoItemModel { Id = "1", Title = "A", Note = "B:C", Mode = TodoMemoReminderMode.SilentInbox };
        string fpA = TodoMemoScheduleEngine.ComputeCardsFingerprint([TodoMemoScheduleEngine.BuildAlertCard(itemA, now, true)], true);
        string fpB = TodoMemoScheduleEngine.ComputeCardsFingerprint([TodoMemoScheduleEngine.BuildAlertCard(itemB, now, true)], true);
        Assert(fpA != fpB, "使用控制字符分隔后，标题与备注中的冒号绝不应引起指纹碰撞");

        // 2. 周期项转为静默收纳后应同步清空 CronExpression，与 UpsertItem 保持一致
        var recurring = new TodoMemoItemModel
        {
            Id = "2",
            Title = "每日检查",
            Mode = TodoMemoReminderMode.Recurring,
            CronExpression = "0 9 * * *",
            RemindAt = now.AddHours(1)
        };
        TodoMemoScheduleEngine.MoveToSilentInbox(recurring, now);
        Assert(recurring.Mode == TodoMemoReminderMode.SilentInbox &&
               recurring.RemindAt == null &&
               string.IsNullOrEmpty(recurring.CronExpression),
            "转为静默收纳后 RemindAt 与 CronExpression 均应清空保持状态一致");
    }
}
#endif
