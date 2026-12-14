using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using RestoreDesktopIcons.Services;
using RestoreDesktopIcons.ViewModels;

namespace RestoreDesktopIcons.Views;

public partial class MainWindow : Window
{
    private bool _isExplicitExit;

    public MainWindow()
    {
        AppLogger.Info("[Startup] MainWindow.InitializeComponent 开始");
        InitializeComponent();
        AppLogger.Info("[Startup] MainWindow.InitializeComponent 完成");
        Activated += (_, _) =>
        {
            if (DataContext is MainViewModel vm)
            {
                vm.SyncExternalStates();
            }
        };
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
        EmergencyRecoveryService.RestoreDesktopIconsIfHidden("主窗口销毁退出");
        EmergencyRecoveryService.MarkCleanExit();
        base.OnClosed(e);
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

    private void DataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.CanRestoreOrDelete)
        {
            if (vm.RestoreLayoutCommand.CanExecute(null))
            {
                vm.RestoreLayoutCommand.Execute(null);
            }
        }
    }
}
