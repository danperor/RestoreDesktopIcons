using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using WpfRadioButton = System.Windows.Controls.RadioButton;

namespace RestoreDesktopIcons.Views;

[SupportedOSPlatform("windows6.0.6000")]
public partial class TodoQuickAddWindow : Window
{
    private const string ModeTagSilent = "__SILENT__";
    private const string ModeTagCustom = "__CUSTOM__";

    private TodoQuickTimeOption? _selectedPresetOption;
    private bool _isCustomMode;

    public bool IsInputEmpty =>
        string.IsNullOrWhiteSpace(TxtTitle.Text) && string.IsNullOrWhiteSpace(TxtNote.Text);

    public TodoQuickAddWindow()
    {
        InitializeComponent();

        for (int h = 0; h < 24; h++)
            CmbCustomHour.Items.Add(h.ToString("D2"));
        for (int m = 0; m < 60; m += 5)
            CmbCustomMinute.Items.Add(m.ToString("D2"));

        RefreshTimePresets();
        PositionNearTopCenter();

        Loaded += (_, _) => FocusTitleInput();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    public void FocusTitleInput()
    {
        TxtTitle.Focus();
        Keyboard.Focus(TxtTitle);
        TxtTitle.SelectAll();
    }

    public void RefreshTimePresets()
    {
        ModePillsPanel.Children.Clear();
        var pillStyle = (Style)FindResource("ModePillRadio");
        DateTime now = DateTime.Now;

        // 1. 静默收纳（默认选中）
        var rbSilent = new WpfRadioButton
        {
            Content = "📥 静默收纳",
            Style = pillStyle,
            Tag = ModeTagSilent,
            IsChecked = true
        };
        rbSilent.Checked += ModePill_Checked;
        ModePillsPanel.Children.Add(rbSilent);

        // 2. 快捷定时胶囊（相对偏移型保存瞬间实时计算，避免窗口停留过期）
        foreach (var preset in TodoMemoScheduleEngine.BuildQuickAddPresets(now))
        {
            var rb = new WpfRadioButton
            {
                Content = $"⏰ {preset.Label}",
                Style = pillStyle,
                Tag = preset
            };
            rb.Checked += ModePill_Checked;
            ModePillsPanel.Children.Add(rb);
        }

        // 3. 自定义日期时间
        var rbCustom = new WpfRadioButton
        {
            Content = "📅 自定义时间",
            Style = pillStyle,
            Tag = ModeTagCustom
        };
        rbCustom.Checked += ModePill_Checked;
        ModePillsPanel.Children.Add(rbCustom);

        DateTime defaultCustom = now.AddHours(1);
        DpCustomDate.SelectedDate = defaultCustom.Date;
        CmbCustomHour.Text = defaultCustom.Hour.ToString("D2");
        CmbCustomMinute.Text = defaultCustom.Minute.ToString("D2");

        _selectedPresetOption = null;
        _isCustomMode = false;
        CustomTimePanel.Visibility = Visibility.Collapsed;
        TxtSelectionHint.Text = "静默收纳（不主动弹窗）· Enter 保存 · Esc 关闭";
    }

    private void PositionNearTopCenter()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + Math.Max(0, (wa.Width - Width) / 2.0);
        Top = wa.Top + Math.Max(36, wa.Height * 0.20);
    }

    private void ModePill_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfRadioButton rb) return;

        if (rb.Tag is string tag && tag == ModeTagSilent)
        {
            _selectedPresetOption = null;
            _isCustomMode = false;
            CustomTimePanel.Visibility = Visibility.Collapsed;
            TxtSelectionHint.Text = "静默收纳（不主动弹窗）· Enter 保存 · Esc 关闭";
        }
        else if (rb.Tag is string cTag && cTag == ModeTagCustom)
        {
            _selectedPresetOption = null;
            _isCustomMode = true;
            CustomTimePanel.Visibility = Visibility.Visible;
            TxtSelectionHint.Text = "到设定时间后独立浮窗弹出 · Enter 保存";
        }
        else if (rb.Tag is TodoQuickTimeOption opt)
        {
            _selectedPresetOption = opt;
            _isCustomMode = false;
            CustomTimePanel.Visibility = Visibility.Collapsed;
            DateTime now = DateTime.Now;
            DateTime resolved = opt.ResolveTargetTime(now);
            string friendly = TodoMemoScheduleEngine.FormatFriendlyDateTime(resolved, now);
            TxtSelectionHint.Text = $"将于 {friendly} 独立浮窗提醒 · Enter 保存";
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void TxtTitle_TextChanged(object sender, TextChangedEventArgs e)
    {
        PlaceholderTitle.Visibility = string.IsNullOrEmpty(TxtTitle.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void TxtNote_TextChanged(object sender, TextChangedEventArgs e)
    {
        PlaceholderNote.Visibility = string.IsNullOrEmpty(TxtNote.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void BtnOpenManager_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.OpenConfigWindow();
        Close();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string title = TxtTitle.Text.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            TxtTitle.Focus();
            return;
        }

        DateTime now = DateTime.Now;
        DateTime? remindAt = null;

        if (_isCustomMode)
        {
            if (DpCustomDate.SelectedDate is not DateTime selectedDate)
            {
                ModernMessageBox.ShowWarning("请先选择提醒日期。", "提示", this);
                return;
            }
            if (!int.TryParse(CmbCustomHour.Text?.Trim(), out int hour) || hour < 0 || hour > 23)
            {
                ModernMessageBox.ShowWarning("请输入有效小时（00 ~ 23）。", "提示", this);
                CmbCustomHour.Focus();
                return;
            }
            if (!int.TryParse(CmbCustomMinute.Text?.Trim(), out int minute) || minute < 0 || minute > 59)
            {
                ModernMessageBox.ShowWarning("请输入有效分钟（00 ~ 59）。", "提示", this);
                CmbCustomMinute.Focus();
                return;
            }

            DateTime customTarget = selectedDate.Date.AddHours(hour).AddMinutes(minute);
            if (customTarget <= now)
            {
                ModernMessageBox.ShowWarning("提醒时间必须晚于当前时间。", "时间提示", this);
                return;
            }
            remindAt = customTarget;
        }
        else if (_selectedPresetOption != null)
        {
            // B07 修复：相对偏移在保存瞬间按实时 now 结算；绝对锚点若窗口久置过期则给出温和提示
            DateTime resolved = _selectedPresetOption.ResolveTargetTime(now);
            if (resolved <= now)
            {
                ModernMessageBox.ShowWarning(
                    $"所选时间「{_selectedPresetOption.Label}」已早于当前时间，请重新选择一个未来的提醒时间。",
                    "时间已过期",
                    this);
                RefreshTimePresets();
                return;
            }
            remindAt = resolved;
        }

        var priority = ChkHighPriority.IsChecked == true ? TodoMemoPriority.High : TodoMemoPriority.Normal;
        TodoReminderService.QuickAdd(title, TxtNote.Text.Trim(), priority, remindAt);
        Close();
    }
}
