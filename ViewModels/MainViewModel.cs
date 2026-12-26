using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;
using RestoreDesktopIcons.Views;

namespace RestoreDesktopIcons.ViewModels;

public sealed record AutoHideDelayOption(int Seconds, string Label);
public sealed record AutoHideTriggerOption(DesktopTriggerMode Value, string Label);
public sealed record CursorShakeSensitivityOption(CursorShakeSensitivity Value, string Label);
public sealed record CursorShakeScaleOption(double Value, string Label);

public class MainViewModel : ViewModelBase
{
    private LayoutSnapshotModel? _selectedSnapshot;
    private bool _isAutoArrangeActive;
    private bool _areIconsVisible = true;
    private string _topologySummary = string.Empty;
    private string _statusMessage = "就绪";
    private string _clampedNotice = string.Empty;
    private readonly DispatcherTimer _statusTimer;
    private readonly Action _explorerPopupStatusChangedHandler;

    public ObservableCollection<LayoutSnapshotModel> Snapshots { get; } = [];

    public LayoutSnapshotModel? SelectedSnapshot
    {
        get => _selectedSnapshot;
        set
        {
            if (SetProperty(ref _selectedSnapshot, value))
            {
                OnPropertyChanged(nameof(CanRestoreOrDelete));
                (RestoreLayoutCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (DeleteLayoutCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (RenameLayoutCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (ViewScreenshotCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (ViewSpecificScreenshotCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (PinSnapshotToCurrentTopologyCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanRestoreOrDelete));
                OnPropertyChanged(nameof(CanUndoLastRestore));
                (SaveLayoutCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (RestoreLayoutCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (UndoLastRestoreCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (PinSnapshotToCurrentTopologyCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (DeleteLayoutCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (RenameLayoutCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (RefreshStatusCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanRestoreOrDelete => SelectedSnapshot != null && !IsBusy;

    public bool CanUndoLastRestore => !IsBusy && DesktopLayoutProfileManager.HasUndoBackup;

    public bool IsAutoArrangeActive
    {
        get => _isAutoArrangeActive;
        set
        {
            if (SetProperty(ref _isAutoArrangeActive, value))
            {
                OnPropertyChanged(nameof(DesktopLayoutSummary));
            }
        }
    }

    public bool AreIconsVisible
    {
        get => _areIconsVisible;
        set => SetProperty(ref _areIconsVisible, value);
    }

    public IReadOnlyList<AutoHideDelayOption> AutoHideDelayOptions { get; }

    public IReadOnlyList<AutoHideTriggerOption> AutoHideTriggerOptions { get; } =
    [
        new(DesktopTriggerMode.LeftDoubleClick, "鼠标左键双击 (推荐防误触)"),
        new(DesktopTriggerMode.LeftSingleClick, "鼠标左键单击"),
        new(DesktopTriggerMode.AnyClick, "任意按键单击 (左/中/右键)")
    ];

    public bool IsAutoHideEnabled
    {
        get => AutoHideCoordinator.IsEnabled;
        set
        {
            if (AutoHideCoordinator.IsEnabled != value)
            {
                AutoHideCoordinator.IsEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanConfigureAutoHideTrigger));
                OnPropertyChanged(nameof(AutoHideSummary));
                OnPropertyChanged(nameof(DesktopLayoutSummary));
            }
        }
    }

    public int AutoHideDelaySeconds
    {
        get => AutoHideCoordinator.DelaySeconds;
        set
        {
            if (AutoHideCoordinator.DelaySeconds != value)
            {
                AutoHideCoordinator.DelaySeconds = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AutoHideSummary));
                OnPropertyChanged(nameof(DesktopLayoutSummary));
            }
        }
    }

    public bool ShowIconsOnDesktopClick
    {
        get => AutoHideCoordinator.ShowOnDesktopClick;
        set
        {
            if (AutoHideCoordinator.ShowOnDesktopClick != value)
            {
                AutoHideCoordinator.ShowOnDesktopClick = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanConfigureAutoHideTrigger));
                OnPropertyChanged(nameof(AutoHideSummary));
            }
        }
    }

    public DesktopTriggerMode AutoHideTriggerMode
    {
        get => AutoHideCoordinator.TriggerMode;
        set
        {
            if (AutoHideCoordinator.TriggerMode != value)
            {
                AutoHideCoordinator.TriggerMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AutoHideSummary));
            }
        }
    }

    public bool CanConfigureAutoHideTrigger => IsAutoHideEnabled && ShowIconsOnDesktopClick;

    public string AutoHideSummary
    {
        get
        {
            string delayText = AutoHideCoordinator.DelaySeconds >= 60
                ? $"{AutoHideCoordinator.DelaySeconds / 60}分钟"
                : $"{AutoHideCoordinator.DelaySeconds}秒";
            string trigger = AutoHideCoordinator.TriggerMode switch
            {
                DesktopTriggerMode.LeftDoubleClick => "左双击恢复",
                DesktopTriggerMode.LeftSingleClick => "左单击恢复",
                _ => "任意点击恢复"
            };
            return AutoHideCoordinator.IsEnabled
                ? $"运行中 · {delayText} · {trigger}"
                : "空闲时自动隐藏桌面图标";
        }
    }

    public IReadOnlyList<CursorShakeSensitivityOption> CursorShakeSensitivityOptions { get; } =
    [
        new(CursorShakeSensitivity.Low, "低 (防误触)"),
        new(CursorShakeSensitivity.Normal, "标准"),
        new(CursorShakeSensitivity.High, "高灵敏")
    ];

    public IReadOnlyList<CursorShakeScaleOption> CursorShakeScaleOptions { get; } =
    [
        new(3.0, "3x"),
        new(4.0, "4x"),
        new(5.0, "5x")
    ];

    public bool IsCursorShakeLocateEnabled
    {
        get => CursorShakeLocateCoordinator.IsEnabled;
        set
        {
            if (CursorShakeLocateCoordinator.IsEnabled != value)
            {
                CursorShakeLocateCoordinator.IsEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CursorShakeLocateSummary));
            }
        }
    }

    public CursorShakeSensitivity CursorShakeSensitivity
    {
        get => CursorShakeLocateCoordinator.Sensitivity;
        set
        {
            if (CursorShakeLocateCoordinator.Sensitivity != value)
            {
                CursorShakeLocateCoordinator.Sensitivity = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CursorShakeLocateSummary));
            }
        }
    }

    public double CursorShakeMaxScale
    {
        get => SnapCursorShakeScalePreset(CursorShakeLocateCoordinator.MagnificationScale);
        set
        {
            double clamped = CursorMagnifierAnimator.ClampScale(value);
            if (Math.Abs(CursorShakeLocateCoordinator.MagnificationScale - clamped) >= 0.001)
            {
                CursorShakeLocateCoordinator.MagnificationScale = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CursorShakeLocateSummary));
            }
        }
    }

    public string CursorShakeLocateSummary
    {
        get
        {
            if (!CursorShakeLocateCoordinator.IsEnabled)
                return "快晃鼠标原地放大定位指针";

            string sensLabel = CursorShakeLocateCoordinator.Sensitivity switch
            {
                CursorShakeSensitivity.Low => "低灵敏",
                CursorShakeSensitivity.High => "高灵敏",
                _ => "标准"
            };
            return $"运行中 · {sensLabel} · {CursorShakeLocateCoordinator.MagnificationScale:0.#}x 放大";
        }
    }

    private static double SnapCursorShakeScalePreset(double scale)
    {
        if (scale < 3.5) return 3.0;
        if (scale < 4.5) return 4.0;
        return 5.0;
    }

    public bool IsSmartLockEnabled => SmartLockService.IsProtectionActive;

    public bool IsSmartLockGuarding => SmartLockService.ProtectionState == SmartLockProtectionState.Guarding;

    public bool IsSmartLockPaused => SmartLockService.ProtectionState == SmartLockProtectionState.Paused;

    public string SmartLockSummary
    {
        get
        {
            if (SmartLockService.ProtectionState == SmartLockProtectionState.Paused)
            {
                TimeSpan remaining = SmartLockService.PauseRemaining ?? TimeSpan.Zero;
                return $"已暂停 {(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00} · 到期自动恢复";
            }

            if (!string.IsNullOrWhiteSpace(SmartLockService.DegradedReason))
            {
                return "⚠ 保护退化 · 摄像头异常";
            }

            int sec = SmartLockService.IdleThresholdSeconds;
            string idleText = sec >= 60 && sec % 60 == 0 ? $"{sec / 60}分钟" : $"{sec}秒";
            if (SmartLockService.IsOwnerVerificationActive)
            {
                string backoffSuffix = SmartLockService.IsRecheckBackoffActive
                    ? $" · 复检退避{SmartLockService.CurrentEffectiveRecheckIntervalSeconds}s"
                    : string.Empty;
                return SmartLockService.VerifyOnInputAfterIdle
                    ? $"认主守护 · 警戒{SmartLockService.InputAlertIdleSeconds}s / 默认首检{idleText}{backoffSuffix}"
                    : $"认主守护 · 默认首检 {idleText}{backoffSuffix}";
            }
            return $"守护中 · 默认首检 {idleText}";
        }
    }

    public string DesktopLayoutSummary
    {
        get
        {
            if (IsAutoArrangeActive)
                return $"⚠ 自动排列已开启 · {Snapshots.Count} 个快照";

            string snapshotPart = Snapshots.Count > 0
                ? $"{Snapshots.Count} 个快照"
                : "暂无快照";

            if (AutoHideCoordinator.IsEnabled)
            {
                string delayText = AutoHideCoordinator.DelaySeconds >= 60 && AutoHideCoordinator.DelaySeconds % 60 == 0
                    ? $"{AutoHideCoordinator.DelaySeconds / 60}分钟"
                    : $"{AutoHideCoordinator.DelaySeconds}秒";
                return $"{snapshotPart} · 自动隐藏开({delayText})";
            }

            return Snapshots.Count > 0
                ? $"{snapshotPart} · {(AutoSwitchLayoutOnDisplayChange ? "换屏自动恢复" : "手动恢复")}"
                : "布局快照与空闲自动隐藏";
        }
    }

    public string CreditGuardSummary
    {
        get
        {
            var items = RepaymentReminderService.GetItems();
            int activeCount = items.Count(i => i.IsEnabled);
            return activeCount > 0
                ? $"静默守护 · {activeCount} 项备忘"
                : "点击管理信用卡与贷款备忘";
        }
    }

    public bool HasDueTodos => TodoReminderService.GetDueCount() > 0;

    public bool IsExplorerPopupGuardEnabled => ExplorerPopupGuardService.GetRuntimeStatus().IsMonitoringEnabled;

    public string ExplorerPopupGuardSummary
    {
        get
        {
            var status = ExplorerPopupGuardService.GetRuntimeStatus();
            if (!status.IsMonitoringEnabled)
                return "已停用 · 点此开启或手动修复";

            int totalRecovered = status.AutoRecoveredCount + status.ManualRecoveredCount;
            return totalRecovered > 0
                ? $"自动守护中 · 本次已修复 {totalRecovered} 次"
                : "自动守护中 · 静默防点击盲区";
        }
    }

    public string TodoGuardSummary
    {
        get
        {
            int activeCount = TodoReminderService.GetActiveCount();
            int dueCount = TodoReminderService.GetDueCount();

            if (dueCount > 0)
                return $"🔔 {dueCount} 项已到期 · 共 {activeCount} 项";

            if (activeCount > 0)
            {
                DateTime? next = TodoReminderService.GetNextUpcomingRemindAt();
                if (next.HasValue)
                    return $"待办 {activeCount} 项 · 下次 {TodoMemoScheduleEngine.FormatFriendlyDateTime(next.Value, DateTime.Now)}";
                return $"静默收纳 · {activeCount} 项待办";
            }

            return "静默收纳与定时提醒待办";
        }
    }

    public bool IsAutoStartupEnabled
    {
        get => AutoStartupHelper.IsAutoStartupEnabled();
        set
        {
            if (AutoStartupHelper.IsAutoStartupEnabled() != value)
            {
                AutoStartupHelper.SetAutoStartup(value);
                OnPropertyChanged();
                TrayIconService.UpdateMenuStates();
            }
        }
    }

    public string TopologySummary
    {
        get => _topologySummary;
        set => SetProperty(ref _topologySummary, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public string ClampedNotice
    {
        get => _clampedNotice;
        set
        {
            if (SetProperty(ref _clampedNotice, value))
            {
                OnPropertyChanged(nameof(HasClampedNotice));
            }
        }
    }

    public bool HasClampedNotice => !string.IsNullOrEmpty(ClampedNotice);

    private bool _useRealDesktopCapture = true;
    public bool UseRealDesktopCapture
    {
        get => _useRealDesktopCapture;
        set
        {
            if (_useRealDesktopCapture != value)
            {
                _useRealDesktopCapture = value;
                OnPropertyChanged();
                var settings = LayoutStorageService.LoadSettings();
                settings.UseRealDesktopCapture = value;
                LayoutStorageService.SaveSettings(settings);
            }
        }
    }

    private bool _autoMemoryDesktopLayoutEnabled = true;
    public bool AutoMemoryDesktopLayoutEnabled
    {
        get => _autoMemoryDesktopLayoutEnabled;
        set
        {
            if (_autoMemoryDesktopLayoutEnabled != value)
            {
                _autoMemoryDesktopLayoutEnabled = value;
                DesktopLayoutProfileManager.AutoMemoryEnabled = value;
                OnPropertyChanged();
                var settings = LayoutStorageService.LoadSettings();
                settings.AutoMemoryDesktopLayoutEnabled = value;
                LayoutStorageService.SaveSettings(settings);
            }
        }
    }

    private bool _autoSwitchLayoutOnDisplayChange = true;
    public bool AutoSwitchLayoutOnDisplayChange
    {
        get => _autoSwitchLayoutOnDisplayChange;
        set
        {
            if (_autoSwitchLayoutOnDisplayChange != value)
            {
                _autoSwitchLayoutOnDisplayChange = value;
                DesktopLayoutProfileManager.AutoSwitchEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DesktopLayoutSummary));
                var settings = LayoutStorageService.LoadSettings();
                settings.AutoSwitchLayoutOnDisplayChange = value;
                LayoutStorageService.SaveSettings(settings);
            }
        }
    }

    public ICommand SaveLayoutCommand { get; }
    public ICommand RestoreLayoutCommand { get; }
    public ICommand UndoLastRestoreCommand { get; }
    public ICommand PinSnapshotToCurrentTopologyCommand { get; }
    public ICommand DeleteLayoutCommand { get; }
    public ICommand RenameLayoutCommand { get; }
    public ICommand ViewScreenshotCommand { get; }
    public ICommand ViewSpecificScreenshotCommand { get; }
    public ICommand OpenScreenshotFolderCommand { get; }
    public ICommand ViewLogFileCommand { get; }
    public ICommand RefreshStatusCommand { get; }
    public ICommand ToggleDesktopIconsCommand { get; }

    public MainViewModel()
    {
        AppLogger.Info("[Startup] MainViewModel 构造开始");
        var delayList = new List<AutoHideDelayOption>
        {
            new(3, "3 秒"),
            new(5, "5 秒"),
            new(10, "10 秒"),
            new(30, "30 秒"),
            new(60, "1 分钟"),
            new(300, "5 分钟")
        };
        int currentDelay = AutoHideCoordinator.DelaySeconds;
        if (delayList.All(x => x.Seconds != currentDelay))
        {
            string customLabel = currentDelay >= 60 && currentDelay % 60 == 0
                ? $"{currentDelay / 60} 分钟"
                : $"{currentDelay} 秒";
            delayList.Add(new AutoHideDelayOption(currentDelay, customLabel));
            delayList.Sort((a, b) => a.Seconds.CompareTo(b.Seconds));
        }
        AutoHideDelayOptions = delayList;

        SaveLayoutCommand = new RelayCommand(SaveLayout, () => !IsBusy);
        RestoreLayoutCommand = new RelayCommand(RestoreLayout, () => CanRestoreOrDelete);
        UndoLastRestoreCommand = new RelayCommand(UndoLastRestore, () => CanUndoLastRestore);
        PinSnapshotToCurrentTopologyCommand = new RelayCommand(PinSelectedSnapshotToCurrentTopology, () => CanRestoreOrDelete);
        DeleteLayoutCommand = new RelayCommand(DeleteLayout, () => CanRestoreOrDelete);
        RenameLayoutCommand = new RelayCommand(RenameLayout, () => CanRestoreOrDelete);
        ViewScreenshotCommand = new RelayCommand(ViewScreenshot, () => CanRestoreOrDelete);
        ViewSpecificScreenshotCommand = new RelayCommand(param => ViewSpecificScreenshot(param), _ => CanRestoreOrDelete);
        OpenScreenshotFolderCommand = new RelayCommand(OpenScreenshotFolder);
        ViewLogFileCommand = new RelayCommand(ViewLogFile);
        RefreshStatusCommand = new RelayCommand(RefreshStatus, () => !IsBusy);
        ToggleDesktopIconsCommand = new RelayCommand(() =>
        {
            DesktopIconVisibilityService.ToggleDesktopIcons();
        });

        AppLogger.Info("[Startup] MainViewModel.LoadSettings 开始");
        var userSettings = LayoutStorageService.LoadSettings();
        _useRealDesktopCapture = userSettings.UseRealDesktopCapture;
        _autoMemoryDesktopLayoutEnabled = userSettings.AutoMemoryDesktopLayoutEnabled;
        _autoSwitchLayoutOnDisplayChange = userSettings.AutoSwitchLayoutOnDisplayChange;
        AppLogger.Info("[Startup] MainViewModel.LoadSettings 完成");

        AppLogger.Info("[Startup] MainViewModel.LoadSnapshots 开始");
        Snapshots.CollectionChanged += (_, _) => OnPropertyChanged(nameof(DesktopLayoutSummary));
        var savedList = LayoutStorageService.LoadSnapshots();
        AppLogger.Info("[Startup] MainViewModel.LoadSnapshots 完成");
        foreach (var item in savedList)
        {
            Snapshots.Add(item);
        }

        if (Snapshots.Count > 0)
        {
            SelectedSnapshot = Snapshots[0];
        }

        AppLogger.Info("[Startup] MainViewModel.RefreshStatus 开始");
        RefreshStatus();
        AppLogger.Info("[Startup] MainViewModel.RefreshStatus 完成");

        AutoHideCoordinator.StateChanged += () =>
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                OnPropertyChanged(nameof(IsAutoHideEnabled));
                OnPropertyChanged(nameof(AutoHideDelaySeconds));
                OnPropertyChanged(nameof(ShowIconsOnDesktopClick));
                OnPropertyChanged(nameof(AutoHideTriggerMode));
                OnPropertyChanged(nameof(CanConfigureAutoHideTrigger));
                OnPropertyChanged(nameof(AutoHideSummary));
                OnPropertyChanged(nameof(DesktopLayoutSummary));
            });
        };

        CursorShakeLocateCoordinator.StateChanged += () =>
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                OnPropertyChanged(nameof(IsCursorShakeLocateEnabled));
                OnPropertyChanged(nameof(CursorShakeSensitivity));
                OnPropertyChanged(nameof(CursorShakeMaxScale));
                OnPropertyChanged(nameof(CursorShakeLocateSummary));
            });
        };

        SmartLockService.StateChanged += () =>
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                OnPropertyChanged(nameof(IsSmartLockEnabled));
                OnPropertyChanged(nameof(IsSmartLockGuarding));
                OnPropertyChanged(nameof(IsSmartLockPaused));
                OnPropertyChanged(nameof(SmartLockSummary));
            });
        };

        RepaymentReminderService.StateChanged += () =>
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                OnPropertyChanged(nameof(CreditGuardSummary));
                OnPropertyChanged(nameof(IsAutoStartupEnabled));
            });
        };

        TodoReminderService.StateChanged += () =>
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                OnPropertyChanged(nameof(TodoGuardSummary));
                OnPropertyChanged(nameof(HasDueTodos));
            });
        };

        _explorerPopupStatusChangedHandler = () =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                dispatcher.InvokeAsync(RefreshExplorerPopupGuardStatus);
            }
        };
        ExplorerPopupGuardService.StatusChanged += _explorerPopupStatusChangedHandler;

        DesktopIconVisibilityService.VisibilityChanged += (visible) =>
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                AreIconsVisible = visible;
            });
        };

        DesktopLayoutProfileManager.ProfilesChanged += () =>
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                OnPropertyChanged(nameof(CanUndoLastRestore));
                (UndoLastRestoreCommand as RelayCommand)?.RaiseCanExecuteChanged();
                RefreshStatus();
            });
        };

        _statusTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _statusTimer.Tick += (_, _) =>
        {
            var app = System.Windows.Application.Current;
            if (app?.MainWindow?.IsVisible == true ||
                app?.Windows.OfType<DesktopLayoutConfigWindow>().Any(w => w.IsVisible) == true)
            {
                RefreshStatus();
            }
        };
        _statusTimer.Start();
        AppLogger.Info("[Startup] MainViewModel 构造完成");
    }

    public void SyncExternalStates()
    {
        OnPropertyChanged(nameof(IsAutoStartupEnabled));
        OnPropertyChanged(nameof(IsAutoHideEnabled));
        OnPropertyChanged(nameof(AutoHideDelaySeconds));
        OnPropertyChanged(nameof(ShowIconsOnDesktopClick));
        OnPropertyChanged(nameof(AutoHideTriggerMode));
        OnPropertyChanged(nameof(CanConfigureAutoHideTrigger));
        OnPropertyChanged(nameof(AutoHideSummary));
        OnPropertyChanged(nameof(IsCursorShakeLocateEnabled));
        OnPropertyChanged(nameof(CursorShakeSensitivity));
        OnPropertyChanged(nameof(CursorShakeMaxScale));
        OnPropertyChanged(nameof(CursorShakeLocateSummary));
        OnPropertyChanged(nameof(IsSmartLockEnabled));
        OnPropertyChanged(nameof(IsSmartLockGuarding));
        OnPropertyChanged(nameof(IsSmartLockPaused));
        OnPropertyChanged(nameof(SmartLockSummary));
        OnPropertyChanged(nameof(DesktopLayoutSummary));
        OnPropertyChanged(nameof(CreditGuardSummary));
        OnPropertyChanged(nameof(TodoGuardSummary));
        OnPropertyChanged(nameof(HasDueTodos));
        RefreshExplorerPopupGuardStatus();
        OnPropertyChanged(nameof(CanUndoLastRestore));
        (UndoLastRestoreCommand as RelayCommand)?.RaiseCanExecuteChanged();
        RefreshStatus();
    }

    public void RefreshExplorerPopupGuardStatus()
    {
        OnPropertyChanged(nameof(IsExplorerPopupGuardEnabled));
        OnPropertyChanged(nameof(ExplorerPopupGuardSummary));
    }

    public void DetachExternalEvents()
    {
        ExplorerPopupGuardService.StatusChanged -= _explorerPopupStatusChangedHandler;
    }

    public void RefreshStatus()
    {
        Task.Run(() =>
        {
            try
            {
                bool autoArrange = DesktopShellCsWin32Service.IsAutoArrangeEnabled();
                bool iconsVisible = DesktopIconVisibilityService.AreDesktopIconsVisible();
                var topo = TopologyService.GetCurrentTopology();
                string summary = $"当前屏幕: {topo.Summary}";

                // 轻量读取实时桌面图标坐标与 IconSize（不解析 .lnk，零磁盘 I/O）
                var (liveIcons, liveIconSize) = DesktopShellCsWin32Service.CaptureLivePositionsLightweight();
                Guid? pinnedId = DesktopLayoutProfileManager.GetPinnedSnapshotIdForTopology(topo);

                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    IsAutoArrangeActive = autoArrange;
                    AreIconsVisible = iconsVisible;
                    TopologySummary = summary;

                    // 严格比对：只有【同拓扑 + 同图标个数 + 同 IconSize + 全部坐标吻合】且最新的那 1 条才标「✓ 当前」
                    Guid? currentActiveMatchId = null;
                    foreach (var snap in Snapshots)
                    {
                        if (currentActiveMatchId == null &&
                            IsSnapshotMatchingCurrentDesktop(snap, topo, liveIcons, liveIconSize))
                        {
                            currentActiveMatchId = snap.Id;
                        }
                    }

                    foreach (var snap in Snapshots)
                    {
                        snap.IsCurrentDesktopLayout = currentActiveMatchId.HasValue && snap.Id == currentActiveMatchId.Value;
                        snap.IsPinnedForCurrentTopology = pinnedId.HasValue && snap.Id == pinnedId.Value;
                    }
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("定时刷新自动排列或屏幕拓扑状态异常", ex);
            }
        });
    }

    private static bool IsSnapshotMatchingCurrentDesktop(
        LayoutSnapshotModel snap,
        DisplayTopologyModel currentTopo,
        IReadOnlyList<(string ParsingName, string DisplayName, int X, int Y)> liveIcons,
        int liveIconSize)
    {
        if (!snap.Topology.MatchesSameLayoutGeometry(currentTopo))
            return false;

        if (liveIcons.Count == 0 || snap.Icons.Count != liveIcons.Count)
            return false;

        if (snap.IconSize > 0 && liveIconSize > 0 && snap.IconSize != liveIconSize)
            return false;

        var liveByParsing = new Dictionary<string, (int X, int Y)>(liveIcons.Count, StringComparer.OrdinalIgnoreCase);
        var liveByDisplay = new Dictionary<string, (int X, int Y)>(StringComparer.OrdinalIgnoreCase);
        foreach (var live in liveIcons)
        {
            if (!string.IsNullOrEmpty(live.ParsingName) && !liveByParsing.ContainsKey(live.ParsingName))
                liveByParsing[live.ParsingName] = (live.X, live.Y);
            if (!string.IsNullOrEmpty(live.DisplayName) && !liveByDisplay.ContainsKey(live.DisplayName))
                liveByDisplay[live.DisplayName] = (live.X, live.Y);
        }

        const int tolerancePx = 6;
        foreach (var saved in snap.Icons)
        {
            (int X, int Y) actual;
            if (!string.IsNullOrEmpty(saved.ParsingName) && liveByParsing.TryGetValue(saved.ParsingName, out actual))
            {
                if (Math.Abs(actual.X - saved.X) > tolerancePx || Math.Abs(actual.Y - saved.Y) > tolerancePx)
                    return false;
            }
            else if (!string.IsNullOrEmpty(saved.DisplayName) && liveByDisplay.TryGetValue(saved.DisplayName, out actual))
            {
                if (Math.Abs(actual.X - saved.X) > tolerancePx || Math.Abs(actual.Y - saved.Y) > tolerancePx)
                    return false;
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private async void SaveLayout()
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusMessage = "正在读取桌面图标、图标尺寸并生成原生快照...";
        AutoHideCoordinator.Pause("保存快照");

        try
        {
            await Task.Run(() =>
            {
                var topo = TopologyService.GetCurrentTopology();
                bool wasHidden = DesktopIconVisibilityService.EnsureIconsVisibleForCapture();

                try
                {
                    var (icons, viewMode, iconSize, spX, spY, folderFlags) = DesktopShellCsWin32Service.CaptureDesktopIconsFull();

                    if (icons.Count == 0)
                    {
                        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                        {
                            StatusMessage = "保存失败：未能抓取到桌面图标，请确认桌面是否正常显示。";
                        });
                        AppLogger.Warn("抓取桌面图标返回空列表。");
                        return;
                    }

                    string defaultName = $"{DateTime.Now:yyyy-MM-dd HH:mm} ({topo.Summary})";
                    var snapshotId = Guid.NewGuid();

                    var engine = UseRealDesktopCapture ? DesktopCaptureEngine.RealHardwareDwm : DesktopCaptureEngine.SyntheticHologram;
                    var (panoramicPath, monitorPaths) = ScreenCaptureService.CaptureDesktopMonitors(snapshotId, topo, icons, engine);

                    var snapshot = new LayoutSnapshotModel
                    {
                        Id = snapshotId,
                        Name = defaultName,
                        CreatedAt = DateTimeOffset.Now,
                        Topology = topo,
                        ViewMode = viewMode,
                        IconSize = iconSize,
                        FolderFlags = folderFlags,
                        GridSpacingX = spX,
                        GridSpacingY = spY,
                        Icons = icons,
                        ScreenshotPath = panoramicPath,
                        MonitorScreenshots = monitorPaths
                    };

                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        foreach (var old in Snapshots) old.IsCurrentDesktopLayout = false;
                        snapshot.IsCurrentDesktopLayout = true;
                        Snapshots.Insert(0, snapshot);
                        SelectedSnapshot = snapshot;
                        LayoutStorageService.SaveSnapshots(Snapshots.ToList());
                        string sizeNote = iconSize > 0 ? $"，图标尺寸 {iconSize}px" : string.Empty;
                        string hiddenNote = wasHidden ? "（已自动临时恢复图标显示后截图）" : string.Empty;
                        StatusMessage = $"成功保存布局快照「{snapshot.Name}」，包含 {icons.Count} 个图标{sizeNote}。{hiddenNote}";
                        ClampedNotice = string.Empty;
                    });
                }
                finally
                {
                    DesktopIconVisibilityService.RestoreHiddenStateAfterCapture(wasHidden);
                }
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("保存桌面图标布局发生异常", ex);
            StatusMessage = $"保存出错: {ex.Message}";
        }
        finally
        {
            AutoHideCoordinator.Resume();
            IsBusy = false;
        }
    }

    private async void RestoreLayout()
    {
        if (SelectedSnapshot == null || IsBusy) return;
        await ExecuteRestoreCoreAsync(SelectedSnapshot, savePreRestoreUndoBackup: true);
    }

    private async void UndoLastRestore()
    {
        if (IsBusy) return;
        var undoSnapshot = DesktopLayoutProfileManager.PopLastUndoBackup();
        if (undoSnapshot == null)
        {
            StatusMessage = "当前没有可撤销的恢复前现场备份。";
            return;
        }

        await ExecuteRestoreCoreAsync(undoSnapshot, savePreRestoreUndoBackup: false);
    }

    private async Task ExecuteRestoreCoreAsync(LayoutSnapshotModel targetSnapshot, bool savePreRestoreUndoBackup)
    {
        IsBusy = true;
        StatusMessage = $"正在原样恢复「{targetSnapshot.Name}」...";
        AutoHideCoordinator.Pause("恢复布局");

        try
        {
            await Task.Run(() =>
            {
                DesktopIconVisibilityService.EnsureIconsVisibleForCapture();

                var currentTopo = TopologyService.GetCurrentTopology();

                if (savePreRestoreUndoBackup)
                {
                    try
                    {
                        var (curIcons, curMode, curIconSize, curSpX, curSpY, curFlags) = DesktopShellCsWin32Service.CaptureDesktopIconsFull();
                        if (curIcons.Count > 0)
                        {
                            var undoBackup = new LayoutSnapshotModel
                            {
                                Id = Guid.NewGuid(),
                                Name = $"[撤销备份] 恢复前 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})",
                                CreatedAt = DateTimeOffset.Now,
                                Topology = currentTopo,
                                ViewMode = curMode,
                                IconSize = curIconSize,
                                FolderFlags = curFlags,
                                GridSpacingX = curSpX,
                                GridSpacingY = curSpY,
                                Icons = curIcons
                            };
                            DesktopLayoutProfileManager.PushPreRestoreUndoBackup(undoBackup);
                            AppLogger.Info($"[Restore] 已保存恢复前现场至独立撤销栈 (图标数={curIcons.Count}, IconSize={curIconSize})");
                        }
                    }
                    catch (Exception exBackup)
                    {
                        AppLogger.Warn("创建恢复前撤销备份失败 (不中断主恢复流程)", exBackup);
                    }
                }

                var (restoredCount, clampedCount, message) = DesktopShellCsWin32Service.RestoreDesktopIcons(targetSnapshot, currentTopo);
                DesktopLayoutProfileManager.NotifyManualRestoreCompleted();

                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    StatusMessage = message;
                    ClampedNotice = clampedCount > 0
                        ? $"[跨拓扑/防越界自适应生效: {clampedCount} 个图标已按当前屏幕网格自动映射，如有需要可点击「↩ 撤销」]"
                        : string.Empty;
                    OnPropertyChanged(nameof(CanUndoLastRestore));
                    (UndoLastRestoreCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    RefreshStatus();
                });
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("恢复桌面图标布局发生异常", ex);
            StatusMessage = $"恢复异常: {ex.Message}";
        }
        finally
        {
            AutoHideCoordinator.Resume();
            IsBusy = false;
        }
    }

    private void PinSelectedSnapshotToCurrentTopology()
    {
        if (SelectedSnapshot == null) return;
        var topo = TopologyService.GetCurrentTopology();
        DesktopLayoutProfileManager.PinSnapshotToCurrentTopology(SelectedSnapshot.Id, topo);
        StatusMessage = $"已将「{SelectedSnapshot.Name}」设为当前显示环境（{topo.Summary}）的默认自动恢复布局。";
        RefreshStatus();
    }

    private void DeleteLayout()
    {
        if (SelectedSnapshot == null) return;

        try
        {
            var snapshotToDelete = SelectedSnapshot;
            bool confirmed = ModernMessageBox.ConfirmDelete(
                $"确定要删除快照「{snapshotToDelete.Name}」吗？\n删除后将无法恢复该快照备份。",
                "确认删除快照");

            if (confirmed)
            {
                Snapshots.Remove(snapshotToDelete);
                SelectedSnapshot = Snapshots.FirstOrDefault();
                LayoutStorageService.SaveSnapshots(Snapshots.ToList());
                ScreenCaptureService.DeleteSnapshotScreenshots(snapshotToDelete);
                StatusMessage = $"已删除快照「{snapshotToDelete.Name}」。";
                AppLogger.Info($"用户删除了快照「{snapshotToDelete.Name}」。");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("删除快照失败", ex);
            StatusMessage = $"删除失败: {ex.Message}";
        }
    }

    private void RenameLayout()
    {
        if (SelectedSnapshot == null) return;

        try
        {
            var activeOwner = System.Windows.Application.Current?.Windows
                .OfType<System.Windows.Window>()
                .FirstOrDefault(w => w.IsActive && w.IsVisible);
            var inputDialog = new Views.RenameDialog(SelectedSnapshot.Name, activeOwner);
            if (inputDialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(inputDialog.NewName))
            {
                string oldName = SelectedSnapshot.Name;
                SelectedSnapshot.Name = inputDialog.NewName.Trim();
                int idx = Snapshots.IndexOf(SelectedSnapshot);
                if (idx >= 0)
                {
                    var temp = SelectedSnapshot;
                    Snapshots.RemoveAt(idx);
                    Snapshots.Insert(idx, temp);
                    SelectedSnapshot = temp;
                }
                LayoutStorageService.SaveSnapshots(Snapshots.ToList());
                StatusMessage = $"已重命名为「{SelectedSnapshot.Name}」。";
                AppLogger.Info($"快照重命名:「{oldName}」->「{SelectedSnapshot.Name}」。");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("重命名快照失败", ex);
            StatusMessage = $"重命名失败: {ex.Message}";
        }
    }

    private void ViewScreenshot() => ViewSpecificScreenshot(null);

    private void ViewSpecificScreenshot(object? param)
    {
        if (SelectedSnapshot == null) return;

        string? targetPath = null;
        string tag = param as string ?? string.Empty;

        if (!string.IsNullOrEmpty(tag))
        {
            foreach (var kv in SelectedSnapshot.MonitorScreenshots)
            {
                if (kv.Key.Contains(tag, StringComparison.OrdinalIgnoreCase) ||
                    kv.Value.Contains(tag, StringComparison.OrdinalIgnoreCase))
                {
                    string full = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, kv.Value);
                    if (System.IO.File.Exists(full))
                    {
                        targetPath = full;
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(targetPath))
            targetPath = SelectedSnapshot.FullScreenshotPath;

        if (string.IsNullOrEmpty(targetPath) || !System.IO.File.Exists(targetPath))
            targetPath = SelectedSnapshot.GetAllExistingScreenshotFullPaths().FirstOrDefault();

        if (!string.IsNullOrEmpty(targetPath) && System.IO.File.Exists(targetPath))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(targetPath)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"打开桌面截图失败: {targetPath}", ex);
                ModernMessageBox.ShowWarning($"无法打开截图文件: {ex.Message}", "查看截图");
            }
        }
        else
        {
            ModernMessageBox.ShowInfo("该快照尚未包含截图文件（可能是旧版本生成的快照）。\n重新点击【保存当前布局】即可生成带独立分屏及无遮挡纯净截图的新快照。", "查看截图");
        }
    }

    private void OpenScreenshotFolder()
    {
        try
        {
            string dir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "screenshots");
            if (!System.IO.Directory.Exists(dir))
                System.IO.Directory.CreateDirectory(dir);

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("打开截图目录失败", ex);
        }
    }

    private void ViewLogFile()
    {
        try
        {
            string path = AppLogger.LogFilePath;
            if (System.IO.File.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                {
                    UseShellExecute = true
                });
            }
            else
            {
                ModernMessageBox.ShowInfo($"运行日志文件尚未生成:\n{path}", "查看运行日志");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("打开运行日志文件失败", ex);
            ModernMessageBox.ShowWarning($"打开运行日志失败: {ex.Message}", "查看运行日志");
        }
    }
}