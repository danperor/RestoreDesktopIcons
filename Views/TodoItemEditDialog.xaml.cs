using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace RestoreDesktopIcons.Views;

public partial class TodoItemEditDialog : Window
{
    private static readonly WpfSolidColorBrush ErrorTextBrush = CreateFrozenBrush(0xDC, 0x26, 0x26);
    private static readonly WpfSolidColorBrush ErrorBgBrush = CreateFrozenBrush(0xFE, 0xF2, 0xF2);
    private static readonly WpfSolidColorBrush ErrorBorderBrush = CreateFrozenBrush(0xFE, 0xCA, 0xCA);
    private static readonly WpfSolidColorBrush OkTextBrush = CreateFrozenBrush(0x43, 0x38, 0xCA);
    private static readonly WpfSolidColorBrush OkBgBrush = CreateFrozenBrush(0xF5, 0xF3, 0xFF);
    private static readonly WpfSolidColorBrush OkBorderBrush = CreateFrozenBrush(0xDD, 0xD6, 0xFE);

    private static WpfSolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new WpfSolidColorBrush(WpfColor.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
    private sealed record RecurrenceKindOption(string Label, TodoRecurrenceKind Kind)
    {
        public override string ToString() => Label;
    }

    private sealed record WeekdayOption(string Label, int CronDayOfWeek)
    {
        public override string ToString() => Label;
    }

    private static readonly RecurrenceKindOption[] RecurrenceKindOptions =
    [
        new("每天", TodoRecurrenceKind.Daily),
        new("每个工作日（周一至周五）", TodoRecurrenceKind.Weekdays),
        new("每周固定一天", TodoRecurrenceKind.Weekly),
        new("每月固定日期", TodoRecurrenceKind.Monthly),
        new("高级 Cron 表达式", TodoRecurrenceKind.CustomCron)
    ];

    private static readonly WeekdayOption[] WeekdayOptions =
    [
        new("周一", 1),
        new("周二", 2),
        new("周三", 3),
        new("周四", 4),
        new("周五", 5),
        new("周六", 6),
        new("周日", 0)
    ];

    private readonly TodoMemoItemModel? _original;
    private readonly bool _isNewSeed;
    private bool _suppressRecurrenceEvents;

    public TodoMemoItemModel? ResultItem { get; private set; }

    public TodoItemEditDialog(TodoMemoItemModel? existing = null, bool isNewSeed = false)
    {
        InitializeComponent();
        _original = existing?.Clone();
        _isNewSeed = isNewSeed;

        _suppressRecurrenceEvents = true;
        try
        {
            for (int h = 0; h < 24; h++)
            {
                string hs = h.ToString("D2");
                CmbHour.Items.Add(hs);
                CmbRecHour.Items.Add(hs);
            }

            for (int m = 0; m < 60; m += 5)
            {
                string ms = m.ToString("D2");
                CmbMinute.Items.Add(ms);
                CmbRecMinute.Items.Add(ms);
            }

            CmbRecurrenceKind.ItemsSource = RecurrenceKindOptions;
            CmbRecWeekday.ItemsSource = WeekdayOptions;
            for (int d = 1; d <= 31; d++)
                CmbRecMonthDay.Items.Add(d);

            DateTime now = DateTime.Now;
            BuildPresetChips(now);

            // 周期默认初始值
            CmbRecurrenceKind.SelectedItem = RecurrenceKindOptions[0];
            CmbRecHour.Text = "09";
            CmbRecMinute.Text = "00";
            CmbRecWeekday.SelectedItem = WeekdayOptions[4]; // 默认周五
            CmbRecMonthDay.SelectedItem = Math.Clamp(now.Day, 1, 28);
            TxtCronExpression.Text = "0 9 * * 1-5";

            if (_original != null)
            {
                TxtDialogTitle.Text = isNewSeed ? "新建随手备忘" : "编辑随手备忘";
                TxtTitle.Text = _original.Title;
                TxtNote.Text = _original.Note;
                ChkHighPriority.IsChecked = _original.Priority == TodoMemoPriority.High;

                if (_original.Mode == TodoMemoReminderMode.Recurring)
                {
                    RbRecurring.IsChecked = true;
                    ApplyDateTimeToInputs(_original.RemindAt ?? now.AddHours(1));
                    LoadRecurrenceFromModel(_original);
                }
                else if (_original.Mode == TodoMemoReminderMode.Scheduled && _original.RemindAt.HasValue)
                {
                    RbScheduled.IsChecked = true;
                    ApplyDateTimeToInputs(_original.RemindAt.Value);
                }
                else
                {
                    RbSilentInbox.IsChecked = true;
                    ApplyDateTimeToInputs(now.AddHours(1));
                }
            }
            else
            {
                TxtDialogTitle.Text = "新建随手备忘";
                RbSilentInbox.IsChecked = true;
                ApplyDateTimeToInputs(now.AddHours(1));
            }
        }
        finally
        {
            _suppressRecurrenceEvents = false;
        }

        UpdateModePanels();
        UpdateCronPreview();

        Loaded += (_, _) =>
        {
            TxtTitle.Focus();
            TxtTitle.SelectAll();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
            }
        };
    }

    private void LoadRecurrenceFromModel(TodoMemoItemModel model)
    {
        var matchedKind = RecurrenceKindOptions.FirstOrDefault(k => k.Kind == model.RecurrenceKind) ?? RecurrenceKindOptions[0];
        CmbRecurrenceKind.SelectedItem = matchedKind;

        if (!string.IsNullOrWhiteSpace(model.CronExpression))
        {
            TxtCronExpression.Text = model.CronExpression;
        }

        if (model.RecurrenceKind != TodoRecurrenceKind.CustomCron &&
            TodoMemoScheduleEngine.TryExtractPresetParameters(
                model.RecurrenceKind,
                model.CronExpression,
                out int h,
                out int m,
                out int dow,
                out int dom))
        {
            CmbRecHour.Text = h.ToString("D2");
            CmbRecMinute.Text = m.ToString("D2");
            CmbRecWeekday.SelectedItem = WeekdayOptions.FirstOrDefault(w => w.CronDayOfWeek == dow) ?? WeekdayOptions[0];
            CmbRecMonthDay.SelectedItem = Math.Clamp(dom, 1, 31);
        }
    }

    private void BuildPresetChips(DateTime now)
    {
        PresetsPanel.Children.Clear();
        var chipStyle = (Style)FindResource("PresetChipBtn");

        foreach (var opt in TodoMemoScheduleEngine.BuildQuickAddPresets(now))
        {
            var capturedOpt = opt;
            var btn = new WpfButton
            {
                Content = opt.Label,
                Style = chipStyle
            };
            // B07 修复：相对偏移型快捷胶囊在点击瞬间按实时 DateTime.Now 计算
            btn.Click += (_, _) => ApplyDateTimeToInputs(capturedOpt.ResolveTargetTime(DateTime.Now));
            PresetsPanel.Children.Add(btn);
        }
    }

    private void ApplyDateTimeToInputs(DateTime target)
    {
        DpDate.SelectedDate = target.Date;
        CmbHour.Text = target.Hour.ToString("D2");
        CmbMinute.Text = target.Minute.ToString("D2");
    }

    private void ReminderMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateModePanels();
        UpdateCronPreview();
    }

    private void RecurrenceInputs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRecurrenceEvents) return;
        UpdateModePanels();
        UpdateCronPreview();
    }

    private void RecurrenceText_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppressRecurrenceEvents || !IsLoaded) return;
        UpdateCronPreview();
    }

    private TodoRecurrenceKind GetSelectedRecurrenceKind()
    {
        return CmbRecurrenceKind.SelectedItem is RecurrenceKindOption opt
            ? opt.Kind
            : TodoRecurrenceKind.Daily;
    }

    private void UpdateModePanels()
    {
        if (SchedulePanel == null || RecurringPanel == null) return;

        SchedulePanel.Visibility = RbScheduled.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;

        bool isRecurring = RbRecurring.IsChecked == true;
        RecurringPanel.Visibility = isRecurring ? Visibility.Visible : Visibility.Collapsed;

        if (!isRecurring) return;

        var kind = GetSelectedRecurrenceKind();
        PanelRecurrenceTime.Visibility = kind == TodoRecurrenceKind.CustomCron ? Visibility.Collapsed : Visibility.Visible;
        PanelRecurrenceWeekday.Visibility = kind == TodoRecurrenceKind.Weekly ? Visibility.Visible : Visibility.Collapsed;
        PanelRecurrenceMonthDay.Visibility = kind == TodoRecurrenceKind.Monthly ? Visibility.Visible : Visibility.Collapsed;
        PanelCustomCron.Visibility = kind == TodoRecurrenceKind.CustomCron ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool TryBuildActiveCronExpression(out string cronExpression, out string? errorMessage)
    {
        cronExpression = string.Empty;
        errorMessage = null;

        var kind = GetSelectedRecurrenceKind();
        if (kind == TodoRecurrenceKind.CustomCron)
        {
            string raw = TxtCronExpression.Text?.Trim() ?? string.Empty;
            if (!TodoMemoScheduleEngine.TryParseCron(raw, out _, out errorMessage))
                return false;

            cronExpression = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return true;
        }

        if (!int.TryParse(CmbRecHour.Text?.Trim(), out int hour) || hour < 0 || hour > 23)
        {
            errorMessage = "请输入有效的触发小时（00 ~ 23）。";
            return false;
        }

        if (!int.TryParse(CmbRecMinute.Text?.Trim(), out int minute) || minute < 0 || minute > 59)
        {
            errorMessage = "请输入有效的触发分钟（00 ~ 59）。";
            return false;
        }

        int dow = CmbRecWeekday.SelectedItem is WeekdayOption wOpt ? wOpt.CronDayOfWeek : 1;
        int dom = CmbRecMonthDay.SelectedItem is int d ? d : 1;

        cronExpression = TodoMemoScheduleEngine.BuildPresetCronExpression(kind, hour, minute, dow, dom);
        return TodoMemoScheduleEngine.TryParseCron(cronExpression, out _, out errorMessage);
    }

    private void UpdateCronPreview()
    {
        if (TxtCronPreview == null || RbRecurring.IsChecked != true) return;

        if (!TryBuildActiveCronExpression(out string cronExpr, out string? err))
        {
            TxtCronPreview.Text = $"⚠ {err}";
            TxtCronPreview.Foreground = ErrorTextBrush;
            CronPreviewBorder.Background = ErrorBgBrush;
            CronPreviewBorder.BorderBrush = ErrorBorderBrush;
            return;
        }

        DateTime now = DateTime.Now;
        var upcoming = TodoMemoScheduleEngine.GetUpcomingCronOccurrences(cronExpr, now, count: 2);
        if (upcoming.Count == 0)
        {
            TxtCronPreview.Text = $"⚠ 表达式「{cronExpr}」无法匹配到未来触发时刻，请检查规则。";
            TxtCronPreview.Foreground = ErrorTextBrush;
            CronPreviewBorder.Background = ErrorBgBrush;
            CronPreviewBorder.BorderBrush = ErrorBorderBrush;
            return;
        }

        string nextStr = string.Join("  →  ", upcoming.Select(dt => TodoMemoScheduleEngine.FormatFriendlyDateTime(dt, now)));
        TxtCronPreview.Text = $"✓ Cron: {cronExpr}   |   未来触发：{nextStr}";
        TxtCronPreview.Foreground = OkTextBrush;
        CronPreviewBorder.Background = OkBgBrush;
        CronPreviewBorder.BorderBrush = OkBorderBrush;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string title = TxtTitle.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            ModernMessageBox.ShowWarning("请先填写待办事项标题。", "提示", this);
            TxtTitle.Focus();
            return;
        }

        DateTime now = DateTime.Now;
        bool isCreatingNew = _original == null || _isNewSeed;

        TodoMemoReminderMode mode;
        DateTime? remindAt = null;
        TodoRecurrenceKind recKind = TodoRecurrenceKind.Daily;
        string cronExpr = string.Empty;

        if (RbRecurring.IsChecked == true)
        {
            if (!TryBuildActiveCronExpression(out cronExpr, out string? cronErr))
            {
                ModernMessageBox.ShowWarning(cronErr ?? "Cron 表达式无效，请检查后重试。", "周期规则提示", this);
                return;
            }

            DateTime? computedNext = TodoMemoScheduleEngine.GetNextCronOccurrence(cronExpr, now);
            if (!computedNext.HasValue)
            {
                ModernMessageBox.ShowWarning("该 Cron 规则在未来无法产生有效触发时间，请调整后重试。", "周期规则提示", this);
                return;
            }

            mode = TodoMemoReminderMode.Recurring;
            recKind = GetSelectedRecurrenceKind();

            // 编辑已有周期项且规则未变、且尚有未过期/待处理 RemindAt 时保留原 RemindAt；否则按 Cron 重算下次触发时刻
            bool ruleUnchanged = !isCreatingNew &&
                                 _original?.Mode == TodoMemoReminderMode.Recurring &&
                                 string.Equals(_original.CronExpression, cronExpr, StringComparison.Ordinal);

            remindAt = ruleUnchanged && _original!.RemindAt.HasValue
                ? _original.RemindAt.Value
                : computedNext.Value;
        }
        else if (RbScheduled.IsChecked == true)
        {
            if (DpDate.SelectedDate is not DateTime selectedDate)
            {
                ModernMessageBox.ShowWarning("请先选择提醒日期。", "提示", this);
                return;
            }

            if (!int.TryParse(CmbHour.Text?.Trim(), out int hour) || hour < 0 || hour > 23)
            {
                ModernMessageBox.ShowWarning("请输入有效的小时数（00 ~ 23）。", "提示", this);
                CmbHour.Focus();
                return;
            }

            if (!int.TryParse(CmbMinute.Text?.Trim(), out int minute) || minute < 0 || minute > 59)
            {
                ModernMessageBox.ShowWarning("请输入有效的分钟数（00 ~ 59）。", "提示", this);
                CmbMinute.Focus();
                return;
            }

            DateTime chosen = selectedDate.Date.AddHours(hour).AddMinutes(minute);
            bool timeChanged = isCreatingNew ||
                               _original?.Mode != TodoMemoReminderMode.Scheduled ||
                               _original.RemindAt != chosen;

            // B07 修复：新建或修改了提醒时刻时校验必须晚于当前时间（仅改标题/备注的已逾期旧项允许直接保存）
            if (timeChanged && chosen <= now)
            {
                ModernMessageBox.ShowWarning("提醒时间必须晚于当前时间，请重新选择。", "时间提示", this);
                return;
            }

            mode = TodoMemoReminderMode.Scheduled;
            remindAt = chosen;
        }
        else
        {
            mode = TodoMemoReminderMode.SilentInbox;
        }

        var result = _original?.Clone() ?? new TodoMemoItemModel
        {
            Id = Guid.NewGuid().ToString("N"),
            CreatedAt = now,
            Status = TodoMemoStatus.Active
        };

        result.Title = title;
        result.Note = TxtNote.Text.Trim();
        result.Priority = ChkHighPriority.IsChecked == true ? TodoMemoPriority.High : TodoMemoPriority.Normal;
        result.Mode = mode;
        result.RemindAt = remindAt;
        result.RecurrenceKind = recKind;
        result.CronExpression = cronExpr;
        result.UpdatedAt = now;

        ResultItem = result;
        DialogResult = true;
        Close();
    }
}
