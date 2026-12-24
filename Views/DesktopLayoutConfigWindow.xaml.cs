using System.Windows;
using System.Windows.Input;
using RestoreDesktopIcons.ViewModels;

namespace RestoreDesktopIcons.Views;

public partial class DesktopLayoutConfigWindow : Window
{
    public DesktopLayoutConfigWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Activated += (_, _) =>
        {
            if (DataContext is MainViewModel vm)
            {
                vm.RefreshStatus();
            }
        };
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
