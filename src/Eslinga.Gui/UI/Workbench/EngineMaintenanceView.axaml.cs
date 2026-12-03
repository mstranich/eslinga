using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Eslinga.Gui.UI.Workbench;

public partial class EngineMaintenanceView : UserControl
{
    public EngineMaintenanceView()
    {
        InitializeComponent();
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EngineMaintenanceViewModel vm)
        {
            await vm.RefreshAsync();
        }
    }

    private async void OnInstallRepairClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EngineMaintenanceViewModel vm)
        {
            await vm.InstallOrRepairAsync();
        }
    }

    private async void OnUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EngineMaintenanceViewModel vm)
        {
            await vm.UpdateEngineAsync();
        }
    }

    private void OnGoToDangerZoneClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow mainWindow)
        {
            mainWindow.OpenSettingsDangerZone();
        }
        else if (TopLevel.GetTopLevel(this) is Window { DataContext: WorkbenchViewModel workbench })
        {
            workbench.SelectTabByName("settings");
        }
    }

    private void OnRefreshSystemLogClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EngineMaintenanceViewModel vm)
        {
            vm.RefreshSystemLog();
        }
    }

    private void OnCopySystemLogClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is EngineMaintenanceViewModel vm)
        {
            vm.CopySystemLog();
        }
    }
}
