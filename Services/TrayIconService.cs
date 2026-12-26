using System.Drawing;
using System.IO;
using System.Runtime.Versioning;
using System.Windows.Forms;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

[SupportedOSPlatform("windows6.0.6000")]
public static class TrayIconService
{
    private static NotifyIcon? _notifyIcon;
    private static ContextMenuStrip? _contextMenu;
    private static ToolStripMenuItem? _autoHideItem;
    private static ToolStripMenuItem? _smartLockConfigItem;
    private static ToolStripMenuItem? _smartLockItem;
    private static ToolStripMenuItem? _smartLockPauseMenu;
    private static ToolStripMenuItem? _smartLockResumeItem;
    private static ToolStripMenuItem? _desktopClickItem;
    private static ToolStripMenuItem? _triggerMenu;
    private static ToolStripMenuItem? _delayMenu;
    private static ToolStripMenuItem? _cursorShakeItem;
    private static ToolStripMenuItem? _autoStartupItem;
    private static ToolStripMenuItem? _wakeSnoozedItem;
    private static ToolStripMenuItem? _todoQuickAddItem;
    private static ToolStripMenuItem? _todoManageItem;
    private static ToolStripMenuItem? _todoPeekItem;
    private static System.Windows.Window? _mainWindow;
    private static bool _balloonOpensIntruderTab;

    public static void Initialize(System.Windows.Window mainWindow)
    {
        _mainWindow = mainWindow;

        _contextMenu = new ContextMenuStrip
        {
            Font = new Font("Microsoft YaHei UI", 9f),
            ShowItemToolTips = true
        };

        var showMainItem = new ToolStripMenuItem("🪟 显示主界面", null, (_, _) => ShowMainWindow())
        {
            Name = ModernTrayMenuRenderer.PrimaryItemName,
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold)
        };
        _contextMenu.Items.Add(showMainItem);

        _todoQuickAddItem = new ToolStripMenuItem("⚡ 快速记一笔...", null, (_, _) =>
        {
            TodoReminderService.OpenQuickAddWindow();
        });
        _contextMenu.Items.Add(_todoQuickAddItem);

        _todoManageItem = new ToolStripMenuItem("📝 随手备忘守护...", null, (_, _) =>
        {
            TodoReminderService.OpenConfigWindow();
        });
        _contextMenu.Items.Add(_todoManageItem);

        _todoPeekItem = new ToolStripMenuItem("📌 唤出待办备忘浮窗", null, (_, _) =>
        {
            TodoReminderService.ShowManualPeekWidget();
        })
        {
            Visible = false
        };
        _contextMenu.Items.Add(_todoPeekItem);

        _smartLockConfigItem = new ToolStripMenuItem("🔒 智能离席锁屏配置...", null, (_, _) =>
        {
            bool hasUnread = IntruderEvidenceService.GetUnreadCount() > 0;
            SmartLockService.OpenConfigWindow(openIntruderTab: hasUnread);
        });
        _contextMenu.Items.Add(_smartLockConfigItem);
        _smartLockItem = new ToolStripMenuItem("🛡 离席自动锁屏：守护中")
        {
            Name = ModernTrayMenuRenderer.StatusGuardingItemName,
            Enabled = false
        };
        _contextMenu.Items.Add(_smartLockItem);

        _smartLockPauseMenu = new ToolStripMenuItem("⏸ 暂停离席锁屏");
        (int Minutes, string Label)[] pauseOptions =
        [
            (5, "5 分钟"),
            (15, "15 分钟"),
            (30, "30 分钟"),
            (60, "1 小时"),
            (120, "2 小时")
        ];
        foreach (var (minutes, label) in pauseOptions)
        {
            int currentMinutes = minutes;
            _smartLockPauseMenu.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) =>
            {
                SmartLockService.PauseProtection(TimeSpan.FromMinutes(currentMinutes));
                UpdateMenuStates();
            }));
        }
        _smartLockPauseMenu.DropDownItems.Add(new ToolStripMenuItem("自定义...", null, (_, _) =>
        {
            TimeSpan? duration = Views.SmartLockPauseDialog.Prompt(_mainWindow);
            if (duration.HasValue)
            {
                SmartLockService.PauseProtection(duration.Value);
            }
            UpdateMenuStates();
        }));
        _contextMenu.Items.Add(_smartLockPauseMenu);

        _smartLockResumeItem = new ToolStripMenuItem("↻ 立即恢复守护", null, (_, _) =>
        {
            SmartLockService.ResumeProtection();
            UpdateMenuStates();
        })
        {
            Visible = false,
            Enabled = false
        };
        _contextMenu.Items.Add(_smartLockResumeItem);
        _contextMenu.Opening += (_, _) => UpdateMenuStates();

        _contextMenu.Items.Add(new ToolStripMenuItem("✨ 信用满分守护...", null, (_, _) =>
        {
            RepaymentReminderService.OpenConfigWindow();
        }));
        _wakeSnoozedItem = new ToolStripMenuItem("☕ 唤起延后中的信用备忘", null, (_, _) =>
        {
            RepaymentReminderService.WakeSnoozedItems();
        })
        {
            Visible = false
        };
        _contextMenu.Items.Add(_wakeSnoozedItem);

        _contextMenu.Items.Add(new ToolStripSeparator());

        _autoHideItem = new ToolStripMenuItem("⏱ 启用自动隐藏图标", null, (_, _) =>
        {
            AutoHideCoordinator.IsEnabled = !AutoHideCoordinator.IsEnabled;
            UpdateMenuStates();
        });
        _contextMenu.Items.Add(_autoHideItem);

        _delayMenu = new ToolStripMenuItem("⏳ 隐藏等待时间");
        int[] delayOptions = [3, 5, 10, 30, 60, 300];
        foreach (int sec in delayOptions)
        {
            string label = sec >= 60 ? $"{sec / 60} 分钟" : $"{sec} 秒";
            int currentSec = sec;
            var subItem = new ToolStripMenuItem(label, null, (_, _) =>
            {
                AutoHideCoordinator.DelaySeconds = currentSec;
                UpdateMenuStates();
            })
            {
                Tag = currentSec
            };
            _delayMenu.DropDownItems.Add(subItem);
        }
        _contextMenu.Items.Add(_delayMenu);

        _desktopClickItem = new ToolStripMenuItem("🖱 点击桌面恢复显示", null, (_, _) =>
        {
            AutoHideCoordinator.ShowOnDesktopClick = !AutoHideCoordinator.ShowOnDesktopClick;
            UpdateMenuStates();
        });
        _contextMenu.Items.Add(_desktopClickItem);

        _triggerMenu = new ToolStripMenuItem("🎯 唤醒触发手势");

        var doubleClickItem = new ToolStripMenuItem("鼠标左键双击 (推荐防误触)", null, (_, _) =>
        {
            AutoHideCoordinator.TriggerMode = DesktopTriggerMode.LeftDoubleClick;
            UpdateMenuStates();
        })
        { Tag = DesktopTriggerMode.LeftDoubleClick };
        _triggerMenu.DropDownItems.Add(doubleClickItem);

        var singleClickItem = new ToolStripMenuItem("鼠标左键单击 (原版行为)", null, (_, _) =>
        {
            AutoHideCoordinator.TriggerMode = DesktopTriggerMode.LeftSingleClick;
            UpdateMenuStates();
        })
        { Tag = DesktopTriggerMode.LeftSingleClick };
        _triggerMenu.DropDownItems.Add(singleClickItem);

        var anyClickItem = new ToolStripMenuItem("任意按键单击 (左/中/右键)", null, (_, _) =>
        {
            AutoHideCoordinator.TriggerMode = DesktopTriggerMode.AnyClick;
            UpdateMenuStates();
        })
        { Tag = DesktopTriggerMode.AnyClick };
        _triggerMenu.DropDownItems.Add(anyClickItem);

        _contextMenu.Items.Add(_triggerMenu);

        _cursorShakeItem = new ToolStripMenuItem("🖱 晃动放大鼠标定位", null, (_, _) =>
        {
            CursorShakeLocateCoordinator.IsEnabled = !CursorShakeLocateCoordinator.IsEnabled;
            UpdateMenuStates();
        });
        _contextMenu.Items.Add(_cursorShakeItem);

        _contextMenu.Items.Add(new ToolStripSeparator());

        _contextMenu.Items.Add(new ToolStripMenuItem("👁 立即显示桌面图标", null, (_, _) =>
        {
            DesktopIconVisibilityService.ShowDesktopIcons();
        }));
        _contextMenu.Items.Add(new ToolStripMenuItem("🙈 立即隐藏桌面图标", null, (_, _) =>
        {
            DesktopIconVisibilityService.HideDesktopIcons();
        }));

        _contextMenu.Items.Add(new ToolStripSeparator());

        _autoStartupItem = new ToolStripMenuItem("🚀 开机自动启动", null, (_, _) =>
        {
            bool current = AutoStartupHelper.IsAutoStartupEnabled();
            AutoStartupHelper.SetAutoStartup(!current);
            UpdateMenuStates();
        });
        _contextMenu.Items.Add(_autoStartupItem);

        _contextMenu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("❌ 退出守护程序", null, (_, _) =>
        {
            if (SmartLockService.IsOwnerVerificationPending)
            {
                SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止通过托盘菜单直接退出守护程序");
                SmartLockService.TriggerImmediateVerificationIfAlertArmed();
                return;
            }
            ExitApplication();
        })
        {
            Name = ModernTrayMenuRenderer.DangerItemName
        };
        _contextMenu.Items.Add(exitItem);

        new ModernTrayMenuRenderer().AttachToMenu(_contextMenu);

        Icon appIcon = ExtractApplicationIcon();

        AppLogger.Info("[Startup] NotifyIcon 构造开始");
        _notifyIcon = new NotifyIcon
        {
            Icon = appIcon,
            Text = "Windows 桌面图标守护程序",
            ContextMenuStrip = _contextMenu
        };
        AppLogger.Info("[Startup] NotifyIcon.Visible=true 开始");
        _notifyIcon.Visible = true;
        AppLogger.Info("[Startup] NotifyIcon.Visible=true 完成");

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ShowMainWindow();
            }
        };
        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();
        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            if (_balloonOpensIntruderTab)
            {
                _balloonOpensIntruderTab = false;
                SmartLockService.OpenConfigWindow(openIntruderTab: true);
            }
        };

        AutoHideCoordinator.StateChanged += UpdateMenuStates;
        CursorShakeLocateCoordinator.StateChanged += UpdateMenuStates;
        SmartLockService.StateChanged += UpdateMenuStates;
        SmartLockService.StatusTicked += UpdateMenuStates;
        SmartLockService.UnreadIntruderDetectedOnUnlock += OnUnreadIntruderDetectedOnUnlock;
        IntruderEvidenceService.EvidenceChanged += OnIntruderEvidenceChanged;
        RepaymentReminderService.StateChanged += UpdateMenuStates;
        TodoReminderService.StateChanged += UpdateMenuStates;
        AppLogger.Info("[Startup] 首次 UpdateMenuStates 开始");
        UpdateMenuStates();
        AppLogger.Info("[Startup] 首次 UpdateMenuStates 完成");

        AppLogger.Info("[Tray] 系统托盘图标服务初始化完成");
    }

    private static void OnUnreadIntruderDetectedOnUnlock(int unreadCount)
    {
        if (unreadCount <= 0 || _notifyIcon == null) return;

        void ShowTip()
        {
            try
            {
                if (_notifyIcon == null) return;
                _balloonOpensIntruderTab = true;
                _notifyIcon.ShowBalloonTip(
                    8000,
                    "🛡️ 智能离席守护 · 入侵拦截提醒",
                    $"您离席期间拦截了 {unreadCount} 次非主人操作，点击查看抓拍留证",
                    ToolTipIcon.Warning);
                UpdateMenuStates();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[Tray] 弹出入侵拦截托盘提醒失败", ex);
            }
        }

        if (_mainWindow != null && !_mainWindow.Dispatcher.CheckAccess())
        {
            _mainWindow.Dispatcher.InvokeAsync(ShowTip);
        }
        else
        {
            ShowTip();
        }
    }

    private static void OnIntruderEvidenceChanged()
    {
        if (_mainWindow != null && !_mainWindow.Dispatcher.CheckAccess())
        {
            _mainWindow.Dispatcher.InvokeAsync(UpdateMenuStates);
        }
        else
        {
            UpdateMenuStates();
        }
    }

    public static void UpdateMenuStates()
    {
        if (_mainWindow != null && !_mainWindow.Dispatcher.CheckAccess())
        {
            if (!_mainWindow.Dispatcher.HasShutdownStarted && !_mainWindow.Dispatcher.HasShutdownFinished)
            {
                _mainWindow.Dispatcher.InvokeAsync(UpdateMenuStates);
            }
            return;
        }

        if (_notifyIcon == null) return;

        if (_autoHideItem != null)
            _autoHideItem.Checked = AutoHideCoordinator.IsEnabled;

        if (_cursorShakeItem != null)
            _cursorShakeItem.Checked = CursorShakeLocateCoordinator.IsEnabled;

        bool isSmartLockPaused = SmartLockService.ProtectionState == SmartLockProtectionState.Paused;
        string? smartLockDegradedReason = SmartLockService.DegradedReason;
        bool isSmartLockDegraded = !isSmartLockPaused && !string.IsNullOrWhiteSpace(smartLockDegradedReason);
        TimeSpan pauseRemaining = SmartLockService.PauseRemaining ?? TimeSpan.Zero;
        string pauseRemainingText = $"{(int)pauseRemaining.TotalHours:00}:{pauseRemaining.Minutes:00}:{pauseRemaining.Seconds:00}";
        DateTime pauseResumeAt = SmartLockService.PauseUntilUtc?.ToLocalTime() ?? DateTime.Now.Add(pauseRemaining);
        string pauseResumeAtLocal = pauseResumeAt.ToString("yyyy-MM-dd HH:mm:ss");

        if (_smartLockItem != null)
        {
            _smartLockItem.Name = isSmartLockPaused || isSmartLockDegraded
                ? ModernTrayMenuRenderer.StatusPausedItemName
                : ModernTrayMenuRenderer.StatusGuardingItemName;
            _smartLockItem.Text = isSmartLockPaused
                ? $"🛡 离席自动锁屏：已暂停（剩余 {pauseRemainingText} · {pauseResumeAtLocal} 恢复）"
                : (isSmartLockDegraded
                    ? "⚠ 离席自动锁屏：保护退化（摄像头异常，下次成功恢复）"
                    : "🛡 离席自动锁屏：守护中");
            _smartLockItem.ToolTipText = isSmartLockDegraded
                ? (smartLockDegradedReason ?? string.Empty)
                : string.Empty;
        }

        if (_smartLockPauseMenu != null)
        {
            _smartLockPauseMenu.Text = isSmartLockPaused
                ? "⏸ 重新设置暂停时长"
                : "⏸ 暂停离席锁屏";
        }

        if (_smartLockResumeItem != null)
        {
            _smartLockResumeItem.Visible = isSmartLockPaused;
            _smartLockResumeItem.Enabled = isSmartLockPaused;
        }

        if (_smartLockConfigItem != null)
        {
            int unreadIntruder = IntruderEvidenceService.GetUnreadCount();
            _smartLockConfigItem.Text = unreadIntruder > 0
                ? $"🔒 智能离席锁屏配置 (🚨 {unreadIntruder} 条新入侵留证)"
                : "🔒 智能离席锁屏配置...";
        }

        if (_desktopClickItem != null)
            _desktopClickItem.Checked = AutoHideCoordinator.ShowOnDesktopClick;

        if (_triggerMenu != null)
        {
            _triggerMenu.Enabled = AutoHideCoordinator.ShowOnDesktopClick;
            foreach (ToolStripItem item in _triggerMenu.DropDownItems)
            {
                if (item is ToolStripMenuItem mi && mi.Tag is DesktopTriggerMode mode)
                {
                    mi.Checked = (mode == AutoHideCoordinator.TriggerMode);
                }
            }
        }

        if (_delayMenu != null)
        {
            foreach (ToolStripItem item in _delayMenu.DropDownItems)
            {
                if (item is ToolStripMenuItem mi && mi.Tag is int sec)
                {
                    mi.Checked = (sec == AutoHideCoordinator.DelaySeconds);
                }
            }
        }

        if (_autoStartupItem != null)
            _autoStartupItem.Checked = AutoStartupHelper.IsAutoStartupEnabled();

        if (_wakeSnoozedItem != null)
        {
            int snoozedCount = RepaymentReminderService.GetSnoozedCount();
            _wakeSnoozedItem.Visible = snoozedCount > 0;
            _wakeSnoozedItem.Text = $"☕ 唤起延后中的信用备忘 ({snoozedCount})";
        }

        if (_todoQuickAddItem != null)
        {
            var (hotkeyEnabled, _, _, hotkeyDisplay) = TodoReminderService.GetHotkeySettings();
            _todoQuickAddItem.Text = hotkeyEnabled && GlobalHotkeyService.IsRegistered
                ? $"⚡ 快速记一笔... ({hotkeyDisplay})"
                : "⚡ 快速记一笔...";
        }

        int activeTodoCount = TodoReminderService.GetActiveCount();
        int dueTodoCount = TodoReminderService.GetDueCount();

        if (_todoManageItem != null)
        {
            _todoManageItem.Text = dueTodoCount > 0
                ? $"📝 随手备忘守护 (🔔 {dueTodoCount} 到期 / 共 {activeTodoCount})..."
                : (activeTodoCount > 0
                    ? $"📝 随手备忘守护 ({activeTodoCount})..."
                    : "📝 随手备忘守护...");
        }

        if (_todoPeekItem != null)
        {
            _todoPeekItem.Visible = activeTodoCount > 0;
            _todoPeekItem.Text = $"📌 唤出待办备忘浮窗 ({activeTodoCount})";
        }

        if (_notifyIcon != null)
        {
            string delayText = AutoHideCoordinator.DelaySeconds >= 60
                ? $"{AutoHideCoordinator.DelaySeconds / 60}分钟"
                : $"{AutoHideCoordinator.DelaySeconds}秒";

            string triggerDesc = AutoHideCoordinator.TriggerMode switch
            {
                DesktopTriggerMode.LeftDoubleClick => "左双击",
                DesktopTriggerMode.LeftSingleClick => "左单击",
                _ => "任意点击"
            };

            string hideDesc = AutoHideCoordinator.IsEnabled
                ? $"自动隐藏: 开({delayText},{triggerDesc})"
                : "自动隐藏: 关";

            string lockDesc = isSmartLockPaused
                ? $"离席暂停 {pauseRemainingText}"
                : (isSmartLockDegraded
                    ? "离席锁屏: 保护退化"
                    : (SmartLockService.IsOwnerVerificationActive
                        ? $"认主锁屏: 开({SmartLockService.InputAlertIdleSeconds}s/{SmartLockService.IdleThresholdSeconds}s)"
                        : $"离席锁屏: 开({SmartLockService.IdleThresholdSeconds}s)"));

            string tooltip = isSmartLockPaused
                ? $"桌面图标守护程序\n{hideDesc}\n{lockDesc}\n恢复 {pauseResumeAt:MM-dd HH:mm}"
                : $"桌面图标守护程序\n{hideDesc}\n{lockDesc}";
            _notifyIcon.Text = tooltip.Length <= 63 ? tooltip : tooltip[..63];
        }
    }

    public static void ShowMainWindow()
    {
        if (_mainWindow != null)
        {
            _mainWindow.Dispatcher.InvokeAsync(() =>
            {
                if (_mainWindow.WindowState == System.Windows.WindowState.Minimized)
                    _mainWindow.WindowState = System.Windows.WindowState.Normal;

                _mainWindow.Show();
                _mainWindow.Activate();
                _mainWindow.Topmost = true;
                _mainWindow.Topmost = false;
                _mainWindow.Focus();
            });
        }
    }

    public static void ExitApplication()
    {
        AppLogger.Info("[Tray] 用户通过托盘右键菜单选择退出程序");
        AutoHideCoordinator.StateChanged -= UpdateMenuStates;
        CursorShakeLocateCoordinator.StateChanged -= UpdateMenuStates;
        SmartLockService.StateChanged -= UpdateMenuStates;
        SmartLockService.StatusTicked -= UpdateMenuStates;
        SmartLockService.UnreadIntruderDetectedOnUnlock -= OnUnreadIntruderDetectedOnUnlock;
        IntruderEvidenceService.EvidenceChanged -= OnIntruderEvidenceChanged;
        RepaymentReminderService.StateChanged -= UpdateMenuStates;
        TodoReminderService.StateChanged -= UpdateMenuStates;

        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        if (_contextMenu != null)
        {
            _contextMenu.Dispose();
            _contextMenu = null;
        }

        DesktopInteractionHook.Stop();
        CursorShakeLocateCoordinator.Shutdown();
        ExplorerPopupGuardService.Shutdown();
        DesktopLayoutProfileManager.Shutdown();
        FloatingWidgetHostCoordinator.ShutdownAll();
        SmartLockService.Shutdown();
        RepaymentReminderService.Shutdown();
        TodoReminderService.Shutdown();
        DesktopAlarmHost.Shutdown();

        EmergencyRecoveryService.RestoreDesktopIconsIfHidden("托盘菜单退出");
        EmergencyRecoveryService.MarkCleanExit();

        if (_mainWindow is Views.MainWindow mw && !mw.IsExplicitExit)
        {
            mw.RequestExplicitExit();
        }

        System.Windows.Application.Current?.Shutdown(0);
    }

    private static Icon ExtractApplicationIcon()
    {
        try
        {
            string localIco = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.ico");
            if (File.Exists(localIco))
            {
                return new Icon(localIco, SystemInformation.SmallIconSize);
            }

            var resStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"))?.Stream;
            if (resStream != null)
            {
                using (resStream)
                {
                    return new Icon(resStream, SystemInformation.SmallIconSize);
                }
            }

            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                var icon = Icon.ExtractAssociatedIcon(exePath);
                if (icon != null) return icon;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[Tray] 加载高清托盘图标异常，降级使用系统默认图标", ex);
        }

        return SystemIcons.Application;
    }
}