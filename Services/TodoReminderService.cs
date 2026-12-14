using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Interop;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Views;
using Windows.Win32;
using Windows.Win32.Foundation;
using WpfApplication = System.Windows.Application;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 随手备忘守护后台调度与窗口协调服务（接入统一 DesktopAlarmHost 精准单闹钟 + Cronos 周期引擎）：
/// - 支持「静默收纳」「单次定时」「周期重复 / Cron」三种模式；
/// - 0 空转轮询：由 DesktopAlarmHost 精准预约最近一次唤醒时刻，并统一响应休眠唤醒/解锁/系统改时；
/// - 卡片指纹防抖（B01）：仅内容实质变化时更新浮窗，绝不打断暂搁下拉菜单与滚动条；
/// - 到点跃迁自动广播 StateChanged（B01）：实时刷新托盘菜单、侧边栏与管理窗口；
/// - 隐私毛玻璃遮罩临时挂起保序（B04）与全局热键同步激活聚焦（B06）。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class TodoReminderService
{
    private const string AlarmSourceKey = "TodoMemo";

    private static readonly object SyncLock = new();
    private static TodoMemoStoreModel _store = new();
    private static TodoFloatingWidget? _floatingWidget;
    private static TodoMemoConfigWindow? _configWindow;
    private static TodoQuickAddWindow? _quickAddWindow;
    private static bool _isInitialized;
    private static bool _isShuttingDown;
    private static bool _isManualPeekOpen;
    private static string? _lastWidgetFingerprint;
    private static string _lastDueSignature = string.Empty;

    public static event Action? StateChanged;

    public static void Initialize()
    {
        if (_isInitialized) return;
        _isInitialized = true;
        _isShuttingDown = false;
        _isManualPeekOpen = false;
        _lastWidgetFingerprint = null;

        lock (SyncLock)
        {
            _store = TodoMemoStorageService.Load();
            _lastDueSignature = TodoMemoScheduleEngine.ComputeDueSignature(_store.Items, DateTime.Now);
        }

        PrivacyCurtainService.ActiveStateChanged += OnPrivacyCurtainStateChanged;

        RunOnUiThread(() =>
        {
            if (_isShuttingDown) return;

            ApplyStoredHotkey();

            DesktopAlarmHost.RegisterSource(
                AlarmSourceKey,
                ComputeNextWakeTime,
                _ => EvaluateAndRefresh(),
                triggerInitialEvaluation: false);

            EvaluateAndRefresh();
        }, preferSync: false);

        AppLogger.Info($"[TodoGuard] 随手备忘守护初始化完成，共加载 {_store.Items.Count} 条记录（已接入精准单闹钟与 Cronos）");
    }

    public static void Shutdown()
    {
        if (!_isInitialized) return;
        _isShuttingDown = true;

        PrivacyCurtainService.ActiveStateChanged -= OnPrivacyCurtainStateChanged;
        DesktopAlarmHost.UnregisterSource(AlarmSourceKey);
        GlobalHotkeyService.Shutdown();

        try
        {
            if (_floatingWidget != null)
            {
                FloatingWidgetHostCoordinator.UnregisterWidget(FloatingWidgetHostCoordinator.TodoMemoKey, _floatingWidget);
                _floatingWidget.AllowClose = true;
                _floatingWidget.Close();
                _floatingWidget = null;
            }
            if (_quickAddWindow != null)
            {
                _quickAddWindow.Close();
                _quickAddWindow = null;
            }
            if (_configWindow != null)
            {
                _configWindow.Close();
                _configWindow = null;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[TodoGuard] 关闭窗口清理异常: {ex.Message}");
        }

        _isManualPeekOpen = false;
        _lastWidgetFingerprint = null;
        _isInitialized = false;
    }

    private static DateTime? ComputeNextWakeTime(DateTime now)
    {
        lock (SyncLock)
        {
            return TodoMemoScheduleEngine.ComputeNextWakeTime(_store.Items, now);
        }
    }

    private static void OnPrivacyCurtainStateChanged(bool curtainActive)
    {
        // B04：隐私遮罩展开时在 UI 线程同步挂起（保留 TriggerSequence，无 1 帧穿模）
        RunOnUiThread(() =>
        {
            if (_isShuttingDown) return;

            if (curtainActive)
            {
                if (_floatingWidget != null)
                {
                    if (_floatingWidget.IsPreviewMode)
                    {
                        // 体验预览不保留挂起序号，直接关闭清理防止产生幽灵槽位
                        _floatingWidget.ClearPreviewCards();
                        _lastWidgetFingerprint = null;
                        FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.TodoMemoKey, _floatingWidget);
                    }
                    else if (_floatingWidget.IsVisible)
                    {
                        FloatingWidgetHostCoordinator.SuspendWidgetForPrivacy(FloatingWidgetHostCoordinator.TodoMemoKey, _floatingWidget);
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
                _configWindow = new TodoMemoConfigWindow();
                _configWindow.Closed += (_, _) => _configWindow = null;
                _configWindow.Show();
            }
            else
            {
                if (_configWindow.WindowState == WindowState.Minimized)
                    _configWindow.WindowState = WindowState.Normal;
                _configWindow.Show();
                _configWindow.Activate();
                _configWindow.Topmost = true;
                _configWindow.Topmost = false;
                _configWindow.Focus();
            }
        }, preferSync: true);
    }

    /// <summary>
    /// 唤出 3 秒快速记一笔微浮窗（B06：在 WM_HOTKEY 线程同步激活聚焦；重复按热键智能切换且不清空未保存输入）
    /// </summary>
    public static void OpenQuickAddWindow(bool fromHotkey = false)
    {
        RunOnUiThread(() =>
        {
            if (_isShuttingDown || PrivacyCurtainService.IsActive) return;

            if (_quickAddWindow == null)
            {
                _quickAddWindow = new TodoQuickAddWindow();
                _quickAddWindow.Closed += (_, _) => _quickAddWindow = null;
                _quickAddWindow.Show();
                BringWindowToForegroundAndFocus(_quickAddWindow);
                _quickAddWindow.FocusTitleInput();
                return;
            }

            if (fromHotkey && _quickAddWindow.IsVisible && _quickAddWindow.IsActive && _quickAddWindow.IsInputEmpty)
            {
                _quickAddWindow.Close();
                return;
            }

            if (_quickAddWindow.WindowState == WindowState.Minimized)
                _quickAddWindow.WindowState = WindowState.Normal;

            _quickAddWindow.Show();
            BringWindowToForegroundAndFocus(_quickAddWindow);
            _quickAddWindow.FocusTitleInput();
        }, preferSync: true);
    }

    /// <summary>
    /// 手动一键唤出当前所有待处理备忘（含静默收纳、单次定时与周期重复）到独立桌面浮窗
    /// </summary>
    public static void ShowManualPeekWidget()
    {
        RunOnUiThread(() =>
        {
            if (_isShuttingDown || PrivacyCurtainService.IsActive) return;

            var cards = BuildManualPeekCards(DateTime.Now);
            if (cards.Count == 0)
            {
                OpenQuickAddWindow();
                return;
            }

            _isManualPeekOpen = true;
            ShowFloatingWidget(cards, isManualPeekView: true, forceUpdate: true);
            NotifyStateChanged();
        }, preferSync: true);
    }

    /// <summary>
    /// 在备忘管理窗口点击「唤出待办浮窗」：若有真实待办直接展示真实卡片，否则展示体验示例（同样参与多浮窗堆叠）
    /// </summary>
    public static void ShowPreviewWidget()
    {
        RunOnUiThread(() =>
        {
            if (_isShuttingDown || PrivacyCurtainService.IsActive) return;

            DateTime now = DateTime.Now;
            var realDue = BuildDueCards(now);
            if (realDue.Count > 0)
            {
                ShowFloatingWidget(realDue, isManualPeekView: false, forceUpdate: true);
                return;
            }

            var realPeek = BuildManualPeekCards(now);
            if (realPeek.Count > 0)
            {
                _isManualPeekOpen = true;
                ShowFloatingWidget(realPeek, isManualPeekView: true, forceUpdate: true);
                return;
            }

            var previewCards = new List<TodoAlertCardModel>
            {
                new()
                {
                    ItemId = "__todo_preview_1__",
                    Title = "给客户补发项目排期表（体验示例）",
                    Note = "等下午技术评审定稿后再发",
                    Priority = TodoMemoPriority.High,
                    Mode = TodoMemoReminderMode.Scheduled,
                    RemindAt = now,
                    DeferCount = 1,
                    IsDueNow = true,
                    IsManualPeek = false,
                    IsPreview = true,
                    StageBadgeText = "到点提醒",
                    TimeHintText = $"原定 今天 {now:HH:mm}"
                },
                new()
                {
                    ItemId = "__todo_preview_2__",
                    Title = "每周五提交周报（周期示例）",
                    Note = "完成后自动推进至下周五",
                    Priority = TodoMemoPriority.Normal,
                    Mode = TodoMemoReminderMode.Recurring,
                    RecurrenceSummary = "每周五 17:00",
                    RemindAt = now.AddDays(1),
                    DeferCount = 0,
                    IsDueNow = false,
                    IsManualPeek = false,
                    IsPreview = true,
                    StageBadgeText = "周期计划中",
                    TimeHintText = "下次 明天 17:00"
                }
            };

            ShowFloatingWidget(previewCards, isManualPeekView: false, forceUpdate: true);
        }, preferSync: true);
    }

    /// <summary>
    /// 收起手动查看或体验预览视图（同时修复 B02：Alt+F4 关闭后不再诈尸）
    /// </summary>
    public static void CloseManualOrPreviewView()
    {
        RunOnUiThread(() =>
        {
            _isManualPeekOpen = false;
            _lastWidgetFingerprint = null;

            if (_floatingWidget != null && _floatingWidget.IsPreviewMode)
            {
                _floatingWidget.ClearPreviewCards();
                FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.TodoMemoKey, _floatingWidget);
                return;
            }

            EvaluateAndRefresh();
            NotifyStateChanged();
        }, preferSync: true);
    }

    public static List<TodoMemoItemModel> GetItems()
    {
        lock (SyncLock)
        {
            return _store.Items
                .Select(i => i.Clone())
                .ToList();
        }
    }

    public static TodoMemoItemModel? GetItemById(string itemId)
    {
        lock (SyncLock)
        {
            return _store.Items.FirstOrDefault(x => x.Id == itemId)?.Clone();
        }
    }

    public static int GetActiveCount()
    {
        lock (SyncLock)
        {
            return _store.Items.Count(i => i.Status == TodoMemoStatus.Active);
        }
    }

    public static int GetDueCount()
    {
        DateTime now = DateTime.Now;
        lock (SyncLock)
        {
            return _store.Items.Count(i => TodoMemoScheduleEngine.ShouldTriggerPopup(i, now));
        }
    }

    public static int GetSilentInboxCount()
    {
        lock (SyncLock)
        {
            return _store.Items.Count(i =>
                i.Status == TodoMemoStatus.Active &&
                i.Mode == TodoMemoReminderMode.SilentInbox);
        }
    }

    public static DateTime? GetNextUpcomingRemindAt()
    {
        DateTime now = DateTime.Now;
        lock (SyncLock)
        {
            return TodoMemoScheduleEngine.ComputeNextItemRemindAt(_store.Items, now);
        }
    }

    public static TodoMemoItemModel QuickAdd(
        string title,
        string note,
        TodoMemoPriority priority,
        DateTime? remindAt)
    {
        DateTime now = DateTime.Now;
        var item = new TodoMemoItemModel
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = title.Trim(),
            Note = note?.Trim() ?? string.Empty,
            Priority = priority,
            Status = TodoMemoStatus.Active,
            Mode = remindAt.HasValue ? TodoMemoReminderMode.Scheduled : TodoMemoReminderMode.SilentInbox,
            RemindAt = remindAt,
            DeferCount = 0,
            CreatedAt = now,
            UpdatedAt = now
        };

        UpsertItem(item);
        return item;
    }

    public static void UpsertItem(TodoMemoItemModel item)
    {
        DateTime now = DateTime.Now;
        lock (SyncLock)
        {
            var copy = item.Clone();
            copy.Title = copy.Title.Trim();
            copy.Note = copy.Note?.Trim() ?? string.Empty;
            copy.UpdatedAt = now;

            if (copy.Mode == TodoMemoReminderMode.SilentInbox)
            {
                copy.RemindAt = null;
                copy.CronExpression = string.Empty;
            }
            else if (copy.Mode == TodoMemoReminderMode.Recurring)
            {
                copy.CronExpression = copy.CronExpression?.Trim() ?? string.Empty;
                if (!copy.RemindAt.HasValue && !string.IsNullOrWhiteSpace(copy.CronExpression))
                {
                    copy.RemindAt = TodoMemoScheduleEngine.GetNextCronOccurrence(copy.CronExpression, now);
                }
            }
            else
            {
                copy.CronExpression = string.Empty;
            }

            int idx = _store.Items.FindIndex(x => x.Id == copy.Id);
            if (idx >= 0)
            {
                _store.Items[idx] = copy;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(copy.Id))
                    copy.Id = Guid.NewGuid().ToString("N");
                copy.CreatedAt = now;
                _store.Items.Add(copy);
            }

            TodoMemoStorageService.Save(_store);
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
            TodoMemoStorageService.Save(_store);
        }

        DesktopAlarmHost.Recalculate();
        EvaluateAndRefresh();
        NotifyStateChanged();
    }

    public static void DeferItem(string itemId, DateTime nextRemindAt)
    {
        DateTime now = DateTime.Now;
        bool changed = false;

        lock (SyncLock)
        {
            var item = _store.Items.FirstOrDefault(x => x.Id == itemId);
            if (item != null)
            {
                TodoMemoScheduleEngine.DeferTo(item, nextRemindAt, now);
                TodoMemoStorageService.Save(_store);
                changed = true;
            }
        }

        if (changed)
        {
            DesktopAlarmHost.Recalculate();
            EvaluateAndRefresh();
            NotifyStateChanged();
        }
    }

    public static void MoveItemToSilentInbox(string itemId)
    {
        DateTime now = DateTime.Now;
        bool changed = false;

        lock (SyncLock)
        {
            var item = _store.Items.FirstOrDefault(x => x.Id == itemId);
            if (item != null)
            {
                TodoMemoScheduleEngine.MoveToSilentInbox(item, now);
                TodoMemoStorageService.Save(_store);
                changed = true;
            }
        }

        if (changed)
        {
            DesktopAlarmHost.Recalculate();
            EvaluateAndRefresh();
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// 标记完成：周期项自动推进至下一周期（返回 true）；普通项归档为已完成（返回 false）
    /// </summary>
    public static bool CompleteOrAdvanceItem(string itemId)
    {
        DateTime now = DateTime.Now;
        bool changed = false;
        bool advancedToNextCycle = false;

        lock (SyncLock)
        {
            var item = _store.Items.FirstOrDefault(x => x.Id == itemId);
            if (item != null)
            {
                advancedToNextCycle = TodoMemoScheduleEngine.CompleteOrAdvance(item, now);
                TodoMemoStorageService.Save(_store);
                changed = true;
            }
        }

        if (changed)
        {
            DesktopAlarmHost.Recalculate();
            EvaluateAndRefresh();
            NotifyStateChanged();
        }

        return advancedToNextCycle;
    }

    /// <summary>
    /// 强制归档为已完成（用于永久停止周期任务或直接归档普通待办）
    /// </summary>
    public static void MarkCompleted(string itemId)
    {
        DateTime now = DateTime.Now;
        bool changed = false;

        lock (SyncLock)
        {
            var item = _store.Items.FirstOrDefault(x => x.Id == itemId);
            if (item != null)
            {
                TodoMemoScheduleEngine.MarkCompleted(item, now);
                TodoMemoStorageService.Save(_store);
                changed = true;
            }
        }

        if (changed)
        {
            DesktopAlarmHost.Recalculate();
            EvaluateAndRefresh();
            NotifyStateChanged();
        }
    }

    public static void RestoreItem(string itemId, DateTime? nextRemindAt = null)
    {
        DateTime now = DateTime.Now;
        bool changed = false;

        lock (SyncLock)
        {
            var item = _store.Items.FirstOrDefault(x => x.Id == itemId);
            if (item != null)
            {
                TodoMemoScheduleEngine.RestoreToActive(item, nextRemindAt, now);
                TodoMemoStorageService.Save(_store);
                changed = true;
            }
        }

        if (changed)
        {
            DesktopAlarmHost.Recalculate();
            EvaluateAndRefresh();
            NotifyStateChanged();
        }
    }

    public static int ClearCompletedItems()
    {
        int removed;
        lock (SyncLock)
        {
            removed = _store.Items.RemoveAll(x => x.Status == TodoMemoStatus.Completed);
            if (removed > 0)
            {
                TodoMemoStorageService.Save(_store);
            }
        }

        if (removed > 0)
        {
            NotifyStateChanged();
        }
        return removed;
    }

    public static (bool Enabled, TodoHotkeyModifiers Modifiers, string KeyName, string DisplayText) GetHotkeySettings()
    {
        lock (SyncLock)
        {
            string display = GlobalHotkeyService.FormatHotkeyDisplay(_store.GlobalHotkeyModifiers, _store.GlobalHotkeyKey);
            return (_store.GlobalHotkeyEnabled, _store.GlobalHotkeyModifiers, _store.GlobalHotkeyKey, display);
        }
    }

    public static bool TryUpdateHotkeySettings(
        bool enabled,
        TodoHotkeyModifiers modifiers,
        string keyName,
        out string? errorMessage)
    {
        errorMessage = null;

        bool prevEnabled;
        TodoHotkeyModifiers prevMods;
        string prevKey;
        lock (SyncLock)
        {
            prevEnabled = _store.GlobalHotkeyEnabled;
            prevMods = _store.GlobalHotkeyModifiers;
            prevKey = _store.GlobalHotkeyKey;
        }

        if (!GlobalHotkeyService.TryApply(enabled, modifiers, keyName, () => OpenQuickAddWindow(fromHotkey: true), out errorMessage))
        {
            if (prevEnabled)
            {
                GlobalHotkeyService.TryApply(true, prevMods, prevKey, () => OpenQuickAddWindow(fromHotkey: true), out _);
            }
            return false;
        }

        lock (SyncLock)
        {
            _store.GlobalHotkeyEnabled = enabled;
            _store.GlobalHotkeyModifiers = modifiers;
            _store.GlobalHotkeyKey = keyName;
            TodoMemoStorageService.Save(_store);
        }

        NotifyStateChanged();
        return true;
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
            TodoMemoStorageService.Save(_store);
        }
    }

    public static void ResetWidgetPosition()
    {
        SaveWidgetPosition(null, null);
        RunOnUiThread(() =>
        {
            FloatingWidgetHostCoordinator.ResetPreferredPosition(FloatingWidgetHostCoordinator.TodoMemoKey);
        }, preferSync: true);
    }

    public static void EvaluateAndRefresh()
    {
        if (_isShuttingDown) return;

        RunOnUiThread(() =>
        {
            if (_isShuttingDown) return;

            DateTime now = DateTime.Now;
            string currentDueSig;
            lock (SyncLock)
            {
                currentDueSig = TodoMemoScheduleEngine.ComputeDueSignature(_store.Items, now);
            }

            // B01 修复：定时项自然跨过到点时刻时立即同步广播，刷新托盘计数、侧边栏与管理窗口
            bool dueSetChanged = !string.Equals(currentDueSig, _lastDueSignature, StringComparison.Ordinal);
            if (dueSetChanged)
            {
                _lastDueSignature = currentDueSig;
                NotifyStateChanged();
            }

            if (PrivacyCurtainService.IsActive)
            {
                if (_floatingWidget != null && _floatingWidget.IsVisible)
                {
                    FloatingWidgetHostCoordinator.SuspendWidgetForPrivacy(FloatingWidgetHostCoordinator.TodoMemoKey, _floatingWidget);
                }
                return;
            }

            if (_isManualPeekOpen)
            {
                var peekCards = BuildManualPeekCards(now);
                if (peekCards.Count > 0)
                {
                    ShowFloatingWidget(peekCards, isManualPeekView: true, forceUpdate: false);
                }
                else
                {
                    _isManualPeekOpen = false;
                    _lastWidgetFingerprint = null;
                    if (_floatingWidget != null && !_floatingWidget.IsPreviewMode &&
                        (_floatingWidget.IsVisible || FloatingWidgetHostCoordinator.IsWidgetSuspended(FloatingWidgetHostCoordinator.TodoMemoKey)))
                    {
                        FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.TodoMemoKey, _floatingWidget);
                    }
                }
                return;
            }

            var dueCards = BuildDueCards(now);
            if (dueCards.Count > 0)
            {
                ShowFloatingWidget(dueCards, isManualPeekView: false, forceUpdate: false);
            }
            else if (_floatingWidget != null && !_floatingWidget.IsPreviewMode &&
                     (_floatingWidget.IsVisible || FloatingWidgetHostCoordinator.IsWidgetSuspended(FloatingWidgetHostCoordinator.TodoMemoKey)))
            {
                _lastWidgetFingerprint = null;
                FloatingWidgetHostCoordinator.HideWidget(FloatingWidgetHostCoordinator.TodoMemoKey, _floatingWidget);
            }
        }, preferSync: false);
    }

    private static List<TodoAlertCardModel> BuildDueCards(DateTime now)
    {
        lock (SyncLock)
        {
            var due = TodoMemoScheduleEngine.SelectDueItems(_store.Items, now);
            return due.Select(i => TodoMemoScheduleEngine.BuildAlertCard(i, now, isManualPeek: false)).ToList();
        }
    }

    private static List<TodoAlertCardModel> BuildManualPeekCards(DateTime now)
    {
        lock (SyncLock)
        {
            var active = TodoMemoScheduleEngine.SelectManualPeekItems(_store.Items, now);
            return active.Select(i => TodoMemoScheduleEngine.BuildAlertCard(i, now, isManualPeek: true)).ToList();
        }
    }

    private static void ShowFloatingWidget(List<TodoAlertCardModel> cards, bool isManualPeekView, bool forceUpdate)
    {
        if (_floatingWidget == null)
        {
            _floatingWidget = new TodoFloatingWidget();
            _floatingWidget.Closed += (_, _) =>
            {
                _floatingWidget = null;
                _lastWidgetFingerprint = null;
            };
        }

        string fingerprint = TodoMemoScheduleEngine.ComputeCardsFingerprint(cards, isManualPeekView);

        // B01 修复：浮窗已可见且展示内容完全一致时跳过重建，防止打断暂搁下拉菜单与滚动位置
        if (!forceUpdate &&
            _floatingWidget.IsVisible &&
            string.Equals(_lastWidgetFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }

        _lastWidgetFingerprint = fingerprint;
        _floatingWidget.UpdateCards(cards, isManualPeekView);

        var (savedLeft, savedTop) = GetSavedWidgetPosition();
        double estHeight = Math.Min(540, 86 + Math.Max(1, cards.Count) * 124);

        FloatingWidgetHostCoordinator.ShowOrUpdateWidget(
            FloatingWidgetHostCoordinator.TodoMemoKey,
            _floatingWidget,
            estHeight,
            savedLeft,
            savedTop);
    }

    private static void ApplyStoredHotkey()
    {
        bool enabled;
        TodoHotkeyModifiers mods;
        string key;
        lock (SyncLock)
        {
            enabled = _store.GlobalHotkeyEnabled;
            mods = _store.GlobalHotkeyModifiers;
            key = _store.GlobalHotkeyKey;
        }

        if (!enabled) return;

        if (!GlobalHotkeyService.TryApply(true, mods, key, () => OpenQuickAddWindow(fromHotkey: true), out string? err))
        {
            AppLogger.Warn($"[TodoGuard] 启动时恢复全局快捷键失败: {err}");
        }
    }

    private static void BringWindowToForegroundAndFocus(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                PInvoke.SetForegroundWindow(new HWND(hwnd));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[TodoGuard] 前台激活速记窗异常: {ex.Message}");
        }
        window.Activate();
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
