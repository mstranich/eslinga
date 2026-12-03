using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Eslinga.Gui.UI;
using Eslinga.Gui.UI.Workbench;

namespace Eslinga.Gui;

public sealed class App : Application
{
    private static App? _instance;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private TrayIcon? _trayIcon;
    private TrayFlyoutWindow? _flyoutWindow;
    private MainWindow? _mainWindow;
    private WorkbenchViewModel? _mainWindowVm;
    private FirstRunWizardWindow? _wizardWindow;
    private NativeMenuItem? _startMenuItem;
    private NativeMenuItem? _stopMenuItem;
    private NativeMenuItem? _restartMenuItem;
    private NativeMenuItem? _openWindowMenuItem;
    private NativeMenuItem? _exitMenuItem;
    private bool _isExitDialogOpen;

    internal static TrayFlyoutViewModel? StartupViewModel { get; set; }
    internal static bool StartInTray { get; set; }
    internal static bool NeedsFirstRunWizard { get; set; }
    internal static Func<FirstRunWizardViewModel>? FirstRunWizardFactory { get; set; }
    internal static Func<WorkbenchViewModel>? WorkbenchFactory { get; set; }
    internal static Action? OnStartupReady { get; set; }
    internal static Action<Action>? OnRegisterActivateHandler { get; set; }
    internal static Action<Action>? OnRegisterShutdownHandler { get; set; }

    public override void Initialize()
    {
        _instance = this;
        AvaloniaXamlLoader.Load(this);
    }

    internal static void ApplyThemeVariant(int themeIndex)
    {
        if (_instance is null)
        {
            return;
        }

        _instance.RequestedThemeVariant = themeIndex switch
        {
            1 => ThemeVariant.Light,
            2 => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }

    internal static void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        Dispatcher.UIThread.Post(async () =>
        {
            Window? host = (Window?)_instance?._mainWindow ?? _instance?._flyoutWindow;
            if (host?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
            }
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            if (!NeedsFirstRunWizard && StartupViewModel is { } vm)
            {
                SetupTray(vm);
            }

            OnRegisterActivateHandler?.Invoke(() => Dispatcher.UIThread.Post(() => OpenOrActivateMainWindow(null)));
            OnRegisterShutdownHandler?.Invoke(() => Dispatcher.UIThread.Post(ShutdownApplication));
            Dispatcher.UIThread.Post(() =>
            {
                if (NeedsFirstRunWizard && FirstRunWizardFactory is not null)
                {
                    OpenFirstRunWizard();
                }
                else if (!StartInTray)
                {
                    OpenOrActivateMainWindow(null);
                }

                OnStartupReady?.Invoke();
            });
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupTray(TrayFlyoutViewModel vm)
    {
        vm.RequestExit += () => Dispatcher.UIThread.Post(ShutdownApplication);
        vm.RequestInteractiveExit += () => Dispatcher.UIThread.Post(() => _ = HandleExitRequestedAsync(vm));
        vm.RequestOpenWorkbench += tab => Dispatcher.UIThread.Post(() => OpenOrActivateMainWindow(tab));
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

    private void OpenFirstRunWizard()
    {
        if (FirstRunWizardFactory is null)
        {
            OpenOrActivateMainWindow(null);
            return;
        }

        if (_wizardWindow is not null)
        {
            _wizardWindow.Show();
            _wizardWindow.Activate();
            return;
        }

        FirstRunWizardViewModel wizardVm = FirstRunWizardFactory();
        _wizardWindow = new FirstRunWizardWindow
        {
            DataContext = wizardVm
        };

        bool installSucceeded = false;

        wizardVm.InstallCompleted += reloaded => Dispatcher.UIThread.Post(() =>
        {
            installSucceeded = true;
            NeedsFirstRunWizard = false;
            StartupViewModel?.UpdateConfigSnapshot(reloaded);
            if (_trayIcon is null && StartupViewModel is { } trayVm)
            {
                SetupTray(trayVm);
            }
            _wizardWindow?.Close();
            _wizardWindow = null;
            OpenOrActivateMainWindow(null);
            if (StartupViewModel is { } vm)
            {
                _ = vm.RefreshStateAsync();
            }
        });

        wizardVm.Cancelled += () => Dispatcher.UIThread.Post(() =>
        {
            _wizardWindow?.Close();
            _wizardWindow = null;
            ShutdownApplication();
        });

        _wizardWindow.Closed += (_, _) =>
        {
            _wizardWindow = null;
            if (!installSucceeded)
            {
                ShutdownApplication();
            }
        };
        _wizardWindow.Show();
        _wizardWindow.Activate();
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

    private void OpenOrActivateMainWindow(string? initialTab)
    {
        if (_flyoutWindow is { IsVisible: true })
        {
            _flyoutWindow.Hide();
        }

        if (_mainWindow is null)
        {
            if (WorkbenchFactory is null)
            {
                return;
            }

            _mainWindowVm = WorkbenchFactory();
            _mainWindowVm.Settings.UninstallCompleted += () => Dispatcher.UIThread.Post(HandleUninstallCompleted);
            _mainWindow = new MainWindow();
            _mainWindow.AttachViewModel(_mainWindowVm);
            _mainWindow.Closed += (_, _) =>
            {
                _mainWindowVm = null;
                _mainWindow = null;
            };
        }

        _mainWindowVm?.SelectTabByName(initialTab);

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
        _ = _mainWindowVm?.RefreshActiveTabAsync();
    }

    private async Task HandleExitRequestedAsync(TrayFlyoutViewModel vm)
    {
        if (_isExitDialogOpen)
        {
            return;
        }

        if (vm.EngineState == TrayEngineState.Stopped && !vm.IsGanchoConnected)
        {
            ShutdownApplication();
            return;
        }

        _isExitDialogOpen = true;
        try
        {
            ExitConfirmationDialog dialog = new(vm.L);
            ExitConfirmationChoice choice;
            if (_mainWindow is { IsVisible: true } owner)
            {
                choice = await dialog.ShowDialog<ExitConfirmationChoice>(owner);
            }
            else
            {
                dialog.Show();
                choice = await dialog.WaitForChoiceAsync();
            }

            switch (choice)
            {
                case ExitConfirmationChoice.CloseUiOnly:
                    ShutdownApplication();
                    break;

                case ExitConfirmationChoice.StopEngineAndExit:
                    await vm.ShutdownGanchoAsync(stopEngine: true);
                    ShutdownApplication();
                    break;
            }
        }
        finally
        {
            _isExitDialogOpen = false;
        }
    }

    private void HandleUninstallCompleted()
    {
        if (_mainWindow is not null)
        {
            _mainWindow.Close();
            _mainWindow = null;
            _mainWindowVm = null;
        }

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

        NeedsFirstRunWizard = true;
        OpenFirstRunWizard();
    }

    private void ShutdownApplication()
    {
        if (_mainWindow is not null)
        {
            _mainWindow.Close();
            _mainWindow = null;
            _mainWindowVm = null;
        }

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
