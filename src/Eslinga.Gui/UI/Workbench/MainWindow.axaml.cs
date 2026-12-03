using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Eslinga.Gui.UI.Workbench;

public partial class MainWindow : Window
{
    private WorkbenchViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        KeyDown += OnWindowKeyDown;
    }

    public void AttachViewModel(WorkbenchViewModel viewModel)
    {
        if (_vm is not null)
        {
            _vm.Tray.StateVisualChanged -= UpdateStatusDot;
        }

        _vm = viewModel;
        DataContext = viewModel;
        viewModel.Tray.StateVisualChanged += UpdateStatusDot;
        UpdateStatusDot();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Tray.StateVisualChanged -= UpdateStatusDot;
            _vm.Dispose();
            _vm = null;
        }

        base.OnClosed(e);
    }

    private void UpdateStatusDot()
    {
        if (_vm is null)
        {
            return;
        }

        HeaderStatusDot.Fill = _vm.Tray.EngineState switch
        {
            TrayEngineState.Running => new SolidColorBrush(Color.Parse("#22C55E")),
            TrayEngineState.Transitioning => new SolidColorBrush(Color.Parse("#F59E0B")),
            TrayEngineState.Warning => new SolidColorBrush(Color.Parse("#EF4444")),
            _ => new SolidColorBrush(Color.Parse("#94A3B8"))
        };
    }

    private void OnNavTabClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: string raw } && int.TryParse(raw, out int idx))
        {
            _vm.SelectTab(idx);
        }
    }

    public void OpenSettingsDangerZone()
    {
        if (_vm is null)
        {
            return;
        }

        _vm.SelectTabByName("settings");
        SettingsTabView.ScrollToDangerZone();
    }

    private void OnMinimizeToTrayClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnEngineStartClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) await _vm.Tray.StartEngineAsync();
    }

    private async void OnEngineStopClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) await _vm.Tray.StopEngineAsync();
    }

    private async void OnEngineRestartClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) await _vm.Tray.RestartEngineAsync();
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox)
        {
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.R)
        {
            e.Handled = true;
            await _vm.RefreshActiveTabAsync();
            return;
        }

        if (e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.D1:
                _vm.SelectTab(0);
                e.Handled = true;
                break;
            case Key.D2:
                _vm.SelectTab(1);
                e.Handled = true;
                break;
            case Key.D3:
                _vm.SelectTab(2);
                e.Handled = true;
                break;
            case Key.D4:
                _vm.SelectTab(3);
                e.Handled = true;
                break;
            case Key.S when _vm.IsTabContainers:
                e.Handled = true;
                if (_vm.Containers.CanStopSelected)
                {
                    await _vm.Containers.StopSelectedAsync();
                }
                else if (_vm.Containers.CanStartSelected)
                {
                    await _vm.Containers.StartSelectedAsync();
                }
                break;
            case Key.R when _vm.IsTabContainers:
                e.Handled = true;
                await _vm.Containers.RestartSelectedAsync();
                break;
            case Key.P when _vm.IsTabContainers:
                e.Handled = true;
                await _vm.Containers.TogglePauseSelectedAsync();
                break;
            case Key.B when _vm.IsTabContainers:
                e.Handled = true;
                _vm.Containers.OpenSelectedInBrowser();
                break;
            case Key.C when _vm.IsTabContainers:
                e.Handled = true;
                _vm.Containers.CopyVisibleLogs();
                break;
            case Key.OemQuestion when _vm.IsTabContainers:
            case Key.Divide when _vm.IsTabContainers:
                e.Handled = true;
                ContainersTabView.FocusLogFilter();
                break;
        }
    }
}
