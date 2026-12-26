using System.ComponentModel;
using System.Windows;
using RestoreDesktopIcons.Services;
using RestoreDesktopIcons.ViewModels;

namespace RestoreDesktopIcons.Views;

public partial class MainWindow : Window
{
    private bool _isExplicitExit;
    private DesktopLayoutConfigWindow? _desktopLayoutWindow;
    private ExplorerPopupGuardConfigWindow? _explorerPopupGuardWindow;

    public MainWindow()
    {
        AppLogger.Info("[Startup] MainWindow.InitializeComponent 开始");
        InitializeComponent();
        AppLogger.Info("[Startup] MainWindow.InitializeComponent 完成");
        Loaded += OnMainWindowLoaded;
        Activated += (_, _) =>
        {
            if (DataContext is MainViewModel vm)
            {
                vm.SyncExternalStates();
            }
        };
    }

    private void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        var workArea = SystemParameters.WorkArea;
        double maxHeight = workArea.Height - 24;
        if (maxHeight > 0 && ActualHeight > maxHeight)
        {
            if (maxHeight < MinHeight)
            {
                MinHeight = maxHeight;
            }
            Height = maxHeight;
            Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2);
            Left = workArea.Left + Math.Max(0, (workArea.Width - ActualWidth) / 2);
        }
    }

    public bool IsExplicitExit => _isExplicitExit;

    public void RequestExplicitExit()
    {
        _isExplicitExit = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;

        if (!_isExplicitExit && System.Windows.Application.Current?.Dispatcher.HasShutdownStarted != true)
        {
            if (SmartLockService.IsOwnerVerificationPending)
            {
                e.Cancel = true;
                Hide();
                SmartLockService.AddHistoryLog("拦截绕过", "#FEE2E2", "#B91C1C", "认主核验/倒计时/警戒待验期间，已阻止通过关闭主窗口直接退出守护程序");
                SmartLockService.TriggerImmediateVerificationIfAlertArmed();
                return;
            }

            var settings = LayoutStorageService.LoadSettings();
            if (settings.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                AppLogger.Info("[MainWindow] 主窗口已最小化到系统托盘");
                return;
            }
            else
            {
                _isExplicitExit = true;
                TrayIconService.ExitApplication();
                return;
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_desktopLayoutWindow != null)
        {
            try { _desktopLayoutWindow.Close(); } catch { }
            _desktopLayoutWindow = null;
        }

        if (_explorerPopupGuardWindow != null)
        {
            try { _explorerPopupGuardWindow.Close(); } catch { }
            _explorerPopupGuardWindow = null;
        }

        if (DataContext is MainViewModel vm)
        {
            vm.DetachExternalEvents();
        }

        EmergencyRecoveryService.RestoreDesktopIconsIfHidden("主窗口销毁退出");
        EmergencyRecoveryService.MarkCleanExit();
        base.OnClosed(e);
    }

    private void BtnOpenDesktopLayout_Click(object sender, RoutedEventArgs e)
    {
        OpenDesktopLayoutWindow();
    }

    private void OpenDesktopLayoutWindow()
    {
        if (DataContext is not MainViewModel vm) return;

        if (_desktopLayoutWindow == null)
        {
            _desktopLayoutWindow = new DesktopLayoutConfigWindow(vm);
            _desktopLayoutWindow.Closed += (_, _) => _desktopLayoutWindow = null;
            _desktopLayoutWindow.Show();
            vm.RefreshStatus();
        }
        else
        {
            if (_desktopLayoutWindow.WindowState == WindowState.Minimized)
                _desktopLayoutWindow.WindowState = WindowState.Normal;
            _desktopLayoutWindow.Show();
            _desktopLayoutWindow.Activate();
            _desktopLayoutWindow.Topmost = true;
            _desktopLayoutWindow.Topmost = false;
            _desktopLayoutWindow.Focus();
            vm.RefreshStatus();
        }
    }

    private void BtnOpenSmartLock_Click(object sender, RoutedEventArgs e)
    {
        SmartLockService.OpenConfigWindow();
    }

    private void BtnPauseSmartLock_Click(object sender, RoutedEventArgs e)
    {
        TimeSpan? duration = SmartLockPauseDialog.Prompt(this);
        if (duration.HasValue)
        {
            SmartLockService.PauseProtection(duration.Value);
        }
    }

    private void BtnResumeSmartLock_Click(object sender, RoutedEventArgs e)
    {
        SmartLockService.ResumeProtection();
    }

    private void BtnOpenCreditGuard_Click(object sender, RoutedEventArgs e)
    {
        RepaymentReminderService.OpenConfigWindow();
    }

    private void BtnOpenTodoGuard_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.OpenConfigWindow();
    }

    private void BtnQuickAddTodo_Click(object sender, RoutedEventArgs e)
    {
        TodoReminderService.OpenQuickAddWindow();
    }

    private void BtnOpenExplorerPopupGuard_Click(object sender, RoutedEventArgs e)
    {
        if (_explorerPopupGuardWindow == null)
        {
            _explorerPopupGuardWindow = new ExplorerPopupGuardConfigWindow();
            if (IsVisible)
            {
                _explorerPopupGuardWindow.Owner = this;
                _explorerPopupGuardWindow.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                _explorerPopupGuardWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            _explorerPopupGuardWindow.Closed += (_, _) => _explorerPopupGuardWindow = null;
            _explorerPopupGuardWindow.Show();
        }
        else
        {
            if (_explorerPopupGuardWindow.WindowState == WindowState.Minimized)
                _explorerPopupGuardWindow.WindowState = WindowState.Normal;
            _explorerPopupGuardWindow.Show();
            _explorerPopupGuardWindow.Activate();
            _explorerPopupGuardWindow.Topmost = true;
            _explorerPopupGuardWindow.Topmost = false;
            _explorerPopupGuardWindow.Focus();
        }
    }
}
