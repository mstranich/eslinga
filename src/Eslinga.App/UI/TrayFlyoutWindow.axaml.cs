using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;

namespace Eslinga.App.UI;

public partial class TrayFlyoutWindow : Window
{
    private bool _isPortMenuOpen;

    public TrayFlyoutWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) =>
        {
            if (!_isPortMenuOpen)
            {
                Hide();
            }
        };
        KeyDown += OnWindowKeyDown;
    }

    public void AttachViewModel(TrayFlyoutViewModel viewModel)
    {
        DataContext = viewModel;
        viewModel.StateVisualChanged += UpdateStatusDot;
        UpdateStatusDot();
    }

    public void ShowAnchored()
    {
        if (DataContext is TrayFlyoutViewModel vm)
        {
            _ = vm.RefreshStateAsync();
        }

        if (!IsVisible)
        {
            Show();
        }

        UpdatePosition();
        Activate();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        UpdatePosition();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty && IsVisible && Bounds.Width > 0 && Bounds.Height > 0)
        {
            UpdatePosition();
        }
    }

    private void UpdatePosition()
    {
        Screen? screen = Screens.ScreenFromVisual(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }

        double width = Bounds.Width > 0 ? Bounds.Width : (Width > 0 ? Width : 390);
        double height = Bounds.Height > 0 ? Bounds.Height : 430;
        PixelPoint next = TrayFlyoutPositioner.ComputePosition(
            screen.WorkingArea,
            screen.Scaling,
            width,
            height);

        if (Position != next)
        {
            Position = next;
        }
    }

    private void UpdateStatusDot()
    {
        if (DataContext is not TrayFlyoutViewModel vm)
        {
            return;
        }

        StatusDot.Fill = vm.EngineState switch
        {
            TrayEngineState.Running => new SolidColorBrush(Color.Parse("#22C55E")),
            TrayEngineState.Transitioning => new SolidColorBrush(Color.Parse("#F59E0B")),
            TrayEngineState.Warning => new SolidColorBrush(Color.Parse("#EF4444")),
            _ => new SolidColorBrush(Color.Parse("#94A3B8"))
        };
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
    }

    private async void OnStartClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TrayFlyoutViewModel vm)
        {
            await vm.StartEngineAsync();
        }
    }

    private async void OnStopClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TrayFlyoutViewModel vm)
        {
            await vm.StopEngineAsync();
        }
    }

    private async void OnRestartClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TrayFlyoutViewModel vm)
        {
            await vm.RestartEngineAsync();
        }
    }

    private async void OnAutostartToggleClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TrayFlyoutViewModel vm && sender is ToggleButton toggle)
        {
            await vm.ToggleAutostartAsync(toggle.IsChecked == true);
        }
    }

    private async void OnLanToggleClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TrayFlyoutViewModel vm && sender is ToggleButton toggle)
        {
            await vm.ToggleLanExposureAsync(toggle.IsChecked == true);
        }
    }

    private void OnOpenServiceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TrayFlyoutViewModel vm && sender is Button { DataContext: FlyoutServiceItem item })
        {
            vm.OpenServiceInBrowser(item);
        }
    }

    private void OnOpenServiceDropdownClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TrayFlyoutViewModel vm ||
            sender is not Button { DataContext: FlyoutServiceItem item } button ||
            item.ResolvedBrowserTargets.Count == 0)
        {
            return;
        }

        MenuFlyout flyout = new();
        foreach (BrowserPortTarget target in item.ResolvedBrowserTargets)
        {
            MenuItem menuItem = new() { Header = target.MenuLabel };
            string url = target.Url;
            menuItem.Click += (_, _) => vm.OpenUrl(url);
            flyout.Items.Add(menuItem);
        }

        _isPortMenuOpen = true;
        flyout.Closed += (_, _) => _isPortMenuOpen = false;
        flyout.ShowAt(button);
    }

    private async void OnCopyServiceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TrayFlyoutViewModel vm && sender is Button { DataContext: FlyoutServiceItem item })
        {
            if (Clipboard is not null && !string.IsNullOrWhiteSpace(item.CopyAddress))
            {
                await Clipboard.SetTextAsync(item.CopyAddress);
            }

            vm.CopyServiceAddress(item);
        }
    }

    private void OnManagePortsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TrayFlyoutViewModel vm)
        {
            vm.OpenFullWindow("ports");
        }
    }

    private void OnOpenFullWindowClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TrayFlyoutViewModel vm)
        {
            vm.OpenFullWindow();
        }
    }
}
