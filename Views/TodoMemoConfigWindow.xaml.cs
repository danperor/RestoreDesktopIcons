using System.Collections.ObjectModel;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using WpfButton = System.Windows.Controls.Button;
using WpfMenuItem = System.Windows.Controls.MenuItem;

namespace RestoreDesktopIcons.Views;

public sealed class TodoMemoConfigRow
{
    public required TodoMemoItemModel Source { get; init; }
    public string Title => Source.Title;
    public bool IsHighPriority => Source.Priority == TodoMemoPriority.High;
    public bool IsActive => Source.Status == TodoMemoStatus.Active;
    public bool IsCompleted => Source.Status == TodoMemoStatus.Completed;
    public bool IsRecurring => Source.Mode == TodoMemoReminderMode.Recurring;
    public string DoneActionText => IsRecurring ? "✅ 本期" : "✅ 完成";
    public string DoneActionToolTip => IsRecurring
        ? "完成本次周期任务并自动推进至下一次周期提醒"
        : "标记该待办已完成并归档";
    public string TitleFg => IsCompleted ? "#94A3B8" : "#0F172A";
    public required string NoteLine { get; init; }
    public bool HasNoteLine => !string.IsNullOrWhiteSpace(NoteLine);
    public required string TimeText { get; init; }
    public required string StatusText { get; init; }
    public required string StatusBg { get; init; }
    public required string StatusFg { get; init; }
}

[SupportedOSPlatform("windows6.0.6000")]
public partial class TodoMemoConfigWindow : Window
{
    private enum FilterMode
    {
        AllActive,
        Scheduled,
        Recurring,
        SilentInbox,
        Completed
    }

    private sealed record ModifierPreset(string Label, TodoHotkeyModifiers Value)
    {
        public override string ToString() => Label;
    }

    private static readonly ModifierPreset[] ModifierPresets =
    [
        new("Alt+Shift", TodoHotkeyModifiers.Alt | TodoHotkeyModifiers.Shift),
        new("Ctrl+Alt", TodoHotkeyModifiers.Control | TodoHotkeyModifiers.Alt),
        new("Ctrl+Shift", TodoHotkeyModifiers.Control | TodoHotkeyModifiers.Shift),
        new("Ctrl+Alt+Shift", TodoHotkeyModifiers.Control | TodoHotkeyModifiers.Alt | TodoHotkeyModifiers.Shift)
    ];

    private static readonly string[] HotkeyChoices =
    [
        "M", "N", "T", "Q", "K", "D", "B", "R",
        "A", "C", "E", "F", "G", "H", "I", "J", "L", "O", "P", "S", "U", "V", "W", "X", "Y", "Z",
        "F6", "F7", "F8", "F9", "F10"
    ];

    private readonly ObservableCollection<TodoMemoConfigRow> _rows = [];
    private FilterMode _currentFilter = FilterMode.AllActive;
    private bool _suppressHotkeyEvents;

    public TodoMemoConfigWindow()
    {
        InitializeComponent();
        ItemsGrid.ItemsSource = _rows;
        InitHotkeyControls();

        TodoReminderService.StateChanged += OnServiceStateChanged;
        RefreshList();
    }

    protected override void OnClosed(EventArgs e)
    {
        TodoReminderService.StateChanged -= OnServiceStateChanged;
        base.OnClosed(e);
    }

    private void OnServiceStateChanged()
    {
        Dispatcher.InvokeAsync(RefreshList);
    }

    private void InitHotkeyControls()
    {
        _suppressHotkeyEvents = true;
        try
        {
            CmbHotkeyModifiers.ItemsSource = ModifierPresets;
            CmbHotkeyKey.ItemsSource = HotkeyChoices;
            SyncHotkeyControlsFromService();
        }
        finally
        {
            _suppressHotkeyEvents = false;
        }
    }

    private void SyncHotkeyControlsFromService()
    {
        _suppressHotkeyEvents = true;
        try
        {
            var (enabled, mods, keyName, display) = TodoReminderService.GetHotkeySettings();
            ChkGlobalHotkey.IsChecked = enabled;

            var matchedMod = ModifierPresets.FirstOrDefault(p => p.Value == mods) ?? ModifierPresets[0];
            CmbHotkeyModifiers.SelectedItem = matchedMod;

            string matchedKey = HotkeyChoices.FirstOrDefault(k => string.Equals(k, keyName, StringComparison.OrdinalIgnoreCase)) ?? "M";
            CmbHotkeyKey.SelectedItem = matchedKey;

            CmbHotkeyModifiers.IsEnabled = true;
            CmbHotkeyKey.IsEnabled = true;

            TxtHotkeyStatus.Text = enabled
                ? (GlobalHotkeyService.IsRegistered ? $"热键已启用: {display}" : $"热键冲突未生效: {display}")
                : "全局热键: 未开启";
        }
        finally
        {
            _suppressHotkeyEvents = false;
        }
    }

    private void RefreshList()
    {
        SyncHotkeyControlsFromService();

        DateTime now = DateTime.Now;
        var allItems = TodoReminderService.GetItems();

        int activeCount = allItems.Count(i => i.Status == TodoMemoStatus.Active);
        int scheduledCount = allItems.Count(i => i.Status == TodoMemoStatus.Active && i.Mode == TodoMemoReminderMode.Scheduled);
        int recurringCount = allItems.Count(i => i.Status == TodoMemoStatus.Active && i.Mode == TodoMemoReminderMode.Recurring);
        int silentCount = allItems.Count(i => i.Status == TodoMemoStatus.Active && i.Mode == TodoMemoReminderMode.SilentInbox);
        int completedCount = allItems.Count(i => i.Status == TodoMemoStatus.Completed);

        TabActive.Content = $"全部待办 ({activeCount})";
        TabScheduled.Content = $"⏰ 单次定时 ({scheduledCount})";
        TabRecurring.Content = $"🔁 周期重复 ({recurringCount})";
        TabSilent.Content = $"📥 静默收纳 ({silentCount})";
        TabCompleted.Content = $"✅ 已完成 ({completedCount})";

        BtnClearCompleted.Visibility = _currentFilter == FilterMode.Completed && completedCount > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        string query = TxtSearch.Text?.Trim() ?? string.Empty;

        IEnumerable<TodoMemoItemModel> filtered = _currentFilter switch
        {
            FilterMode.Scheduled => allItems.Where(i => i.Status == TodoMemoStatus.Active && i.Mode == TodoMemoReminderMode.Scheduled),
            FilterMode.Recurring => allItems.Where(i => i.Status == TodoMemoStatus.Active && i.Mode == TodoMemoReminderMode.Recurring),
            FilterMode.SilentInbox => allItems.Where(i => i.Status == TodoMemoStatus.Active && i.Mode == TodoMemoReminderMode.SilentInbox),
            FilterMode.Completed => allItems.Where(i => i.Status == TodoMemoStatus.Completed),
            _ => allItems.Where(i => i.Status == TodoMemoStatus.Active)
        };

        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(i =>
                i.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                i.Note.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                i.CronExpression.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        List<TodoMemoItemModel> ordered = _currentFilter == FilterMode.Completed
            ? filtered.OrderByDescending(i => i.CompletedAt ?? i.UpdatedAt).ToList()
            : TodoMemoScheduleEngine.SelectManualPeekItems(filtered, now);

        _rows.Clear();
        foreach (var item in ordered)
        {
            var (statusText, statusBg, statusFg, timeText) = ResolveRowDisplay(item, now);

            var noteParts = new List<string>(4);
            if (item.Mode == TodoMemoReminderMode.Recurring && !string.IsNullOrWhiteSpace(item.CronExpression))
                noteParts.Add($"🔁 {TodoMemoScheduleEngine.DescribeRecurrence(item.RecurrenceKind, item.CronExpression)}");
            if (!string.IsNullOrWhiteSpace(item.Note))
                noteParts.Add(item.Note.Trim());
            if (item.DeferCount > 0)
                noteParts.Add($"本次已暂搁 {item.DeferCount} 次");
            if (item.CompletedOccurrencesCount > 0)
                noteParts.Add($"累计完成 {item.CompletedOccurrencesCount} 期");

            _rows.Add(new TodoMemoConfigRow
            {
                Source = item,
                NoteLine = string.Join(" · ", noteParts),
                TimeText = timeText,
                StatusText = statusText,
                StatusBg = statusBg,
                StatusFg = statusFg
            });
        }

        if (_rows.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            if (!string.IsNullOrWhiteSpace(query))
            {
                TxtEmptyTitle.Text = "🔍 没有找到匹配的备忘事项";
                TxtEmptyDesc.Text = "试试更换关键词或切换左侧状态分组查看。";
            }
            else if (_currentFilter == FilterMode.Completed)
            {
                TxtEmptyTitle.Text = "✨ 还没有已完成的待办记录";
                TxtEmptyDesc.Text = "普通待办点「完成」或周期任务点「归档停用」后，历史记录会保存在这里并支持随时撤回恢复。";
            }
            else
            {
                TxtEmptyTitle.Text = "🌿 这里空空如也，心情真轻松";
                TxtEmptyDesc.Text = "在上方随手输入待办后按 Enter 即可静默收纳，或设定单次定时 / Cronos 周期计划；到点时由精准单闹钟独立浮出提醒。";
            }
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }
    }

    private static (string StatusText, string StatusBg, string StatusFg, string TimeText) ResolveRowDisplay(
        TodoMemoItemModel item,
        DateTime now)
    {
        if (item.Status == TodoMemoStatus.Completed)
        {
            string doneTime = item.CompletedAt.HasValue
                ? $"完成于 {TodoMemoScheduleEngine.FormatFriendlyDateTime(item.CompletedAt.Value, now)}"
                : "已完成";
            return ("✅ 已完成", "#DCFCE7", "#15803D", doneTime);
        }

        if (item.Mode == TodoMemoReminderMode.SilentInbox || !item.RemindAt.HasValue)
        {
            return ("📥 静默收纳", "#F1F5F9", "#475569", "不主动弹窗");
        }

        DateTime remindAt = item.RemindAt.Value;
        string friendlyTime = TodoMemoScheduleEngine.FormatFriendlyDateTime(remindAt, now);

        if (now >= remindAt)
        {
            string badge = item.Mode == TodoMemoReminderMode.Recurring ? "🔔 周期到点" : "🔔 到点提醒";
            return (badge, "#FFF1F2", "#BE123C", friendlyTime);
        }

        if (item.Mode == TodoMemoReminderMode.Recurring)
        {
            return ("🔁 周期计划中", "#F5F3FF", "#6D28D9", friendlyTime);
        }

        return ("⏰ 定时待唤醒", "#EFF6FF", "#1D4ED8", friendlyTime);
    }

    private void HotkeySetting_Changed(object sender, RoutedEventArgs e)
    {
        ApplyHotkeyFromControls();
    }

    private void HotkeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressHotkeyEvents || !IsLoaded) return;
        ApplyHotkeyFromControls();
    }

    private void ApplyHotkeyFromControls()
    {
        if (_suppressHotkeyEvents) return;

        bool enabled = ChkGlobalHotkey.IsChecked == true;
        var mods = CmbHotkeyModifiers.SelectedItem is ModifierPreset preset
            ? preset.Value
            : (TodoHotkeyModifiers.Alt | TodoHotkeyModifiers.Shift);
        string keyName = CmbHotkeyKey.SelectedItem?.ToString() ?? "M";

        if (!TodoReminderService.TryUpdateHotkeySettings(enabled, mods, keyName, out string? errorMessage))
        {
            SyncHotkeyControlsFromService();
            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                ModernMessageBox.ShowWarning(errorMessage, "快捷键冲突提示", this);
            }
            return;
        }

        SyncHotkeyControlsFromService();
    }

    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new TodoItemEditDialog { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultItem != null)
        {
            TodoReminderService.UpsertItem(dialog.ResultItem);
        }
    }

    private void BtnQuickAdd_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.OpenQuickAddWindow();
    }

    private void BtnShowWidget_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.ShowPreviewWidget();
    }

    private void BtnResetWidgetPosition_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.ResetWidgetPosition();
        ModernMessageBox.ShowInfo("已清除随手备忘浮窗的自定义坐标，恢复为右下角自动递进堆叠停靠。", "位置已复位", this);
    }

    private void TxtInlineAdd_TextChanged(object sender, TextChangedEventArgs e)
    {
        PlaceholderInlineAdd.Visibility = string.IsNullOrEmpty(TxtInlineAdd.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void TxtInlineAdd_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitInlineSilentAdd();
        }
    }

    private void BtnInlineAddSilent_Click(object sender, RoutedEventArgs e)
    {
        CommitInlineSilentAdd();
    }

    private void CommitInlineSilentAdd()
    {
        string title = TxtInlineAdd.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            TxtInlineAdd.Focus();
            return;
        }

        TodoReminderService.QuickAdd(title, string.Empty, TodoMemoPriority.Normal, remindAt: null);
        TxtInlineAdd.Clear();
        TxtInlineAdd.Focus();
    }

    private void BtnInlineAddScheduled_Click(object sender, RoutedEventArgs e)
    {
        string prefill = TxtInlineAdd.Text.Trim();
        var seed = new TodoMemoItemModel
        {
            Title = prefill,
            Mode = TodoMemoReminderMode.Scheduled,
            RemindAt = DateTime.Now.AddHours(1)
        };

        var dialog = new TodoItemEditDialog(seed, isNewSeed: true) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultItem != null)
        {
            TodoReminderService.UpsertItem(dialog.ResultItem);
            TxtInlineAdd.Clear();
        }
    }

    private void BtnInlineAddRecurring_Click(object sender, RoutedEventArgs e)
    {
        string prefill = TxtInlineAdd.Text.Trim();
        var seed = new TodoMemoItemModel
        {
            Title = prefill,
            Mode = TodoMemoReminderMode.Recurring,
            RecurrenceKind = TodoRecurrenceKind.Weekdays,
            CronExpression = "0 9 * * 1-5"
        };

        var dialog = new TodoItemEditDialog(seed, isNewSeed: true) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultItem != null)
        {
            TodoReminderService.UpsertItem(dialog.ResultItem);
            TxtInlineAdd.Clear();
        }
    }

    private void FilterTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        if (TabScheduled.IsChecked == true)
            _currentFilter = FilterMode.Scheduled;
        else if (TabRecurring.IsChecked == true)
            _currentFilter = FilterMode.Recurring;
        else if (TabSilent.IsChecked == true)
            _currentFilter = FilterMode.SilentInbox;
        else if (TabCompleted.IsChecked == true)
            _currentFilter = FilterMode.Completed;
        else
            _currentFilter = FilterMode.AllActive;

        RefreshList();
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        PlaceholderSearch.Visibility = string.IsNullOrEmpty(TxtSearch.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (IsLoaded)
            RefreshList();
    }

    private void BtnClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        bool confirmed = ModernMessageBox.ConfirmDelete(
            "确定要清空全部「已完成」的备忘历史吗？清空后无法恢复。",
            "清空确认",
            "确认清空",
            this);

        if (confirmed)
        {
            TodoReminderService.ClearCompletedItems();
        }
    }

    private void BtnDefer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton btn || btn.Tag is not TodoMemoConfigRow row)
            return;

        var menu = ModernContextMenu.CreateAttachedMenu(btn, PlacementMode.Bottom);

        DateTime previewNow = DateTime.Now;
        foreach (var opt in TodoMemoScheduleEngine.BuildQuickDeferOptions(previewNow))
        {
            var capturedOpt = opt;
            DateTime previewTime = opt.ResolveTargetTime(previewNow);
            string timeHint = opt.IsRelative
                ? TodoMemoScheduleEngine.FormatFriendlyDateTime(previewTime, previewNow)
                : string.Empty;
            var item = new WpfMenuItem
            {
                Header = opt.Label,
                InputGestureText = timeHint
            };
            // B07 修复：点击瞬间基于实时 now 结算
            item.Click += (_, _) =>
            {
                DateTime liveNow = DateTime.Now;
                DateTime target = capturedOpt.ResolveTargetTime(liveNow);
                if (target <= liveNow) target = liveNow.AddMinutes(15);
                TodoReminderService.DeferItem(row.Source.Id, target);
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());

        var customItem = new WpfMenuItem { Header = "📅 自定义下次提醒时间..." };
        customItem.Click += (_, _) =>
        {
            var dialog = new TodoDeferTimeDialog(row.Title, row.Source.RemindAt, showSilentButton: true)
            {
                Owner = this
            };
            if (dialog.ShowDialog() == true)
            {
                if (dialog.MoveToSilentInbox)
                    TodoReminderService.MoveItemToSilentInbox(row.Source.Id);
                else if (dialog.SelectedRemindAt.HasValue)
                    TodoReminderService.DeferItem(row.Source.Id, dialog.SelectedRemindAt.Value);
            }
        };
        menu.Items.Add(customItem);

        if (row.Source.Mode != TodoMemoReminderMode.SilentInbox)
        {
            string silentText = row.IsRecurring
                ? "📥 暂停周期并转为静默收纳"
                : "📥 转为静默收纳（暂不主动弹窗）";
            var silentItem = new WpfMenuItem { Header = silentText };
            silentItem.Click += (_, _) => TodoReminderService.MoveItemToSilentInbox(row.Source.Id);
            menu.Items.Add(silentItem);
        }

        if (row.IsRecurring)
        {
            var archiveItem = new WpfMenuItem { Header = "⏹ 永久归档停用此周期计划" };
            ModernContextMenu.SetIsDanger(archiveItem, true);
            archiveItem.Click += (_, _) => TodoReminderService.MarkCompleted(row.Source.Id);
            menu.Items.Add(archiveItem);
        }

        menu.IsOpen = true;
    }

    private void BtnComplete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is TodoMemoConfigRow row)
        {
            TodoReminderService.CompleteOrAdvanceItem(row.Source.Id);
        }
    }

    private void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is TodoMemoConfigRow row)
        {
            TodoReminderService.RestoreItem(row.Source.Id, nextRemindAt: null);
        }
    }

    private void BtnEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is TodoMemoConfigRow row)
        {
            OpenEditDialog(row.Source);
        }
    }

    private void ItemsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsGrid.SelectedItem is TodoMemoConfigRow row)
        {
            OpenEditDialog(row.Source);
        }
    }

    private void OpenEditDialog(TodoMemoItemModel item)
    {
        var dialog = new TodoItemEditDialog(item) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultItem != null)
        {
            TodoReminderService.UpsertItem(dialog.ResultItem);
        }
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is TodoMemoConfigRow row)
        {
            bool confirmed = ModernMessageBox.ConfirmDelete(
                $"确定要删除待办「{row.Title}」吗？",
                "删除确认",
                "确认删除",
                this);

            if (confirmed)
            {
                TodoReminderService.DeleteItem(row.Source.Id);
            }
        }
    }
}
