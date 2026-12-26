using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;
using RestoreDesktopIcons.Models;
using RestoreDesktopIcons.Services;

using Windows.Win32;
using Windows.Win32.Foundation;

namespace RestoreDesktopIcons;

[SupportedOSPlatform("windows6.0.6000")]
public partial class App : System.Windows.Application
{
    private static Mutex? _singleInstanceMutex;
    private GuardIndicatorSupervisor? _guardIndicatorSupervisor;
    private Action? _smartLockStateChangedHandler;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var cmdArgs = Environment.GetCommandLineArgs();
        bool startMinimized = false;

        if (cmdArgs.Length > 1)
        {
            string firstArg = cmdArgs[1].Trim().ToLowerInvariant();
            if (firstArg == "--watchdog" && cmdArgs.Length > 2)
            {
                if (int.TryParse(cmdArgs[2], out int parentPid))
                {
                    EmergencyRecoveryService.RunWatchdogLoop(parentPid);
                }
                Shutdown(0);
                return;
            }

            if (firstArg == "--guard-indicator")
            {
                if (cmdArgs.Length > 3 &&
                    cmdArgs[2].Equals("--parent-pid", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(cmdArgs[3], out int indicatorParentPid))
                {
                    int indicatorExitCode = GuardIndicatorProcess.Run(indicatorParentPid);
                    Shutdown(indicatorExitCode);
                }
                else
                {
                    Shutdown(2);
                }
                return;
            }

#if DEBUG
            if (firstArg is "test-smartlock" or "--test-smartlock")
            {
                if (!Console.IsOutputRedirected)
                {
                    PInvoke.AttachConsole(PInvoke.ATTACH_PARENT_PROCESS);
                }
                try
                {
                    Console.OutputEncoding = System.Text.Encoding.UTF8;
                    var stdOut = new StreamWriter(Console.OpenStandardOutput(), System.Text.Encoding.UTF8) { AutoFlush = true };
                    Console.SetOut(stdOut);
                }
                catch { }

                var (policyPassed, policyFailed, policyReport) = Tests.SmartLockTimingPolicyTests.RunAll();
                var (smPassed, smFailed, smReport) = Tests.SmartLockStateMachineTests.RunAllAsync().GetAwaiter().GetResult();
                var (guardPassed, guardFailed, guardReport) = Tests.GuardIndicatorHealthPolicyTest.RunAll();
                var (limiterPassed, limiterFailed, limiterReport) = Tests.RestartLimiterTest.RunAll();
                var (ipcServerPassed, ipcServerFailed, ipcServerReport) = Task.Run(() => Tests.GuardIndicatorServerTest.RunAllAsync()).GetAwaiter().GetResult();
                var (ipcClientPassed, ipcClientFailed, ipcClientReport) = Task.Run(() => Tests.GuardIndicatorClientTest.RunAllAsync()).GetAwaiter().GetResult();
                var (supervisorPassed, supervisorFailed, supervisorReport) = Tests.GuardIndicatorSupervisorTest.RunAll();
                var (pauseDialogPassed, pauseDialogFailed, pauseDialogReport) = Tests.SmartLockPauseDialogOwnerTest.RunAll();
                int totalPassed = policyPassed + smPassed + guardPassed + limiterPassed + ipcServerPassed + ipcClientPassed + supervisorPassed + pauseDialogPassed;
                int totalFailed = policyFailed + smFailed + guardFailed + limiterFailed + ipcServerFailed + ipcClientFailed + supervisorFailed + pauseDialogFailed;
                string report = $"{policyReport}{Environment.NewLine}{smReport}{Environment.NewLine}{guardReport}{Environment.NewLine}{limiterReport}{Environment.NewLine}{ipcServerReport}{Environment.NewLine}{ipcClientReport}{Environment.NewLine}{supervisorReport}{Environment.NewLine}{pauseDialogReport}{Environment.NewLine}>>> 全部测试汇总: 总计 {totalPassed + totalFailed} 项 | 通过 {totalPassed} | 失败 {totalFailed} <<<";
                Console.WriteLine(report);
                if (cmdArgs.Length > 2 && !string.IsNullOrWhiteSpace(cmdArgs[2]))
                {
                    try { File.WriteAllText(cmdArgs[2], report, System.Text.Encoding.UTF8); } catch { }
                }
                Shutdown(totalFailed == 0 ? 0 : 1);
                return;
            }

            if (firstArg is "test-reminders" or "--test-reminders")
            {
                if (!Console.IsOutputRedirected)
                {
                    PInvoke.AttachConsole(PInvoke.ATTACH_PARENT_PROCESS);
                }
                try
                {
                    Console.OutputEncoding = System.Text.Encoding.UTF8;
                    var stdOut = new StreamWriter(Console.OpenStandardOutput(), System.Text.Encoding.UTF8) { AutoFlush = true };
                    Console.SetOut(stdOut);
                }
                catch { }

                var (stackPassed, stackFailed, stackReport) = Tests.FloatingWidgetStackTests.RunAll();
                var (todoPassed, todoFailed, todoReport) = Tests.TodoMemoScheduleTests.RunAll();
                var (alarmPassed, alarmFailed, alarmReport) = Tests.DesktopAlarmSchedulerTests.RunAll();
                var (menuPassed, menuFailed, menuReport) = Tests.ModernContextMenuTests.RunAll();
                var (comboPassed, comboFailed, comboReport) = Tests.ModernComboBoxTests.RunAll();
                int totalPassed = stackPassed + todoPassed + alarmPassed + menuPassed + comboPassed;
                int totalFailed = stackFailed + todoFailed + alarmFailed + menuFailed + comboFailed;
                string report = $"{stackReport}{Environment.NewLine}{todoReport}{Environment.NewLine}{alarmReport}{Environment.NewLine}{menuReport}{Environment.NewLine}{comboReport}{Environment.NewLine}>>> 备忘、单闹钟、浮窗堆叠与现代控件样式测试汇总: 总计 {totalPassed + totalFailed} 项 | 通过 {totalPassed} | 失败 {totalFailed} <<<";
                Console.WriteLine(report);
                if (cmdArgs.Length > 2 && !string.IsNullOrWhiteSpace(cmdArgs[2]))
                {
                    try { File.WriteAllText(cmdArgs[2], report, System.Text.Encoding.UTF8); } catch { }
                }
                Shutdown(totalFailed == 0 ? 0 : 1);
                return;
            }

            if (firstArg is "test-cursor-shake" or "--test-cursor-shake")
            {
                if (!Console.IsOutputRedirected)
                {
                    PInvoke.AttachConsole(PInvoke.ATTACH_PARENT_PROCESS);
                }
                try
                {
                    Console.OutputEncoding = System.Text.Encoding.UTF8;
                    var stdOut = new StreamWriter(Console.OpenStandardOutput(), System.Text.Encoding.UTF8) { AutoFlush = true };
                    Console.SetOut(stdOut);
                }
                catch { }

                var (shakePassed, shakeFailed, shakeReport) = Tests.CursorShakeLocateTests.RunAll();
                Console.WriteLine(shakeReport);
                if (cmdArgs.Length > 2 && !string.IsNullOrWhiteSpace(cmdArgs[2]))
                {
                    try { File.WriteAllText(cmdArgs[2], shakeReport, System.Text.Encoding.UTF8); } catch { }
                }
                Shutdown(shakeFailed == 0 ? 0 : 1);
                return;
            }

            if (firstArg is "test-explorer-popup" or "--test-explorer-popup")
            {
                if (!Console.IsOutputRedirected)
                {
                    PInvoke.AttachConsole(PInvoke.ATTACH_PARENT_PROCESS);
                }
                try
                {
                    Console.OutputEncoding = System.Text.Encoding.UTF8;
                    var stdOut = new StreamWriter(Console.OpenStandardOutput(), System.Text.Encoding.UTF8) { AutoFlush = true };
                    Console.SetOut(stdOut);
                }
                catch { }

                var (popupPassed, popupFailed, popupReport) = Tests.ExplorerPopupGuardTrackerTests.RunAll();
                Console.WriteLine(popupReport);
                if (cmdArgs.Length > 2 && !string.IsNullOrWhiteSpace(cmdArgs[2]))
                {
                    try { File.WriteAllText(cmdArgs[2], popupReport, System.Text.Encoding.UTF8); } catch { }
                }
                Shutdown(popupFailed == 0 ? 0 : 1);
                return;
            }
#endif

            if (firstArg is "--minimized" or "-min" or "/min")
            {
                startMinimized = true;
            }
            else
            {
                PInvoke.AttachConsole(PInvoke.ATTACH_PARENT_PROCESS);
                try
                {
                    Console.OutputEncoding = System.Text.Encoding.UTF8;
                    var stdOut = new StreamWriter(Console.OpenStandardOutput(), System.Text.Encoding.UTF8) { AutoFlush = true };
                    Console.SetOut(stdOut);
                    var stdErr = new StreamWriter(Console.OpenStandardError(), System.Text.Encoding.UTF8) { AutoFlush = true };
                    Console.SetError(stdErr);
                }
                catch (Exception ex)
                {
                    AppLogger.Debug($"控制台重定向异常: {ex.Message}");
                }

                AppLogger.ConsoleOutputEnabled = true;

                string cmd = firstArg;
                if (cmd is "help" or "--help" or "-h" or "/?" or "?")
                {
                    AppLogger.Info(@"
Windows 11 桌面图标守护程序 (RestoreDesktopIcons) CLI 命令行说明：
  save, -s, /save         : 保存当前桌面图标布局、图标尺寸并生成原生多屏快照
  restore, -r, /restore   : 优先按当前屏幕拓扑恢复最新记忆/快照 (恢复前自动保留撤销点)
  diag                    : 诊断当前屏幕拓扑、分辨率与桌面图标物理坐标
  fix-to-primary, recover : 一键将副屏图标安全平移回主屏幕
  hide                    : 立即隐藏桌面所有图标
  show                    : 立即显示桌面所有图标
  toggle                  : 切换桌面图标显示/隐藏状态
  --minimized, -min       : 启动并最小化至托盘后台守护
  help, -h, /?            : 显示本帮助信息
");
                    Shutdown(0);
                    return;
                }
                if (cmd is "fix-to-primary" or "recover")
                {
                    AppLogger.Info("CLI: 开始执行 fix-to-primary 修复桌面图标位置...");
                    int moved = DesktopShellCsWin32Service.MoveIconsFromSecondaryToPrimary();
                    string msg = $"[Success] 成功将 {moved} 个图标平移回主屏幕！";
                    AppLogger.Info(msg);
                    Shutdown(moved > 0 ? 0 : 1);
                    return;
                }
                if (cmd is "diag")
                {
                    AppLogger.Info("CLI: 开始执行 diag 屏幕拓扑与图标诊断...");
                    var curTopo = TopologyService.GetCurrentTopology();
                    AppLogger.Info($"VirtualScreen: Left={curTopo.VirtualScreen.Left}, Top={curTopo.VirtualScreen.Top}, Width={curTopo.VirtualScreen.Width}, Height={curTopo.VirtualScreen.Height}");
                    AppLogger.Info($"ProfileKey: {curTopo.ProfileKey}");
                    foreach (var m in curTopo.Monitors)
                    {
                        string mInfo = $"Monitor {m.DeviceName} Primary={m.IsPrimary} DPI={m.DpiX}({m.ScalePercent}%) HW={m.HardwareId}: Bounds=({m.Bounds.Left},{m.Bounds.Top},{m.Bounds.Right},{m.Bounds.Bottom}) ClientBounds=({m.ClientBounds.Left},{m.ClientBounds.Top},{m.ClientBounds.Right},{m.ClientBounds.Bottom}) WorkArea=({m.WorkArea.Left},{m.WorkArea.Top},{m.WorkArea.Right},{m.WorkArea.Bottom})";
                        AppLogger.Info(mInfo);
                    }
                    var (liveIcons, curMode, curIconSize, curSpX, curSpY, curFlags) = DesktopShellCsWin32Service.CaptureDesktopIconsFull();
                    bool isVis = DesktopIconVisibilityService.AreDesktopIconsVisible();
                    string iconSummary = $"Total live icons: {liveIcons.Count}, ViewMode={curMode}, IconSize={curIconSize}px, Spacing=({curSpX},{curSpY}), Flags=0x{(curFlags ?? 0):X}, AreIconsVisible={isVis}";
                    AppLogger.Info(iconSummary);
                    for (int i = 0; i < liveIcons.Count; i++)
                    {
                        string iconLine = $"  [{i:D2}] {liveIcons[i].DisplayName}: X={liveIcons[i].X}, Y={liveIcons[i].Y}";
                        if (i < 20) AppLogger.Info(iconLine);
                    }
                    Shutdown(0);
                    return;
                }
                if (cmd is "save" or "/save" or "-s")
                {
                    try
                    {
                        AppLogger.Info("执行 CLI 命令行保存操作...");
                        var topo = TopologyService.GetCurrentTopology();
                        bool wasHidden = DesktopIconVisibilityService.EnsureIconsVisibleForCapture();

                        try
                        {
                            var (icons, viewMode, iconSize, spX, spY, folderFlags) = DesktopShellCsWin32Service.CaptureDesktopIconsFull();
                            if (icons.Count == 0)
                            {
                                AppLogger.Warn("[Error] 未能读取到桌面图标。");
                                Shutdown(1);
                                return;
                            }

                            var list = LayoutStorageService.LoadSnapshots();
                            var cliSettings = LayoutStorageService.LoadSettings();
                            var engine = cliSettings.UseRealDesktopCapture ? DesktopCaptureEngine.RealHardwareDwm : DesktopCaptureEngine.SyntheticHologram;
                            string name = $"{DateTime.Now:yyyy-MM-dd HH:mm} ({topo.Summary})";
                            var snapshotId = Guid.NewGuid();
                            var (shotPath, monitorPaths) = ScreenCaptureService.CaptureDesktopMonitors(snapshotId, topo, icons, engine);
                            var snapshot = new LayoutSnapshotModel
                            {
                                Id = snapshotId,
                                Name = name,
                                CreatedAt = DateTimeOffset.Now,
                                Topology = topo,
                                ViewMode = viewMode,
                                IconSize = iconSize,
                                FolderFlags = folderFlags,
                                GridSpacingX = spX,
                                GridSpacingY = spY,
                                Icons = icons,
                                ScreenshotPath = shotPath,
                                MonitorScreenshots = monitorPaths
                            };
                            list.Insert(0, snapshot);
                            LayoutStorageService.SaveSnapshots(list);
                            string hiddenNote = wasHidden ? " (已自动临时恢复图标显示后截图)" : "";
                            string successMsg = $"[Success] 成功保存快照「{name}」，包含 {icons.Count} 个图标，图标尺寸 {iconSize}px（已生成各分屏纯净截图）。{hiddenNote}";
                            AppLogger.Info(successMsg);
                            Shutdown(0);
                            return;
                        }
                        finally
                        {
                            DesktopIconVisibilityService.RestoreHiddenStateAfterCapture(wasHidden);
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error($"[Error] 保存发生异常: {ex.Message}", ex);
                        Shutdown(1);
                        return;
                    }
                }
                else if (cmd is "restore" or "/restore" or "-r")
                {
                    try
                    {
                        AppLogger.Info("执行 CLI 命令行恢复操作...");
                        var topo = TopologyService.GetCurrentTopology();
                        var list = LayoutStorageService.LoadSnapshots();
                        var snapshot = DesktopLayoutProfileManager.ResolveBestLayoutForTopology(topo, list)
                            ?? list.Where(s => !s.Name.StartsWith("[自动现场备份]")).OrderByDescending(s => s.CreatedAt).FirstOrDefault()
                            ?? list.FirstOrDefault();

                        if (snapshot == null)
                        {
                            AppLogger.Warn("[Error] 未找到任何可用于恢复的历史快照或自动记忆档案。");
                            Shutdown(1);
                            return;
                        }

                        DesktopIconVisibilityService.EnsureIconsVisibleForCapture();

                        // 恢复前静默保存至独立撤销栈（不污染 layouts.json）
                        try
                        {
                            var (curIcons, curMode, curIconSize, curSpX, curSpY, curFlags) = DesktopShellCsWin32Service.CaptureDesktopIconsFull();
                            if (curIcons.Count > 0)
                            {
                                var autoBackup = new LayoutSnapshotModel
                                {
                                    Id = Guid.NewGuid(),
                                    Name = $"[CLI撤销备份] 恢复前 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})",
                                    CreatedAt = DateTimeOffset.Now,
                                    Topology = topo,
                                    ViewMode = curMode,
                                    IconSize = curIconSize,
                                    FolderFlags = curFlags,
                                    GridSpacingX = curSpX,
                                    GridSpacingY = curSpY,
                                    Icons = curIcons
                                };
                                DesktopLayoutProfileManager.PushPreRestoreUndoBackup(autoBackup);
                                AppLogger.Info($"[CLI] 已保存恢复前现场至独立撤销栈: {autoBackup.Name}");
                            }
                        }
                        catch (Exception exBak)
                        {
                            AppLogger.Warn("[CLI] 创建恢复前撤销备份失败 (不中断主恢复流程)", exBak);
                        }

                        AppLogger.Info($"[CLI] 选中目标布局: 「{snapshot.Name}」(当前拓扑: {topo.Summary})");
                        var (restored, clamped, msg) = DesktopShellCsWin32Service.RestoreDesktopIcons(snapshot, topo);
                        AppLogger.Info($"[Result] {msg}");
                        Shutdown(restored > 0 ? 0 : 1);
                        return;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error($"[Error] 恢复发生异常: {ex.Message}", ex);
                        Shutdown(1);
                        return;
                    }
                }
                else if (cmd is "hide" or "/hide")
                {
                    DesktopIconVisibilityService.HideDesktopIcons();
                    AppLogger.Info("[CLI] 已向 Windows 桌面发送隐藏图标指令。");
                    Shutdown(0);
                    return;
                }
                else if (cmd is "show" or "/show")
                {
                    DesktopIconVisibilityService.ShowDesktopIcons();
                    AppLogger.Info("[CLI] 已向 Windows 桌面发送显示图标指令。");
                    Shutdown(0);
                    return;
                }
                else if (cmd is "toggle" or "/toggle")
                {
                    DesktopIconVisibilityService.ToggleDesktopIcons();
                    bool visible = DesktopIconVisibilityService.AreDesktopIconsVisible();
                    AppLogger.Info($"[CLI] 桌面图标状态已切换，当前状态: {(visible ? "显示" : "隐藏")}");
                    Shutdown(0);
                    return;
                }
                else
                {
                    AppLogger.Warn($"未知的 CLI 命令参数: '{firstArg}'. 输入 'help' 查看支持的命令。");
                    Shutdown(1);
                    return;
                }
            }
        }

        _singleInstanceMutex = new Mutex(true, "Local\\RestoreDesktopIcons_SingleInstance_Mutex", out bool isNewInstance);
        if (!isNewInstance)
        {
            AppLogger.Warn("检测到 RestoreDesktopIcons 已有实例正在运行，唤醒已有窗口。");
            try
            {
                if (EventWaitHandle.TryOpenExisting("Local\\RestoreDesktopIcons_ShowWindow_Event", out var showEvent))
                {
                    showEvent.Set();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"唤醒已有实例通知失败: {ex.Message}");
            }
            Shutdown(0);
            return;
        }

        try
        {
            var showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\RestoreDesktopIcons_ShowWindow_Event");
            ThreadPool.RegisterWaitForSingleObject(showWindowEvent, (_, _) =>
            {
                TrayIconService.ShowMainWindow();
            }, null, -1, false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"注册跨进程唤醒事件失败: {ex.Message}");
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _guardIndicatorSupervisor = new GuardIndicatorSupervisor(
            () => SmartLockService.GetGuardStatus(),
            duration => SmartLockService.PauseProtection(duration),
            () => SmartLockService.ResumeProtection(),
            () => SmartLockService.OpenConfigWindow());
        _guardIndicatorSupervisor.Start();
        _smartLockStateChangedHandler = () => _guardIndicatorSupervisor?.PublishNow();
        SmartLockService.StateChanged += _smartLockStateChangedHandler;

        var settings = LayoutStorageService.LoadSettings();
        AutoHideCoordinator.Initialize(settings);
        CursorShakeLocateCoordinator.Initialize(settings);
        ExplorerPopupGuardService.Initialize(settings);
        DesktopLayoutProfileManager.Initialize(settings);
        SmartLockService.Initialize(settings);
        DesktopAlarmHost.Initialize();
        FloatingWidgetHostCoordinator.Initialize();
        RepaymentReminderService.Initialize();
        TodoReminderService.Initialize();

        EmergencyRecoveryService.Initialize();

        DispatcherUnhandledException += (s, args) =>
        {
            AppLogger.Error("WPF UI 线程未捕获异常", args.Exception);
            EmergencyRecoveryService.RestoreDesktopIconsIfHidden("WPF UI 线程未捕获异常");
        };
        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            AppLogger.Error("异步 Task 未观察异常", args.Exception);
            args.SetObserved();
        };
        Exit += (s, args) =>
        {
            if (_smartLockStateChangedHandler != null)
            {
                SmartLockService.StateChanged -= _smartLockStateChangedHandler;
                _smartLockStateChangedHandler = null;
            }
            _guardIndicatorSupervisor?.Shutdown();
            FloatingWidgetHostCoordinator.ShutdownAll();
            CursorShakeLocateCoordinator.Shutdown();
            ExplorerPopupGuardService.Shutdown();
            DesktopLayoutProfileManager.Shutdown();
            SmartLockService.Shutdown();
            RepaymentReminderService.Shutdown();
            TodoReminderService.Shutdown();
            DesktopAlarmHost.Shutdown();
            EmergencyRecoveryService.RestoreDesktopIconsIfHidden("WPF Application Exit 退出");
            EmergencyRecoveryService.MarkCleanExit();
        };

        AppLogger.Info($"[Startup] 开始创建主窗口 PID={Environment.ProcessId}");
        var mainWindow = new Views.MainWindow();
        AppLogger.Info($"[Startup] 主窗口创建完成 PID={Environment.ProcessId}");
        TrayIconService.Initialize(mainWindow);
        AppLogger.Info($"[Startup] 托盘初始化返回 PID={Environment.ProcessId}");

        if (startMinimized)
        {
            mainWindow.WindowState = WindowState.Minimized;
            mainWindow.Hide();
            AppLogger.Info("程序已通过静默托盘模式启动");
        }
        else
        {
            mainWindow.Show();
        }
    }
}