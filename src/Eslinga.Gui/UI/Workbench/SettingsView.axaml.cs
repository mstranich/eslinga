using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Eslinga.Gui.UI.Workbench;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    public void ScrollToDangerZone()
    {
        Dispatcher.UIThread.Post(() => SettingsScrollViewer.ScrollToEnd(), DispatcherPriority.Background);
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            await vm.SaveAsync();
        }
    }

    private void OnResetClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.ResetDraft();
        }
    }

    private async void OnUninstallClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm)
        {
            return;
        }

        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        UninstallConfirmationDialog dialog = new(vm);
        bool confirmedAndSucceeded = await dialog.ShowDialog<bool>(owner);
        if (confirmedAndSucceeded)
        {
            vm.NotifyUninstallCompleted();
        }
    }
}
