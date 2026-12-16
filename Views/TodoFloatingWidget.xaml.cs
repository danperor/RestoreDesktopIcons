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
public partial class TodoFloatingWidget : Window, IAdaptiveFloatingWidget
{
    private readonly ObservableCollection<TodoAlertCardModel> _cards = [];

    public bool AllowClose { get; set; }
    public bool IsPreviewMode { get; private set; }
    public bool IsManualPeekView { get; private set; }

    public TodoFloatingWidget()
    {
        InitializeComponent();
        CardsItemsControl.ItemsSource = _cards;
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                FloatingWidgetHostCoordinator.NotifyWidgetSizeChanged(FloatingWidgetHostCoordinator.TodoMemoKey);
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

    public void UpdateCards(IReadOnlyList<TodoAlertCardModel> cards, bool isManualPeekView)
    {
        _cards.Clear();
        foreach (var c in cards)
            _cards.Add(c);

        IsPreviewMode = cards.Count > 0 && cards.All(c => c.IsPreview);
        IsManualPeekView = !IsPreviewMode && isManualPeekView;

        if (IsPreviewMode)
        {
            TxtModeTag.Text = "体验预览";
            ModeTag.Visibility = Visibility.Visible;
            BtnCloseView.Visibility = Visibility.Visible;
            BtnCloseView.ToolTip = "关闭体验预览";
        }
        else if (IsManualPeekView)
        {
            TxtModeTag.Text = "手动查看";
            ModeTag.Visibility = Visibility.Visible;
            BtnCloseView.Visibility = Visibility.Visible;
            bool hasDue = cards.Any(c => c.IsDueNow);
            BtnCloseView.ToolTip = hasDue
                ? "收起手动查看（已到期的提醒仍将保留，直至暂搁或完成）"
                : "收起手动查看视图";
        }
        else
        {
            ModeTag.Visibility = Visibility.Collapsed;
            BtnCloseView.Visibility = Visibility.Collapsed;
        }

        TxtCountBadge.Text = $"{_cards.Count} 项待办";

        if (_cards.Count == 0)
        {
            FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.TodoMemoKey, this);
        }
    }

    public void ClearPreviewCards()
    {
        _cards.Clear();
        IsPreviewMode = false;
        IsManualPeekView = false;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            // B02 修复：按 Alt+F4 关闭手动查看/预览态时同步复位 _isManualPeekOpen，避免后续被重弹
            if (IsManualPeekView || IsPreviewMode)
            {
                TodoReminderService.CloseManualOrPreviewView();
            }
            else
            {
                FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.TodoMemoKey, this);
            }
            return;
        }
        base.OnClosing(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;

        if (e.ClickCount == 2)
        {
            TodoReminderService.ResetWidgetPosition();
            return;
        }

        double startLeft = Left;
        double startTop = Top;
        FloatingWidgetHostCoordinator.BeginUserDrag(FloatingWidgetHostCoordinator.TodoMemoKey);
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
                    FloatingWidgetHostCoordinator.TodoMemoKey,
                    Left,
                    Top,
                    out bool snappedToDefault);

                if (snappedToDefault)
                    TodoReminderService.SaveWidgetPosition(null, null);
                else
                    TodoReminderService.SaveWidgetPosition(Left, Top);
            }
            else
            {
                FloatingWidgetHostCoordinator.EndUserDrag(
                    FloatingWidgetHostCoordinator.TodoMemoKey,
                    null,
                    null,
                    out _);
            }
        }
    }

    private void MenuResetPosition_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.ResetWidgetPosition();
    }

    private void BtnQuickAdd_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.OpenQuickAddWindow();
    }

    private void BtnOpenManager_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.OpenConfigWindow();
    }

    private void BtnCloseView_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.CloseManualOrPreviewView();
    }

    private void BtnDefer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton btn || btn.Tag is not TodoAlertCardModel card)
            return;

        var menu = ModernContextMenu.CreateAttachedMenu(btn, PlacementMode.Top);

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
            // B07 修复：相对偏移预设在点击瞬间按实时 DateTime.Now 结算
            item.Click += (_, _) => HandleDeferOption(card, capturedOpt);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());

        var customItem = new WpfMenuItem { Header = "📅 自定义下次提醒时间..." };
        customItem.Click += (_, _) => HandleCustomDefer(card);
        menu.Items.Add(customItem);

        if (card.Mode != TodoMemoReminderMode.SilentInbox)
        {
            string silentText = card.IsRecurring
                ? "📥 暂停周期并转为静默收纳"
                : "📥 转为静默收纳（暂不主动弹窗）";
            var silentItem = new WpfMenuItem { Header = silentText };
            silentItem.Click += (_, _) => HandleMoveToSilent(card);
            menu.Items.Add(silentItem);
        }

        menu.IsOpen = true;
    }

    private void BtnEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton btn || btn.Tag is not TodoAlertCardModel card)
            return;

        if (card.IsPreview)
        {
            TodoReminderService.OpenConfigWindow();
            return;
        }

        var existing = TodoReminderService.GetItemById(card.ItemId);
        if (existing == null) return;

        var dialog = new TodoItemEditDialog(existing) { Topmost = true };
        if (dialog.ShowDialog() == true && dialog.ResultItem != null)
        {
            TodoReminderService.UpsertItem(dialog.ResultItem);
        }
    }

    private void BtnMarkDone_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton btn || btn.Tag is not TodoAlertCardModel card)
            return;

        if (card.IsPreview)
        {
            RemovePreviewCard(card);
            return;
        }

        TodoReminderService.CompleteOrAdvanceItem(card.ItemId);
    }

    private void HandleDeferOption(TodoAlertCardModel card, TodoQuickTimeOption option)
    {
        if (card.IsPreview)
        {
            RemovePreviewCard(card);
            return;
        }

        DateTime now = DateTime.Now;
        DateTime target = option.ResolveTargetTime(now);
        if (target <= now)
        {
            target = now.AddMinutes(15);
        }

        TodoReminderService.DeferItem(card.ItemId, target);
    }

    private void HandleCustomDefer(TodoAlertCardModel card)
    {
        var dialog = new TodoDeferTimeDialog(card.Title, card.RemindAt, showSilentButton: true)
        {
            Topmost = true
        };

        if (dialog.ShowDialog() == true)
        {
            if (card.IsPreview)
            {
                RemovePreviewCard(card);
                return;
            }

            if (dialog.MoveToSilentInbox)
            {
                TodoReminderService.MoveItemToSilentInbox(card.ItemId);
            }
            else if (dialog.SelectedRemindAt.HasValue)
            {
                TodoReminderService.DeferItem(card.ItemId, dialog.SelectedRemindAt.Value);
            }
        }
    }

    private void HandleMoveToSilent(TodoAlertCardModel card)
    {
        if (card.IsPreview)
        {
            RemovePreviewCard(card);
            return;
        }

        TodoReminderService.MoveItemToSilentInbox(card.ItemId);
    }

    private void RemovePreviewCard(TodoAlertCardModel card)
    {
        _cards.Remove(card);
        TxtCountBadge.Text = $"{_cards.Count} 项待办";
        if (_cards.Count == 0)
        {
            IsPreviewMode = false;
            FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.TodoMemoKey, this);
        }
    }
}
