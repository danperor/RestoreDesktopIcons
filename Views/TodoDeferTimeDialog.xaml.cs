using System.Windows;
using System.Windows.Input;
using RestoreDesktopIcons.Services;
using WpfButton = System.Windows.Controls.Button;

namespace RestoreDesktopIcons.Views;

public partial class TodoDeferTimeDialog : Window
{
    public DateTime? SelectedRemindAt { get; private set; }
    public bool MoveToSilentInbox { get; private set; }

    public TodoDeferTimeDialog(string itemTitle, DateTime? initialTime = null, bool showSilentButton = true)
    {
        InitializeComponent();

        TxtItemSummary.Text = string.IsNullOrWhiteSpace(itemTitle) ? "当前待办事项" : $"📌 {itemTitle}";
        BtnSilentInbox.Visibility = showSilentButton ? Visibility.Visible : Visibility.Collapsed;

        for (int h = 0; h < 24; h++)
            CmbHour.Items.Add(h.ToString("D2"));

        for (int m = 0; m < 60; m += 5)
            CmbMinute.Items.Add(m.ToString("D2"));

        DateTime now = DateTime.Now;
        DateTime defaultTarget = initialTime.HasValue && initialTime.Value > now.AddMinutes(1)
            ? initialTime.Value
            : now.AddHours(1);

        ApplyDateTimeToInputs(defaultTarget);
        BuildPresetChips(now);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
            }
        };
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

    private void BtnMoveToSilent_Click(object sender, RoutedEventArgs e)
    {
        MoveToSilentInbox = true;
        SelectedRemindAt = null;
        DialogResult = true;
        Close();
    }

    private void BtnConfirm_Click(object sender, RoutedEventArgs e)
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
        if (chosen <= DateTime.Now)
        {
            ModernMessageBox.ShowWarning("提醒时间必须晚于当前时间，请重新选择。", "时间提示", this);
            return;
        }

        MoveToSilentInbox = false;
        SelectedRemindAt = chosen;
        DialogResult = true;
        Close();
    }
}
