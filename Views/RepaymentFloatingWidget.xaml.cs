using System.Collections.ObjectModel;
using System.ComponentModel;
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

[SupportedOSPlatform("windows6.0.6000")]
public partial class RepaymentFloatingWidget : Window, IAdaptiveFloatingWidget
{
    private readonly ObservableCollection<RepaymentAlertCardModel> _cards = [];

    public bool AllowClose { get; set; }
    public bool IsPreviewMode { get; private set; }

    public RepaymentFloatingWidget()
    {
        InitializeComponent();
        CardsItemsControl.ItemsSource = _cards;
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                FloatingWidgetHostCoordinator.NotifyWidgetSizeChanged(FloatingWidgetHostCoordinator.CreditGuardKey);
            }
        };
    }

    public void ApplyAdaptiveCardsMaxHeight(double maxHeight)
    {
        if (CardsScrollViewer != null && Math.Abs(CardsScrollViewer.MaxHeight - maxHeight) >= 1.0)
        {
            CardsScrollViewer.MaxHeight = maxHeight;
        }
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
        {
            RepaymentReminderService.ClearPreviewState();
            FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.CreditGuardKey, this);
        }
    }

    public void ClearPreviewCards()
    {
        _cards.Clear();
        IsPreviewMode = false;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            IsPreviewMode = false;
            RepaymentReminderService.ClearPreviewState();
            FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.CreditGuardKey, this);
            return;
        }
        base.OnClosing(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;

        if (e.ClickCount == 2)
        {
            ResetDockPosition();
            return;
        }

        double startLeft = Left;
        double startTop = Top;
        FloatingWidgetHostCoordinator.BeginUserDrag(FloatingWidgetHostCoordinator.CreditGuardKey);
        try
        {
            DragMove();
        }
        finally
        {
            bool moved = Math.Abs(Left - startLeft) > 3 || Math.Abs(Top - startTop) > 3;
            if (moved)
            {
                FloatingWidgetHostCoordinator.EndUserDrag(
                    FloatingWidgetHostCoordinator.CreditGuardKey,
                    Left,
                    Top,
                    out bool snappedToDefault);

                if (snappedToDefault)
                    RepaymentReminderService.SaveWidgetPosition(null, null);
                else
                    RepaymentReminderService.SaveWidgetPosition(Left, Top);
            }
            else
            {
                FloatingWidgetHostCoordinator.EndUserDrag(
                    FloatingWidgetHostCoordinator.CreditGuardKey,
                    null,
                    null,
                    out _);
            }
        }
    }

    private void MenuResetPosition_Click(object sender, RoutedEventArgs e)
    {
        ResetDockPosition();
    }

    private static void ResetDockPosition()
    {
        RepaymentReminderService.SaveWidgetPosition(null, null);
        FloatingWidgetHostCoordinator.ResetPreferredPosition(FloatingWidgetHostCoordinator.CreditGuardKey);
    }

    private void BtnClosePreview_Click(object sender, RoutedEventArgs e)
    {
        _cards.Clear();
        IsPreviewMode = false;
        RepaymentReminderService.ClearPreviewState();
        FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.CreditGuardKey, this);
    }

    private void BtnSnooze_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton btn || btn.Tag is not RepaymentAlertCardModel card)
            return;

        var menu = ModernContextMenu.CreateAttachedMenu(btn, PlacementMode.Top);

        DateTime previewNow = DateTime.Now;
        int[] minutesOptions = [15, 30, 60, 180];
        foreach (int mins in minutesOptions)
        {
            string label = mins >= 60 ? $"{mins / 60} 小时后" : $"{mins} 分钟后";
            int capturedMins = mins;
            var item = new WpfMenuItem
            {
                Header = label,
                InputGestureText = TodoMemoScheduleEngine.FormatFriendlyDateTime(previewNow.AddMinutes(mins), previewNow)
            };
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
            RepaymentReminderService.ClearPreviewState();
            FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.CreditGuardKey, this);
        }
    }
}
