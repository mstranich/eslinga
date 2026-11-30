using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Eslinga.App.UI;

namespace Eslinga.App;

public sealed class App : Application
{
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private TrayIcon? _trayIcon;
    private TrayFlyoutWindow? _flyoutWindow;
    private NativeMenuItem? _startMenuItem;
    private NativeMenuItem? _stopMenuItem;
    private NativeMenuItem? _restartMenuItem;
    private NativeMenuItem? _openWindowMenuItem;
    private NativeMenuItem? _exitMenuItem;

    internal static TrayFlyoutViewModel? StartupViewModel { get; set; }
    internal static Action? OnStartupReady { get; set; }
    internal static Action<Action>? OnRegisterActivateHandler { get; set; }
    internal static Action<Action>? OnRegisterShutdownHandler { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            if (StartupViewModel is { } vm)
            {
                SetupTray(vm);
            }

            OnRegisterActivateHandler?.Invoke(() => Dispatcher.UIThread.Post(ToggleOrShowFlyout));
            OnRegisterShutdownHandler?.Invoke(() => Dispatcher.UIThread.Post(ShutdownApplication));
            Dispatcher.UIThread.Post(() => OnStartupReady?.Invoke());
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTray(TrayFlyoutViewModel vm)
    {
        vm.RequestExit += () => Dispatcher.UIThread.Post(ShutdownApplication);
        vm.StateVisualChanged += () => Dispatcher.UIThread.Post(RefreshTrayVisuals);
        vm.L.PropertyChanged += (_, _) => Dispatcher.UIThread.Post(RefreshTrayMenuTexts);

        _startMenuItem = new NativeMenuItem(vm.L.StartEngineMenu);
        _startMenuItem.Click += async (_, _) => await vm.StartEngineAsync();

        _stopMenuItem = new NativeMenuItem(vm.L.StopEngineMenu);
        _stopMenuItem.Click += async (_, _) => await vm.StopEngineAsync();

        _restartMenuItem = new NativeMenuItem(vm.L.RestartEngineMenu);
        _restartMenuItem.Click += async (_, _) => await vm.RestartEngineAsync();

        _openWindowMenuItem = new NativeMenuItem(vm.L.OpenFullWindow);
        _openWindowMenuItem.Click += (_, _) => vm.OpenFullWindow();

        _exitMenuItem = new NativeMenuItem(vm.L.ExitMenu);
        _exitMenuItem.Click += (_, _) => vm.ExitApplication();

        NativeMenu menu = new();
        menu.Items.Add(_startMenuItem);
        menu.Items.Add(_stopMenuItem);
        menu.Items.Add(_restartMenuItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(_openWindowMenuItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(_exitMenuItem);

        _trayIcon = new TrayIcon
        {
            ToolTipText = vm.L.AppTitle,
            Icon = TrayIconGenerator.CreateIcon(vm.EngineState),
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => ToggleOrShowFlyout();
        TrayIcon.SetIcons(this, new TrayIcons { _trayIcon });

        RefreshTrayVisuals();
    }

    private void ToggleOrShowFlyout()
    {
        if (StartupViewModel is not { } vm)
        {
            return;
        }

        if (_flyoutWindow is null)
        {
            _flyoutWindow = new TrayFlyoutWindow();
            _flyoutWindow.AttachViewModel(vm);
        }

        if (_flyoutWindow.IsVisible)
        {
            _flyoutWindow.Hide();
            return;
        }

        _flyoutWindow.ShowAnchored();
    }

    private void RefreshTrayVisuals()
    {
        if (_trayIcon is null || StartupViewModel is not { } vm)
        {
            return;
        }

        _trayIcon.Icon = TrayIconGenerator.CreateIcon(vm.EngineState);
        _trayIcon.ToolTipText = $"{vm.L.AppTitle} — {vm.StatusSubtitle}";
        if (_startMenuItem is not null) _startMenuItem.IsEnabled = vm.CanStartEngine;
        if (_stopMenuItem is not null) _stopMenuItem.IsEnabled = vm.CanStopEngine;
        if (_restartMenuItem is not null) _restartMenuItem.IsEnabled = !vm.IsBusy;
    }

    private void RefreshTrayMenuTexts()
    {
        if (StartupViewModel is not { } vm)
        {
            return;
        }

        if (_startMenuItem is not null) _startMenuItem.Header = vm.L.StartEngineMenu;
        if (_stopMenuItem is not null) _stopMenuItem.Header = vm.L.StopEngineMenu;
        if (_restartMenuItem is not null) _restartMenuItem.Header = vm.L.RestartEngineMenu;
        if (_openWindowMenuItem is not null) _openWindowMenuItem.Header = vm.L.OpenFullWindow;
        if (_exitMenuItem is not null) _exitMenuItem.Header = vm.L.ExitMenu;
        RefreshTrayVisuals();
    }

    private void ShutdownApplication()
    {
        if (_flyoutWindow is not null)
        {
            _flyoutWindow.Close();
            _flyoutWindow = null;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.IsVisible = false;
            TrayIcon.SetIcons(this, null);
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _desktop?.Shutdown(0);
    }
}
