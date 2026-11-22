using System.Windows;
using System.Windows.Input;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Views;

public partial class RepaymentItemEditDialog : Window
{
    private readonly string _editingId;
    private readonly DateTime _createdAt;

    public RepaymentItemModel? ResultItem { get; private set; }

    public RepaymentItemEditDialog(RepaymentItemModel? existing = null)
    {
        InitializeComponent();

        for (int d = 1; d <= 31; d++)
            CmbDay.Items.Add(d);

        for (int h = 0; h < 24; h++)
            CmbHour.Items.Add(h.ToString("D2"));

        for (int m = 0; m < 60; m += 5)
            CmbMinute.Items.Add(m.ToString("D2"));

        if (existing != null)
        {
            TxtDialogTitle.Text = "编辑信用守护项目";
            _editingId = existing.Id;
            _createdAt = existing.CreatedAt;
            RbCreditCard.IsChecked = existing.AccountType == RepaymentAccountType.CreditCard;
            RbBankLoan.IsChecked = existing.AccountType == RepaymentAccountType.BankLoan;
            TxtName.Text = existing.Name;
            CmbDay.SelectedItem = Math.Clamp(existing.RepaymentDay, 1, 31);
            CmbHour.SelectedItem = Math.Clamp(existing.ReminderHour, 0, 23).ToString("D2");
            int roundedMin = (Math.Clamp(existing.ReminderMinute, 0, 59) / 5) * 5;
            CmbMinute.SelectedItem = roundedMin.ToString("D2");
            TxtNote.Text = existing.Note;
            ChkEnabled.IsChecked = existing.IsEnabled;
        }
        else
        {
            TxtDialogTitle.Text = "添加信用守护项目";
            _editingId = Guid.NewGuid().ToString("N");
            _createdAt = DateTime.Now;
            CmbDay.SelectedItem = 10;
            CmbHour.SelectedItem = "09";
            CmbMinute.SelectedItem = "00";
        }

        Loaded += (_, _) =>
        {
            TxtName.Focus();
            TxtName.SelectAll();
        };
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
        string name = TxtName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ModernMessageBox.ShowWarning("请先填写卡片或贷款名称。", "提示", this);
            TxtName.Focus();
            return;
        }

        int day = CmbDay.SelectedItem is int d ? d : 10;
        int hour = int.TryParse(CmbHour.SelectedItem?.ToString(), out int h) ? h : 9;
        int minute = int.TryParse(CmbMinute.SelectedItem?.ToString(), out int m) ? m : 0;

        ResultItem = new RepaymentItemModel
        {
            Id = _editingId,
            AccountType = RbBankLoan.IsChecked == true
                ? RepaymentAccountType.BankLoan
                : RepaymentAccountType.CreditCard,
            Name = name,
            RepaymentDay = day,
            ReminderHour = hour,
            ReminderMinute = minute,
            Note = TxtNote.Text.Trim(),
            IsEnabled = ChkEnabled.IsChecked == true,
            CreatedAt = _createdAt
        };

        DialogResult = true;
        Close();
    }
}
