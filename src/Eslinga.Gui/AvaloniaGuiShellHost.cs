using Avalonia;
using Avalonia.Threading;
using Eslinga.Gui.Localization;
using Eslinga.Gui.Security;
using Eslinga.Gui.UI;
using Eslinga.Gui.UI.Workbench;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Processes;
using Eslinga.Core.Security;

namespace Eslinga.Gui;

/// <summary>
/// Avalonia resident system-tray shell host managing background Docker event watching and LAN forwarding.
/// </summary>
internal sealed class AvaloniaGuiShellHost
{
    private readonly ConfigLoadResult _config;
    private readonly IEslingaLogger _logger;
    private readonly IElevationService _elevationService;
    private readonly string? _initialElevatedAction;
    private readonly bool _startInTray;

    private Action? _activateHandler;
    private Action? _shutdownHandler;

    public AvaloniaGuiShellHost(
        ConfigLoadResult config,
        IEslingaLogger logger,
        IElevationService elevationService,
        string? initialElevatedAction = null,
        bool startInTray = false)
    {
        _config = config;
        _logger = logger;
        _elevationService = elevationService;
        _initialElevatedAction = initialElevatedAction;
        _startInTray = startInTray;
    }

    public void NotifyActivate() => _activateHandler?.Invoke();

    public void RequestShutdown() => _shutdownHandler?.Invoke();

    public int Run()
    {
        LocalizationService localization = new(AppLanguagePreference.Auto);
        ProcessRunner processRunner = new();
        WslManager wsl = new(processRunner);
        VhdxManager vhdx = new(wsl, processRunner);
        HostNetworkResolver networkResolver = new(wsl);
        EnvironmentVariableService envService = new();
        FirewallManager firewall = new(_logger);
        LegacyLanCleanup legacyCleanup = new(processRunner, firewall, _logger);
        ScheduledTaskService scheduledTask = new(processRunner, wsl, _elevationService, _logger);
        ElevationRelauncher relauncher = new();
        DeElevatedProcessLauncher deElevatedLauncher = new(_elevationService);

        IDockerApiClient CreateDockerClient(ConfigLoadResult cfg)
        {
            DockerClientOptions opts = DockerClientOptions.FromConfig(cfg.Config, cfg.Paths);
            return new DockerApiClient(opts, _logger);
        }

        GanchoIpcClient ganchoClient = new();
        bool ganchoRunning = ganchoClient.IsAvailableAsync().GetAwaiter().GetResult();

        ILanExposureCoordinator? activeLanCoordinator = null;
        IDockerApiClient? backgroundDockerClient = null;
        if (!ganchoRunning && _elevationService.IsElevated() && _config.Config.LanExposure.Enabled)
        {
            try
            {
                backgroundDockerClient = CreateDockerClient(_config);
                HostNetworkMonitor networkMonitor = new();
                activeLanCoordinator = new LanExposureCoordinator(
                    _config.Config.LanExposure,
                    backgroundDockerClient,
                    firewall,
                    networkMonitor,
                    legacyCleanup,
                    logger: _logger,
                    udpTargetAddressResolver: ct => wsl.GetDistroIpv4AddressAsync(_config.Config.DistributionName, ct));
            }
            catch (Exception ex)
            {
                _logger.Warning(LogChannel.Expose, "tray", $"Background LAN coordinator deferred: {ex.Message}");
            }
        }

        ILanExposureBridge lanBridge = new NativeLanExposureBridge(legacyCleanup, activeLanCoordinator, _logger);
        LifecycleService lifecycle = new(wsl, vhdx, networkResolver, envService, lanBridge, processRunner, _logger);

        ConfigStore configStore = new();
        TrayFlyoutViewModel viewModel = new(
            initialConfig: _config,
            localization: localization,
            elevationService: _elevationService,
            elevationRelauncher: relauncher,
            deElevatedLauncher: deElevatedLauncher,
            logger: _logger,
            dockerClientFactory: CreateDockerClient,
            lifecycleFactory: () => lifecycle,
            scheduledTaskFactory: () => scheduledTask,
            lanCoordinatorFactory: (lanCfg, docker) => new LanExposureCoordinator(
                lanCfg,
                docker,
                firewall,
                new HostNetworkMonitor(),
                legacyCleanup,
                logger: _logger,
                udpTargetAddressResolver: ct => wsl.GetDistroIpv4AddressAsync(_config.Config.DistributionName, ct)),
            configStore: configStore,
            uiPost: PostToUi,
            clipboardCopy: App.CopyToClipboard,
            ganchoClient: ganchoClient);

        viewModel.AttachLanCoordinator(activeLanCoordinator);

        CertificateService certificates = new(wsl, processRunner, _elevationService);
        HttpAlpineReleaseClient alpineClient = new();
        InstallService installService = new(
            configStore,
            wsl,
            vhdx,
            certificates,
            envService,
            scheduledTask,
            lifecycle,
            alpineClient,
            processRunner,
            _elevationService,
            _logger);
        MaintenanceService maintenanceService = new(
            wsl,
            vhdx,
            lifecycle,
            scheduledTask,
            lanBridge,
            envService,
            _logger);

        using CancellationTokenSource backgroundCts = new();
        Task? eventWatchTask = null;

        App.StartupViewModel = viewModel;
        App.StartInTray = _startInTray;
        App.NeedsFirstRunWizard = !_config.LoadedFromUserFile;
        App.FirstRunWizardFactory = () => new FirstRunWizardViewModel(
            configStore,
            installService,
            PostToUi,
            elevationService: _elevationService,
            elevationRelauncher: relauncher,
            ganchoClient: ganchoClient);
        App.WorkbenchFactory = () =>
        {
            ContainersViewModel containersVm = new(
                viewModel,
                () => viewModel.CurrentConfig,
                CreateDockerClient,
                deElevatedLauncher,
                _logger,
                PostToUi);
            LanPortsViewModel lanPortsVm = new(
                viewModel,
                () => viewModel.CurrentConfig,
                CreateDockerClient,
                deElevatedLauncher,
                _logger,
                PostToUi);
            EngineMaintenanceViewModel maintenanceVm = new(
                viewModel,
                () => viewModel.CurrentConfig,
                CreateDockerClient,
                installService,
                maintenanceService,
                _logger,
                PostToUi);
            SettingsViewModel settingsVm = new(
                viewModel,
                configStore,
                themeIndex => PostToUi(() => App.ApplyThemeVariant(themeIndex)),
                PostToUi);

            return new WorkbenchViewModel(
                viewModel,
                containersVm,
                lanPortsVm,
                maintenanceVm,
                settingsVm,
                PostToUi);
        };
        App.OnRegisterActivateHandler = handler => _activateHandler = handler;
        App.OnRegisterShutdownHandler = handler => _shutdownHandler = handler;
        App.OnStartupReady = () =>
        {
            _logger.Info(LogChannel.App, "tray", "Eslinga tray shell started.");
            _ = Task.Run(async () =>
            {
                if (activeLanCoordinator is not null)
                {
                    try
                    {
                        await activeLanCoordinator.StartAsync(backgroundCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning(LogChannel.Expose, "tray", $"Could not start LAN coordinator: {ex.Message}");
                    }
                }

                await viewModel.RefreshStateAsync(backgroundCts.Token).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(_initialElevatedAction))
                {
                    await viewModel.ExecuteElevatedStartupActionAsync(_initialElevatedAction, backgroundCts.Token)
                        .ConfigureAwait(false);
                }

                eventWatchTask = WatchDockerEventsAsync(CreateDockerClient, viewModel, backgroundCts.Token);
            });
        };

        try
        {
            return AppBuilder.Configure<App>()
                .UseWin32()
                .UseSkia()
                .StartWithClassicDesktopLifetime([]);
        }
        finally
        {
            backgroundCts.Cancel();
            if (eventWatchTask is not null)
            {
                try { eventWatchTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            }

            if (activeLanCoordinator is not null)
            {
                try { activeLanCoordinator.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
            }

            backgroundDockerClient?.Dispose();
        }
    }

    private static void PostToUi(Action action)
    {
        if (Application.Current is null)
        {
            action();
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private async Task WatchDockerEventsAsync(
        Func<ConfigLoadResult, IDockerApiClient> dockerClientFactory,
        TrayFlyoutViewModel viewModel,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using IDockerApiClient client = dockerClientFactory(_config);
                DockerEventStream stream = new(client, _logger);
                stream.ConnectionStateChanged += state =>
                {
                    if (state is DockerConnectionState.Connected or DockerConnectionState.Disconnected)
                    {
                        _ = viewModel.RefreshStateAsync(cancellationToken);
                    }
                };

                await foreach (DockerEventDto _ in stream.WatchAsync(DockerApiClient.DefaultContainerEventActions, cancellationToken)
                    .ConfigureAwait(false))
                {
                    await viewModel.RefreshStateAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Debug(LogChannel.App, "tray", $"Event watch loop waiting: {ex.Message}");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
