using System.Runtime.Versioning;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Views;
using WpfApplication = System.Windows.Application;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 信用守护后台调度与窗口协调服务（已接入统一 DesktopAlarmHost 精准单闹钟，与桌面图标守护完全解耦）
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class RepaymentReminderService
{
    private const string AlarmSourceKey = "CreditGuard";

    private static readonly object SyncLock = new();
    private static RepaymentStoreModel _store = new();
    private static RepaymentFloatingWidget? _floatingWidget;
    private static RepaymentConfigWindow? _configWindow;
    private static bool _isInitialized;
    private static bool _isShuttingDown;
    private static string? _lastWidgetFingerprint;
    private static string _lastAlertsSignature = string.Empty;

    public static event Action? StateChanged;

    public static void Initialize()
    {
        if (_isInitialized) return;
        _isInitialized = true;
        _isShuttingDown = false;
        _lastWidgetFingerprint = null;

        lock (SyncLock)
        {
            _store = RepaymentStorageService.Load();
            _lastAlertsSignature = RepaymentScheduleCalculator.ComputeCardsFingerprint(BuildActiveAlertsLocked(DateTime.Now));
        }

        PrivacyCurtainService.ActiveStateChanged += OnPrivacyCurtainStateChanged;

        RunOnUiThread(() =>
        {
            if (_isShuttingDown) return;

            DesktopAlarmHost.RegisterSource(
                AlarmSourceKey,
                ComputeNextWakeTime,
                _ => EvaluateAndRefresh(),
                triggerInitialEvaluation: false);

            EvaluateAndRefresh();
        }, preferSync: false);

        AppLogger.Info($"[CreditGuard] 信用守护服务初始化完成，共加载 {_store.Items.Count} 条配置（已接入精准单闹钟）");
    }

    public static void Shutdown()
    {
        if (!_isInitialized) return;
        _isShuttingDown = true;

        PrivacyCurtainService.ActiveStateChanged -= OnPrivacyCurtainStateChanged;
        DesktopAlarmHost.UnregisterSource(AlarmSourceKey);

        try
        {
            if (_floatingWidget != null)
            {
                FloatingWidgetHostCoordinator.UnregisterWidget(FloatingWidgetHostCoordinator.CreditGuardKey, _floatingWidget);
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

        _lastWidgetFingerprint = null;
        _isInitialized = false;
    }

    private static DateTime? ComputeNextWakeTime(DateTime now)
    {
        lock (SyncLock)
        {
            return RepaymentScheduleCalculator.ComputeNextWakeTime(_store, now);
        }
    }

    private static void OnPrivacyCurtainStateChanged(bool curtainActive)
    {
        // B04：隐私遮罩展开时在 UI 线程同步挂起（保留 TriggerSequence，恢复后维持原堆叠顺序）
        RunOnUiThread(() =>
        {
            if (_isShuttingDown) return;

            if (curtainActive)
            {
                if (_floatingWidget != null)
                {
                    if (_floatingWidget.IsPreviewMode)
                    {
                        _floatingWidget.ClearPreviewCards();
                        _lastWidgetFingerprint = null;
                        FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.CreditGuardKey, _floatingWidget);
                    }
                    else if (_floatingWidget.IsVisible)
                    {
                        FloatingWidgetHostCoordinator.SuspendWidgetForPrivacy(FloatingWidgetHostCoordinator.CreditGuardKey, _floatingWidget);
                    }
                }
            }
            else
            {
                EvaluateAndRefresh();
            }
        }, preferSync: true);
    }

    public static void OpenConfigWindow()
    {
        RunOnUiThread(() =>
        {
            if (_isShuttingDown) return;

            if (_configWindow == null)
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
        }, preferSync: true);
    }

    public static void ShowPreviewWidget()
    {
        RunOnUiThread(() =>
        {
            if (_isShuttingDown || PrivacyCurtainService.IsActive) return;

            var realAlerts = BuildActiveAlerts(DateTime.Now);
            if (realAlerts.Count > 0)
            {
                ShowFloatingWidget(realAlerts, forceUpdate: true);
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

            ShowFloatingWidget(previewCards, forceUpdate: true);
        }, preferSync: true);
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

        DesktopAlarmHost.Recalculate();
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

        DesktopAlarmHost.Recalculate();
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

        DesktopAlarmHost.Recalculate();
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

        DesktopAlarmHost.Recalculate();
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

        DesktopAlarmHost.Recalculate();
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

        DesktopAlarmHost.Recalculate();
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

        DesktopAlarmHost.Recalculate();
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

    public static void SaveWidgetPosition(double? left, double? top)
    {
        lock (SyncLock)
        {
            _store.WidgetLeft = left;
            _store.WidgetTop = top;
            RepaymentStorageService.Save(_store);
        }
    }

    public static void ResetWidgetPosition()
    {
        SaveWidgetPosition(null, null);
        RunOnUiThread(() =>
        {
            FloatingWidgetHostCoordinator.ResetPreferredPosition(FloatingWidgetHostCoordinator.CreditGuardKey);
        }, preferSync: true);
    }

    public static void ClearPreviewState()
    {
        _lastWidgetFingerprint = null;
    }

    public static void EvaluateAndRefresh()
    {
        if (_isShuttingDown) return;

        var alerts = BuildActiveAlerts(DateTime.Now);
        string currentSig = RepaymentScheduleCalculator.ComputeCardsFingerprint(alerts);

        RunOnUiThread(() =>
        {
            if (_isShuttingDown) return;

            if (!string.Equals(currentSig, _lastAlertsSignature, StringComparison.Ordinal))
            {
                _lastAlertsSignature = currentSig;
                NotifyStateChanged();
            }

            if (PrivacyCurtainService.IsActive)
            {
                if (_floatingWidget != null && _floatingWidget.IsVisible)
                {
                    FloatingWidgetHostCoordinator.SuspendWidgetForPrivacy(FloatingWidgetHostCoordinator.CreditGuardKey, _floatingWidget);
                }
                return;
            }

            if (alerts.Count > 0)
            {
                ShowFloatingWidget(alerts, forceUpdate: false);
            }
            else if (_floatingWidget != null && !_floatingWidget.IsPreviewMode &&
                     (_floatingWidget.IsVisible || FloatingWidgetHostCoordinator.IsWidgetSuspended(FloatingWidgetHostCoordinator.CreditGuardKey)))
            {
                _lastWidgetFingerprint = null;
                FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.CreditGuardKey, _floatingWidget);
            }
        }, preferSync: false);
    }

    private static List<RepaymentAlertCardModel> BuildActiveAlerts(DateTime now)
    {
        lock (SyncLock)
        {
            return BuildActiveAlertsLocked(now);
        }
    }

    private static List<RepaymentAlertCardModel> BuildActiveAlertsLocked(DateTime now)
    {
        var results = new List<RepaymentAlertCardModel>();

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

        return results
            .OrderByDescending(c => c.Stage == RepaymentReminderStage.DueDay)
            .ThenBy(c => c.DueDate)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ShowFloatingWidget(List<RepaymentAlertCardModel> cards, bool forceUpdate)
    {
        if (_floatingWidget == null)
        {
            _floatingWidget = new RepaymentFloatingWidget();
            _floatingWidget.Closed += (_, _) =>
            {
                _floatingWidget = null;
                _lastWidgetFingerprint = null;
            };
        }

        string fingerprint = RepaymentScheduleCalculator.ComputeCardsFingerprint(cards);
        if (!forceUpdate &&
            _floatingWidget.IsVisible &&
            string.Equals(_lastWidgetFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }

        _lastWidgetFingerprint = fingerprint;
        _floatingWidget.UpdateCards(cards);

        var (savedLeft, savedTop) = GetSavedWidgetPosition();
        double estHeight = Math.Min(540, 80 + Math.Max(1, cards.Count) * 120);

        FloatingWidgetHostCoordinator.ShowOrUpdateWidget(
            FloatingWidgetHostCoordinator.CreditGuardKey,
            _floatingWidget,
            estHeight,
            savedLeft,
            savedTop);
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

    private static void RunOnUiThread(Action action, bool preferSync)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (preferSync && dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.InvokeAsync(action);
        }
    }

    private static void NotifyStateChanged()
    {
        WpfApplication.Current?.Dispatcher.InvokeAsync(() => StateChanged?.Invoke());
    }
}
