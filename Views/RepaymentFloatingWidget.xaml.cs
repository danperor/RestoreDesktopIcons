using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using WpfButton = System.Windows.Controls.Button;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;

namespace RestoreDesktopIcons.Views;

public partial class RepaymentFloatingWidget : Window
{
    private readonly ObservableCollection<RepaymentAlertCardModel> _cards = [];

    public bool AllowClose { get; set; }
    public bool IsPreviewMode { get; private set; }

    public RepaymentFloatingWidget()
    {
        InitializeComponent();
        CardsItemsControl.ItemsSource = _cards;
    }

    public void UpdateCards(IReadOnlyList<RepaymentAlertCardModel> cards)
    {
        _cards.Clear();
        foreach (var c in cards)
            _cards.Add(c);

        IsPreviewMode = cards.Count > 0 && cards.All(c => c.IsPreview);
        PreviewTag.Visibility = IsPreviewMode ? Visibility.Visible : Visibility.Collapsed;
        BtnClosePreview.Visibility = IsPreviewMode ? Visibility.Visible : Visibility.Collapsed;
        TxtCountBadge.Text = $"{_cards.Count} 项小备忘";

        if (_cards.Count == 0)
            Hide();
    }

    public void EnsurePositionInsideWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        var (savedLeft, savedTop) = RepaymentReminderService.GetSavedWidgetPosition();

        double targetWidth = Width;
        double estHeight = Math.Min(540, 80 + Math.Max(1, _cards.Count) * 120);

        if (savedLeft.HasValue && savedTop.HasValue)
        {
            double clampedLeft = Math.Clamp(savedLeft.Value, workArea.Left, Math.Max(workArea.Left, workArea.Right - targetWidth));
            double clampedTop = Math.Clamp(savedTop.Value, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - estHeight));
            Left = clampedLeft;
            Top = clampedTop;
        }
        else
        {
            Left = Math.Max(workArea.Left, workArea.Right - targetWidth - 16);
            Top = Math.Max(workArea.Top, workArea.Bottom - estHeight - 16);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        DragMove();
        RepaymentReminderService.SaveWidgetPosition(Left, Top);
    }

    private void BtnClosePreview_Click(object sender, RoutedEventArgs e)
    {
        _cards.Clear();
        IsPreviewMode = false;
        Hide();
    }

    private void BtnSnooze_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton btn || btn.Tag is not RepaymentAlertCardModel card)
            return;

        var menu = new WpfContextMenu
        {
            PlacementTarget = btn,
            Placement = PlacementMode.Top
        };

        int[] minutesOptions = [15, 30, 60, 180];
        foreach (int mins in minutesOptions)
        {
            string label = mins >= 60 ? $"{mins / 60} 小时后" : $"{mins} 分钟后";
            int capturedMins = mins;
            var item = new WpfMenuItem { Header = label };
            item.Click += (_, _) => HandleSnooze(card, capturedMins);
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    private void BtnSkipOnce_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is RepaymentAlertCardModel card)
        {
            if (card.IsPreview)
            {
                RemovePreviewCard(card);
                return;
            }
            RepaymentReminderService.DismissStage(card.ItemId, card.CycleKey, card.Stage);
        }
    }

    private void BtnMarkPaid_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is RepaymentAlertCardModel card)
        {
            if (card.IsPreview)
            {
                RemovePreviewCard(card);
                return;
            }
            RepaymentReminderService.MarkPaidForCycle(card.ItemId, card.CycleKey);
        }
    }

    private void HandleSnooze(RepaymentAlertCardModel card, int minutes)
    {
        if (card.IsPreview)
        {
            RemovePreviewCard(card);
            return;
        }
        RepaymentReminderService.SnoozeItem(card.ItemId, card.CycleKey, card.Stage, minutes);
    }

    private void RemovePreviewCard(RepaymentAlertCardModel card)
    {
        _cards.Remove(card);
        TxtCountBadge.Text = $"{_cards.Count} 项小备忘";
        if (_cards.Count == 0)
        {
            IsPreviewMode = false;
            Hide();
        }
    }
}
