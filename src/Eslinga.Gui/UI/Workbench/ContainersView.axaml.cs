using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Eslinga.Gui.UI.Workbench;

public partial class ContainersView : UserControl
{
    private ContainersViewModel? _attachedVm;
    private bool _scrollPending;

    public ContainersView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    public void FocusLogFilter()
    {
        if (_attachedVm is not null)
        {
            _attachedVm.SelectedSubTabIndex = 0;
        }

        LogFilterBox.Focus();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_attachedVm is not null)
        {
            _attachedVm.Logs.FilteredLines.CollectionChanged -= OnLogsCollectionChanged;
        }

        _attachedVm = DataContext as ContainersViewModel;
        if (_attachedVm is not null)
        {
            _attachedVm.Logs.FilteredLines.CollectionChanged += OnLogsCollectionChanged;
        }
    }

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_attachedVm is not { AutoScrollLogs: true } || _attachedVm.Logs.FilteredLines.Count == 0 || _scrollPending)
        {
            return;
        }

        _scrollPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollPending = false;
            if (_attachedVm is { AutoScrollLogs: true } && _attachedVm.Logs.FilteredLines.Count > 0)
            {
                LogsListBox.ScrollIntoView(_attachedVm.Logs.FilteredLines.Count - 1);
            }
        }, DispatcherPriority.Background);
    }

    private void OnContainerListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_attachedVm is not null && e.AddedItems.Count > 0 && e.AddedItems[0] is ContainerListItem item)
        {
            _attachedVm.SelectedContainer = item;
        }
    }

    private async void OnStartClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedVm is not null) await _attachedVm.StartSelectedAsync();
    }

    private async void OnStopClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedVm is not null) await _attachedVm.StopSelectedAsync();
    }

    private async void OnRestartClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedVm is not null) await _attachedVm.RestartSelectedAsync();
    }

    private async void OnPauseClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedVm is not null) await _attachedVm.TogglePauseSelectedAsync();
    }

    private void OnOpenBrowserClick(object? sender, RoutedEventArgs e)
    {
        _attachedVm?.OpenSelectedInBrowser();
    }

    private void OnOpenBrowserDropdownClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedVm?.SelectedContainer is not { } item ||
            sender is not Button button ||
            item.ResolvedBrowserTargets.Count == 0)
        {
            return;
        }

        MenuFlyout flyout = new();
        foreach (BrowserPortTarget target in item.ResolvedBrowserTargets)
        {
            MenuItem menuItem = new() { Header = target.MenuLabel };
            string url = target.Url;
            menuItem.Click += (_, _) => _attachedVm.OpenUrl(url);
            flyout.Items.Add(menuItem);
        }

        flyout.ShowAt(button);
    }

    private void OnRemoveRequestClick(object? sender, RoutedEventArgs e)
    {
        _attachedVm?.RequestRemoveSelected();
    }

    private async void OnConfirmRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedVm is not null) await _attachedVm.ConfirmRemoveSelectedAsync();
    }

    private void OnCancelRemoveClick(object? sender, RoutedEventArgs e)
    {
        _attachedVm?.CancelRemoveSelected();
    }

    private void OnSubTabClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedVm is not null && sender is Button { Tag: string raw } && int.TryParse(raw, out int idx))
        {
            _attachedVm.SelectedSubTabIndex = idx;
        }
    }

    private void OnCopyLogsClick(object? sender, RoutedEventArgs e)
    {
        _attachedVm?.CopyVisibleLogs();
    }

    private void OnClearLogsClick(object? sender, RoutedEventArgs e)
    {
        _attachedVm?.ClearVisibleLogs();
    }

    private void OnOpenContainerPortClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedVm is not null && sender is Button { DataContext: ContainerPortRow row })
        {
            _attachedVm.OpenPortInBrowser(row);
        }
    }

    private void OnCopyContainerPortClick(object? sender, RoutedEventArgs e)
    {
        if (_attachedVm is not null && sender is Button { DataContext: ContainerPortRow row })
        {
            _attachedVm.CopyPortAddress(row);
        }
    }
}
