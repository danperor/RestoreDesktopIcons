using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Views;

public partial class SmartLockPauseDialog : Window
{
    public SmartLockPauseDialog()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ValueTextBox.Focus();
            ValueTextBox.SelectAll();
            UpdateRecoveryText();
        };
    }

    public TimeSpan? SelectedDuration { get; private set; }

    public static TimeSpan? Prompt(Window? owner)
    {
        var dialog = new SmartLockPauseDialog();
        AttachOwner(dialog, owner);
        return dialog.ShowDialog() == true ? dialog.SelectedDuration : null;
    }

    internal static void AttachOwner(SmartLockPauseDialog dialog, Window? owner)
    {
        if (owner is null) return;
        new WindowInteropHelper(owner).EnsureHandle();
        dialog.Owner = owner;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Input_Changed(object sender, RoutedEventArgs e) => UpdateRecoveryText();

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetDuration(out TimeSpan duration, out string error))
        {
            ValidationTextBlock.Text = error;
            return;
        }

        SelectedDuration = duration;
        DialogResult = true;
    }

    private bool TryGetDuration(out TimeSpan duration, out string error)
    {
        duration = TimeSpan.Zero;
        error = string.Empty;
        if (!int.TryParse(ValueTextBox.Text, out int value) || value <= 0)
        {
            error = "请输入大于 0 的整数时长。";
            return false;
        }

        long minutes = UnitComboBox.SelectedIndex == 1 ? (long)value * 60 : value;
        if (minutes < SmartLockGuardLimits.MinPauseMinutes || minutes > SmartLockGuardLimits.MaxPauseMinutes)
        {
            error = $"暂停时长必须在 {SmartLockGuardLimits.MinPauseMinutes} 分钟至 {SmartLockGuardLimits.MaxPauseMinutes / 60} 小时之间。";
            return false;
        }

        duration = TimeSpan.FromMinutes(minutes);
        return true;
    }

    private void UpdateRecoveryText()
    {
        if (RecoveryTextBlock == null || ValidationTextBlock == null) return;
        ValidationTextBlock.Text = string.Empty;
        RecoveryTextBlock.Text = TryGetDuration(out TimeSpan duration, out _)
            ? $"将于 {DateTime.Now.Add(duration):yyyy-MM-dd HH:mm} 自动恢复守护"
            : "支持 1 分钟至 24 小时，不允许无限期暂停。";
    }
}