using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using WpfButton = System.Windows.Controls.Button;

namespace RestoreDesktopIcons.Views;

public sealed class RepaymentConfigRow
{
    public required RepaymentItemModel Source { get; init; }
    public required string CycleKey { get; init; }
    public required string TypeLabel { get; init; }
    public required string TypeBg { get; init; }
    public required string TypeFg { get; init; }
    public string Name => Source.Name;
    public string Note => Source.Note;
    public bool HasNote => !string.IsNullOrWhiteSpace(Source.Note);
    public string ScheduleText => $"每月 {Source.RepaymentDay} 日 · {Source.ReminderHour:D2}:{Source.ReminderMinute:D2}";
    public required string StatusText { get; init; }
    public required string StatusBg { get; init; }
    public required string StatusFg { get; init; }
    public required bool CanResetCycle { get; init; }
}

public partial class RepaymentConfigWindow : Window
{
    private readonly ObservableCollection<RepaymentConfigRow> _rows = [];

    public RepaymentConfigWindow()
    {
        InitializeComponent();
        ItemsGrid.ItemsSource = _rows;
        RepaymentReminderService.StateChanged += OnServiceStateChanged;
        RefreshList();
    }

    protected override void OnClosed(EventArgs e)
    {
        RepaymentReminderService.StateChanged -= OnServiceStateChanged;
        base.OnClosed(e);
    }

    private void OnServiceStateChanged()
    {
        Dispatcher.InvokeAsync(RefreshList);
    }

    private void RefreshList()
    {
        ChkAutoStartup.IsChecked = AutoStartupHelper.IsAutoStartupEnabled();

        DateTime now = DateTime.Now;
        DateOnly today = DateOnly.FromDateTime(now);
        var items = RepaymentReminderService.GetItems();

        _rows.Clear();
        foreach (var item in items)
        {
            string cycleKey = RepaymentScheduleCalculator.GetDisplayCycleKey(item, today);
            var state = RepaymentReminderService.GetCycleState(item.Id, cycleKey);
            var match = RepaymentScheduleCalculator.EvaluateDate(item, today);

            var (statusText, statusBg, statusFg, canReset) = ResolveStatusDisplay(item, match, state, now);

            _rows.Add(new RepaymentConfigRow
            {
                Source = item,
                CycleKey = cycleKey,
                TypeLabel = item.AccountType == RepaymentAccountType.CreditCard ? "💳 信用卡" : "🏦 银行小贷",
                TypeBg = item.AccountType == RepaymentAccountType.CreditCard ? "#EFF6FF" : "#F5F3FF",
                TypeFg = item.AccountType == RepaymentAccountType.CreditCard ? "#1D4ED8" : "#6D28D9",
                StatusText = statusText,
                StatusBg = statusBg,
                StatusFg = statusFg,
                CanResetCycle = canReset
            });
        }

        EmptyStatePanel.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static (string Text, string Bg, string Fg, bool CanReset) ResolveStatusDisplay(
        RepaymentItemModel item,
        RepaymentTriggerMatch? match,
        RepaymentCycleStateModel? state,
        DateTime now)
    {
        if (!item.IsEnabled)
            return ("已停用", "#F1F5F9", "#94A3B8", false);

        if (state?.PaidForCycle == true)
            return ("✨ 本月已搞定", "#DCFCE7", "#15803D", true);

        if (match != null)
        {
            if (state != null &&
                ((match.Stage == RepaymentReminderStage.DayBefore && state.DayBeforeDismissed) ||
                 (match.Stage == RepaymentReminderStage.DueDay && state.DueDayDismissed)))
            {
                return ("本次已跳过", "#F1F5F9", "#64748B", true);
            }

            if (state?.SnoozeUntil is DateTime snoozeUntil &&
                state.SnoozedStage == match.Stage &&
                now < snoozeUntil)
            {
                return ($"☕ 延后至 {snoozeUntil:HH:mm}", "#E0F2FE", "#0369A1", true);
            }

            return match.Stage == RepaymentReminderStage.DueDay
                ? ("今天记得哦", "#FFF1F2", "#BE123C", false)
                : ("明日小预告", "#FFFBEB", "#B45309", false);
        }

        if (state != null && (state.DayBeforeDismissed || state.DueDayDismissed || state.SnoozeUntil.HasValue))
            return ("静默守护中", "#F1F5F9", "#64748B", true);

        return ("静默守护中", "#F1F5F9", "#64748B", false);
    }

    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RepaymentItemEditDialog { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultItem != null)
        {
            RepaymentReminderService.UpsertItem(dialog.ResultItem);
        }
    }

    private void BtnPreview_Click(object sender, RoutedEventArgs e)
    {
        RepaymentReminderService.ShowPreviewWidget();
    }

    private void BtnResetWidgetPosition_Click(object sender, RoutedEventArgs e)
    {
        RepaymentReminderService.ResetWidgetPosition();
        ModernMessageBox.ShowInfo("已清除信用守护浮窗的自定义坐标，恢复为右下角自动递进堆叠停靠。", "位置已复位", this);
    }

    private void ChkAutoStartup_Click(object sender, RoutedEventArgs e)
    {
        bool target = ChkAutoStartup.IsChecked == true;
        AutoStartupHelper.SetAutoStartup(target);
        ChkAutoStartup.IsChecked = AutoStartupHelper.IsAutoStartupEnabled();
        TrayIconService.UpdateMenuStates();
    }

    private void BtnResetCycle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is RepaymentConfigRow row)
        {
            RepaymentReminderService.ResetCycleState(row.Source.Id, row.CycleKey);
        }
    }

    private void BtnEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is RepaymentConfigRow row)
        {
            OpenEditDialog(row.Source);
        }
    }

    private void ItemsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsGrid.SelectedItem is RepaymentConfigRow row)
        {
            OpenEditDialog(row.Source);
        }
    }

    private void OpenEditDialog(RepaymentItemModel item)
    {
        var dialog = new RepaymentItemEditDialog(item) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.ResultItem != null)
        {
            RepaymentReminderService.UpsertItem(dialog.ResultItem);
        }
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is RepaymentConfigRow row)
        {
            bool confirmed = ModernMessageBox.ConfirmDelete(
                $"确定要移除「{row.Name}」的守护备忘吗？",
                "移除确认",
                "确认移除",
                this);

            if (confirmed)
            {
                RepaymentReminderService.DeleteItem(row.Source.Id);
            }
        }
    }
}
