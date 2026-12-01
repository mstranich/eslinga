using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Eslinga.Gui.UI.Workbench;

public partial class LanPortsView : UserControl
{
    public LanPortsView()
    {
        InitializeComponent();
    }

    private async void OnResyncClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LanPortsViewModel vm)
        {
            await vm.ResyncAsync();
        }
    }

    private async void OnClearRulesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LanPortsViewModel vm)
        {
            await vm.ClearRulesAsync();
        }
    }

    private void OnOpenRowClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LanPortsViewModel vm && sender is Button { DataContext: LanPortRowItem row })
        {
            vm.OpenInBrowser(row);
        }
    }

    private void OnCopyRowClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LanPortsViewModel vm && sender is Button { DataContext: LanPortRowItem row })
        {
            vm.CopyAddress(row);
        }
    }
}
