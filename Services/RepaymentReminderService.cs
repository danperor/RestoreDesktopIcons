using System.Windows.Threading;
using Microsoft.Win32;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Views;
using WpfApplication = System.Windows.Application;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 信用守护后台调度与窗口协调服务（与桌面图标守护核心逻辑完全解耦）
/// </summary>
public static class RepaymentReminderService
{
    private static readonly object SyncLock = new();
    private static RepaymentStoreModel _store = new();
    private static DispatcherTimer? _pollTimer;
    private static RepaymentFloatingWidget? _floatingWidget;
    private static RepaymentConfigWindow? _configWindow;
    private static bool _isInitialized;
    private static bool _isShuttingDown;

    public static event Action? StateChanged;

    public static void Initialize()
    {
        if (_isInitialized) return;
        _isInitialized = true;
        _isShuttingDown = false;

        lock (SyncLock)
        {
            _store = RepaymentStorageService.Load();
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        WpfApplication.Current?.Dispatcher.InvokeAsync(() =>
        {
            _pollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(30)
            };
            _pollTimer.Tick += (_, _) => EvaluateAndRefresh();
            _pollTimer.Start();

            EvaluateAndRefresh();
        });

        AppLogger.Info($"[CreditGuard] 信用守护服务初始化完成，共加载 {_store.Items.Count} 条配置");
    }

    public static void Shutdown()
    {
        if (!_isInitialized) return;
        _isShuttingDown = true;

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;

        _pollTimer?.Stop();
        _pollTimer = null;

        try
        {
            if (_floatingWidget != null)
            {
                _floatingWidget.AllowClose = true;
                _floatingWidget.Close();
                _floatingWidget = null;
            }
            if (_configWindow != null)
            {
                _configWindow.Close();
                _configWindow = null;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[CreditGuard] 关闭窗口清理异常: {ex.Message}");
        }

        _isInitialized = false;
    }

    private static void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            WpfApplication.Current?.Dispatcher.InvokeAsync(() => EvaluateAndRefresh());
        }
    }

    private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect)
        {
            WpfApplication.Current?.Dispatcher.InvokeAsync(() => EvaluateAndRefresh());
        }
    }

    public static void OpenConfigWindow()
    {
        WpfApplication.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown) return;

            if (_configWindow == null || !_configWindow.IsLoaded)
            {
                _configWindow = new RepaymentConfigWindow();
                _configWindow.Closed += (_, _) => _configWindow = null;
                _configWindow.Show();
            }
            else
            {
                if (_configWindow.WindowState == System.Windows.WindowState.Minimized)
                    _configWindow.WindowState = System.Windows.WindowState.Normal;
                _configWindow.Show();
                _configWindow.Activate();
            }
        });
    }

    public static void ShowPreviewWidget()
    {
        WpfApplication.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown) return;

            var realAlerts = BuildActiveAlerts(DateTime.Now);
            if (realAlerts.Count > 0)
            {
                ShowFloatingWidget(realAlerts);
                return;
            }

            var today = DateOnly.FromDateTime(DateTime.Now);
            var previewCards = new List<RepaymentAlertCardModel>
            {
                new()
                {
                    ItemId = "__preview_1__",
                    AccountType = RepaymentAccountType.CreditCard,
                    Name = "招商银行信用卡（体验示例）",
                    RepaymentDay = today.Day,
                    Note = "尾号 8821 · 守住满分征信",
                    Stage = RepaymentReminderStage.DueDay,
                    CycleKey = today.ToString("yyyy-MM"),
                    DueDate = today,
                    IsPreview = true
                },
                new()
                {
                    ItemId = "__preview_2__",
                    AccountType = RepaymentAccountType.BankLoan,
                    Name = "微粒贷（体验示例）",
                    RepaymentDay = today.AddDays(1).Day,
                    Note = "从容备好小确幸",
                    Stage = RepaymentReminderStage.DayBefore,
                    CycleKey = today.AddDays(1).ToString("yyyy-MM"),
                    DueDate = today.AddDays(1),
                    IsPreview = true
                }
            };

            ShowFloatingWidget(previewCards);
        });
    }

    public static List<RepaymentItemModel> GetItems()
    {
        lock (SyncLock)
        {
            return _store.Items
                .OrderBy(i => i.RepaymentDay)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public static RepaymentCycleStateModel? GetCycleState(string itemId, string cycleKey)
    {
        lock (SyncLock)
        {
            string key = RepaymentScheduleCalculator.BuildCycleStateKey(itemId, cycleKey);
            return _store.CycleStates.TryGetValue(key, out var state) ? state : null;
        }
    }

    public static void UpsertItem(RepaymentItemModel item)
    {
        lock (SyncLock)
        {
            int idx = _store.Items.FindIndex(x => x.Id == item.Id);
            if (idx >= 0)
            {
                _store.Items[idx] = item;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(item.Id))
                    item.Id = Guid.NewGuid().ToString("N");
                item.CreatedAt = DateTime.Now;
                _store.Items.Add(item);
            }
            RepaymentStorageService.Save(_store);
        }

        EvaluateAndRefresh();
        NotifyStateChanged();
    }

    public static void DeleteItem(string itemId)
    {
        lock (SyncLock)
        {
            _store.Items.RemoveAll(x => x.Id == itemId);
            var relatedKeys = _store.CycleStates.Keys
                .Where(k => k.StartsWith(itemId + "_", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (string k in relatedKeys)
                _store.CycleStates.Remove(k);

            RepaymentStorageService.Save(_store);
        }

        EvaluateAndRefresh();
        NotifyStateChanged();
    }

    public static void SnoozeItem(string itemId, string cycleKey, RepaymentReminderStage stage, int minutes)
    {
        lock (SyncLock)
        {
            var state = GetOrCreateCycleState(itemId, cycleKey);
            state.SnoozeUntil = DateTime.Now.AddMinutes(minutes);
            state.SnoozedStage = stage;
            RepaymentStorageService.Save(_store);
        }

        EvaluateAndRefresh();
        NotifyStateChanged();
    }

    public static void DismissStage(string itemId, string cycleKey, RepaymentReminderStage stage)
    {
        lock (SyncLock)
        {
            var state = GetOrCreateCycleState(itemId, cycleKey);
            if (stage == RepaymentReminderStage.DayBefore)
                state.DayBeforeDismissed = true;
            else
                state.DueDayDismissed = true;

            state.SnoozeUntil = null;
            state.SnoozedStage = null;
            RepaymentStorageService.Save(_store);
        }

        EvaluateAndRefresh();
        NotifyStateChanged();
    }

    public static void MarkPaidForCycle(string itemId, string cycleKey)
    {
        lock (SyncLock)
        {
            var state = GetOrCreateCycleState(itemId, cycleKey);
            state.PaidForCycle = true;
            state.SnoozeUntil = null;
            state.SnoozedStage = null;
            RepaymentStorageService.Save(_store);
        }

        EvaluateAndRefresh();
        NotifyStateChanged();
    }

    public static void ResetCycleState(string itemId, string cycleKey)
    {
        lock (SyncLock)
        {
            string key = RepaymentScheduleCalculator.BuildCycleStateKey(itemId, cycleKey);
            if (_store.CycleStates.Remove(key))
            {
                RepaymentStorageService.Save(_store);
            }
        }

        EvaluateAndRefresh();
        NotifyStateChanged();
    }

    public static int GetSnoozedCount()
    {
        DateTime now = DateTime.Now;
        DateOnly today = DateOnly.FromDateTime(now);
        int count = 0;

        lock (SyncLock)
        {
            foreach (var item in _store.Items)
            {
                if (!item.IsEnabled) continue;
                var match = RepaymentScheduleCalculator.EvaluateDate(item, today);
                if (match == null) continue;

                string key = RepaymentScheduleCalculator.BuildCycleStateKey(item.Id, match.CycleKey);
                if (_store.CycleStates.TryGetValue(key, out var state) &&
                    !state.PaidForCycle &&
                    state.SnoozeUntil.HasValue &&
                    state.SnoozedStage == match.Stage &&
                    now < state.SnoozeUntil.Value)
                {
                    count++;
                }
            }
        }

        return count;
    }

    public static void WakeSnoozedItems()
    {
        DateTime now = DateTime.Now;
        DateOnly today = DateOnly.FromDateTime(now);
        bool changed = false;

        lock (SyncLock)
        {
            foreach (var item in _store.Items)
            {
                var match = RepaymentScheduleCalculator.EvaluateDate(item, today);
                if (match == null) continue;

                string key = RepaymentScheduleCalculator.BuildCycleStateKey(item.Id, match.CycleKey);
                if (_store.CycleStates.TryGetValue(key, out var state) && state.SnoozeUntil.HasValue)
                {
                    state.SnoozeUntil = null;
                    state.SnoozedStage = null;
                    changed = true;
                }
            }

            if (changed)
                RepaymentStorageService.Save(_store);
        }

        EvaluateAndRefresh();
        if (changed)
            NotifyStateChanged();
    }

    public static (double? Left, double? Top) GetSavedWidgetPosition()
    {
        lock (SyncLock)
        {
            return (_store.WidgetLeft, _store.WidgetTop);
        }
    }

    public static void SaveWidgetPosition(double left, double top)
    {
        lock (SyncLock)
        {
            _store.WidgetLeft = left;
            _store.WidgetTop = top;
            RepaymentStorageService.Save(_store);
        }
    }

    public static void EvaluateAndRefresh()
    {
        if (_isShuttingDown) return;

        var alerts = BuildActiveAlerts(DateTime.Now);

        WpfApplication.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown) return;

            if (alerts.Count > 0)
            {
                ShowFloatingWidget(alerts);
            }
            else if (_floatingWidget != null && !_floatingWidget.IsPreviewMode && _floatingWidget.IsVisible)
            {
                _floatingWidget.Hide();
            }
        });
    }

    private static List<RepaymentAlertCardModel> BuildActiveAlerts(DateTime now)
    {
        var results = new List<RepaymentAlertCardModel>();

        lock (SyncLock)
        {
            foreach (var item in _store.Items)
            {
                if (RepaymentScheduleCalculator.ShouldShowPopup(item, _store, now, out var match) && match != null)
                {
                    results.Add(new RepaymentAlertCardModel
                    {
                        ItemId = item.Id,
                        AccountType = item.AccountType,
                        Name = item.Name,
                        RepaymentDay = item.RepaymentDay,
                        Note = item.Note,
                        Stage = match.Stage,
                        CycleKey = match.CycleKey,
                        DueDate = match.DueDate,
                        IsPreview = false
                    });
                }
            }
        }

        return results
            .OrderByDescending(c => c.Stage == RepaymentReminderStage.DueDay)
            .ThenBy(c => c.DueDate)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ShowFloatingWidget(List<RepaymentAlertCardModel> cards)
    {
        if (_floatingWidget == null || !_floatingWidget.IsLoaded)
        {
            _floatingWidget = new RepaymentFloatingWidget();
        }

        _floatingWidget.UpdateCards(cards);

        if (!_floatingWidget.IsVisible)
        {
            _floatingWidget.EnsurePositionInsideWorkArea();
            _floatingWidget.Show();
        }
    }

    private static RepaymentCycleStateModel GetOrCreateCycleState(string itemId, string cycleKey)
    {
        string key = RepaymentScheduleCalculator.BuildCycleStateKey(itemId, cycleKey);
        if (!_store.CycleStates.TryGetValue(key, out var state))
        {
            state = new RepaymentCycleStateModel();
            _store.CycleStates[key] = state;
        }
        return state;
    }

    private static void NotifyStateChanged()
    {
        WpfApplication.Current?.Dispatcher.InvokeAsync(() => StateChanged?.Invoke());
    }
}
