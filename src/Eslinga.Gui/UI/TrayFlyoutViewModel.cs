using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Eslinga.Gui.Localization;
using Eslinga.Gui.Security;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Security;

namespace Eslinga.Gui.UI;

public sealed record BrowserPortTarget(int Port, string Url, string MenuLabel, bool IsLocal = false);

public sealed record FlyoutServiceItem(
    string ContainerId,
    string ContainerName,
    string PortsSummary,
    string CopyAddress,
    string? BrowserUrl,
    string OpenLabel,
    string CopyLabel,
    string OpenDropdownLabel = "Open ▾",
    IReadOnlyList<BrowserPortTarget>? BrowserTargets = null)
{
    public IReadOnlyList<BrowserPortTarget> ResolvedBrowserTargets => BrowserTargets ?? [];
    public bool HasBrowserUrl => ResolvedBrowserTargets.Count > 0 || !string.IsNullOrWhiteSpace(BrowserUrl);
    public bool HasSingleBrowserUrl => ResolvedBrowserTargets.Count == 1 || (ResolvedBrowserTargets.Count == 0 && !string.IsNullOrWhiteSpace(BrowserUrl));
    public bool HasMultipleBrowserUrls => ResolvedBrowserTargets.Count > 1;
}

/// <summary>
/// Reactive state and commands for Eslinga's tray icon and quick-access flyout.
/// </summary>
public sealed class TrayFlyoutViewModel : INotifyPropertyChanged
{
    private readonly ConfigStore _configStore;
    private readonly ConfigLoadResult _initialConfig;
    private readonly IElevationService _elevationService;
    private readonly IElevationRelauncher _elevationRelauncher;
    private readonly IDeElevatedProcessLauncher _deElevatedLauncher;
    private readonly IEslingaLogger _logger;
    private readonly Func<ConfigLoadResult, IDockerApiClient> _dockerClientFactory;
    private readonly Func<ILifecycleService> _lifecycleFactory;
    private readonly Func<IScheduledTaskService> _scheduledTaskFactory;
    private readonly Func<LanExposureConfig, IDockerApiClient, ILanExposureCoordinator>? _lanCoordinatorFactory;
    private readonly IGanchoIpcClient? _ganchoClient;
    private readonly Action<Action> _uiPost;
    private readonly Action<string>? _clipboardCopy;

    private ConfigLoadResult _config;
    private TrayEngineState _engineState = TrayEngineState.Stopped;
    private bool _isBusy;
    private bool _isGanchoConnected;
    private bool _autostartEnabled;
    private bool _lanExposureEnabled;
    private string _statusSubtitle = string.Empty;
    private string _countsSummary = "0/0 · 0 TCP · 0 UDP";
    private string? _statusBannerMessage;
    private string? _dockerVersion;
    private string? _lanAddress;
    private int _runningContainers;
    private int _totalContainers;
    private int _tcpCount;
    private int _udpCount;
    private bool _isConstructing;
    private ILanExposureCoordinator? _lanCoordinator;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? StateVisualChanged;
    public event Action? RequestExit;
    public event Action? RequestInteractiveExit;
    public event Action<string?>? RequestOpenWorkbench;

    public TrayFlyoutViewModel(
        ConfigLoadResult initialConfig,
        LocalizationService localization,
        IElevationService elevationService,
        IElevationRelauncher elevationRelauncher,
        IDeElevatedProcessLauncher deElevatedLauncher,
        IEslingaLogger logger,
        Func<ConfigLoadResult, IDockerApiClient> dockerClientFactory,
        Func<ILifecycleService> lifecycleFactory,
        Func<IScheduledTaskService> scheduledTaskFactory,
        Func<LanExposureConfig, IDockerApiClient, ILanExposureCoordinator>? lanCoordinatorFactory = null,
        ConfigStore? configStore = null,
        Action<Action>? uiPost = null,
        Action<string>? clipboardCopy = null,
        IGanchoIpcClient? ganchoClient = null)
    {
        _initialConfig = initialConfig ?? throw new ArgumentNullException(nameof(initialConfig));
        _config = initialConfig;
        L = localization ?? throw new ArgumentNullException(nameof(localization));
        _elevationService = elevationService ?? throw new ArgumentNullException(nameof(elevationService));
        _elevationRelauncher = elevationRelauncher ?? throw new ArgumentNullException(nameof(elevationRelauncher));
        _deElevatedLauncher = deElevatedLauncher ?? throw new ArgumentNullException(nameof(deElevatedLauncher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dockerClientFactory = dockerClientFactory ?? throw new ArgumentNullException(nameof(dockerClientFactory));
        _lifecycleFactory = lifecycleFactory ?? throw new ArgumentNullException(nameof(lifecycleFactory));
        _scheduledTaskFactory = scheduledTaskFactory ?? throw new ArgumentNullException(nameof(scheduledTaskFactory));
        _lanCoordinatorFactory = lanCoordinatorFactory;
        _ganchoClient = ganchoClient;
        _configStore = configStore ?? new ConfigStore();
        _uiPost = uiPost ?? (action => action());
        _clipboardCopy = clipboardCopy;

        _lanExposureEnabled = initialConfig.Config.LanExposure.Enabled;
        L.PropertyChanged += (_, _) => _uiPost(() => UpdateLocalizedPresentation(rebuildServices: true));
        _isConstructing = true;
        try
        {
            StateStore.Subscribe(new DelegateObserver<EngineStateSnapshot>(OnStateSnapshot));
        }
        finally
        {
            _isConstructing = false;
        }
    }

    public LocalizationService L { get; }
    public EngineStateStore StateStore { get; } = new();
    public IObservable<EngineStateSnapshot> StateObservable => StateStore;

    internal ConfigLoadResult CurrentConfig => _config;
    internal string? LanAddress => _lanAddress;
    internal ILanExposureCoordinator? ActiveLanCoordinator => _lanCoordinator;
    internal IGanchoIpcClient? GanchoClient => _ganchoClient;

    public bool IsGanchoConnected
    {
        get => _isGanchoConnected;
        private set
        {
            if (_isGanchoConnected == value) return;
            _isGanchoConnected = value;
            OnPropertyChanged();
        }
    }

    internal void UpdateConfigSnapshot(ConfigLoadResult updatedConfig)
    {
        _config = updatedConfig ?? throw new ArgumentNullException(nameof(updatedConfig));
        _uiPost(() =>
        {
            LanExposureEnabled = updatedConfig.Config.LanExposure.Enabled;
            UpdateLocalizedPresentation();
        });
    }

    internal bool RequestElevationForAction(string elevatedAction) => EnsureElevatedOrRelaunch(elevatedAction);

    internal void CopyText(string text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            _clipboardCopy?.Invoke(text);
        }
    }

    internal void ReportEngineUnavailable() => StateStore.PublishUnavailable();

    /// <summary>
    /// Shown strictly when the current process runs elevated via UAC.
    /// </summary>
    public bool ShowAdminBadge => _elevationService.IsElevated();

    public TrayEngineState EngineState
    {
        get => _engineState;
        private set
        {
            if (_engineState == value) return;
            _engineState = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsEngineRunning));
            OnPropertyChanged(nameof(CanStartEngine));
            OnPropertyChanged(nameof(CanStopEngine));
            OnPropertyChanged(nameof(ShowEmptyServicesMessage));
            UpdateLocalizedPresentation();
            StateVisualChanged?.Invoke();
        }
    }

    public bool IsEngineRunning => _engineState == TrayEngineState.Running;
    public bool CanStartEngine => !_isBusy && _engineState != TrayEngineState.Running;
    public bool CanStopEngine => !_isBusy && _engineState != TrayEngineState.Stopped;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanStartEngine));
            OnPropertyChanged(nameof(CanStopEngine));
        }
    }

    public bool AutostartEnabled
    {
        get => _autostartEnabled;
        private set
        {
            if (_autostartEnabled == value) return;
            _autostartEnabled = value;
            OnPropertyChanged();
        }
    }

    public bool LanExposureEnabled
    {
        get => _lanExposureEnabled;
        private set
        {
            if (_lanExposureEnabled == value) return;
            _lanExposureEnabled = value;
            OnPropertyChanged();
        }
    }

    public string StatusSubtitle
    {
        get => _statusSubtitle;
        private set
        {
            if (_statusSubtitle == value) return;
            _statusSubtitle = value;
            OnPropertyChanged();
        }
    }

    public string CountsSummary
    {
        get => _countsSummary;
        private set
        {
            if (_countsSummary == value) return;
            _countsSummary = value;
            OnPropertyChanged();
        }
    }

    public string? StatusBannerMessage
    {
        get => _statusBannerMessage;
        private set
        {
            if (_statusBannerMessage == value) return;
            _statusBannerMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasStatusBanner));
        }
    }

    public bool HasStatusBanner => !string.IsNullOrWhiteSpace(_statusBannerMessage);
    public bool ShowEmptyServicesMessage => Services.Count == 0;
    public string EmptyServicesText => IsEngineRunning ? L.NoExposedServices : L.EngineStoppedHint;

    public ObservableCollection<FlyoutServiceItem> Services { get; } = [];

    public void AttachLanCoordinator(ILanExposureCoordinator? coordinator)
    {
        if (_lanCoordinator is not null)
        {
            _lanCoordinator.SnapshotChanged -= OnLanSnapshotChanged;
        }

        _lanCoordinator = coordinator;
        if (_lanCoordinator is not null)
        {
            _lanCoordinator.SnapshotChanged += OnLanSnapshotChanged;
            ApplyLanSnapshot(_lanCoordinator.CurrentSnapshot);
        }
    }

    public async Task RefreshStateAsync(CancellationToken cancellationToken = default)
    {
        ReloadConfigSafely();

        GanchoStatusDto? ganchoStatus = null;
        if (_ganchoClient is not null)
        {
            try
            {
                GanchoResponse ganchoResponse = await _ganchoClient
                    .SendAsync(new GanchoRequest(GanchoCommands.Status, ConfigPath: _config.ConfigPath), TimeSpan.FromMilliseconds(900), cancellationToken)
                    .ConfigureAwait(false);
                if (ganchoResponse.Ok && ganchoResponse.Status is not null)
                {
                    ganchoStatus = ganchoResponse.Status;
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(LogChannel.App, "tray", $"Gancho status probe unavailable: {ex.Message}");
            }
        }

        _uiPost(() => IsGanchoConnected = ganchoStatus is not null);

        if (ganchoStatus is not null)
        {
            _uiPost(() =>
            {
                AutostartEnabled = ganchoStatus.AutostartEnabled;
                LanExposureEnabled = ganchoStatus.LanExposureEnabled;
            });
        }
        else
        {
            try
            {
                IScheduledTaskService taskService = _scheduledTaskFactory();
                ScheduledTaskState taskState = await taskService
                    .GetTaskStateAsync(_config.Config.StartupTask.Name, cancellationToken)
                    .ConfigureAwait(false);
                _uiPost(() => AutostartEnabled = taskState == ScheduledTaskState.Enabled);
            }
            catch (Exception ex)
            {
                _logger.Debug(LogChannel.App, "tray", $"Could not query scheduled task state: {ex.Message}");
            }
        }

        try
        {
            using IDockerApiClient docker = _dockerClientFactory(_config);
            DockerEngineStatus status = await docker.GetEngineStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!status.IsAvailable)
            {
                StateStore.PublishUnavailable();
                return;
            }

            IReadOnlyList<DockerContainerSummaryDto> containers = await docker
                .ListContainersAsync(all: true, cancellationToken)
                .ConfigureAwait(false);

            LanExposureSnapshot? lanSnapshot = ganchoStatus?.LanSnapshot?.ToSnapshot() ?? _lanCoordinator?.CurrentSnapshot;
            if (lanSnapshot is null && _lanCoordinatorFactory is not null && _config.Config.LanExposure.Enabled && ShowAdminBadge)
            {
                await using ILanExposureCoordinator tempCoord = _lanCoordinatorFactory(_config.Config.LanExposure, docker);
                lanSnapshot = await tempCoord.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
            }

            int tcpCount = lanSnapshot?.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Tcp && b.Status == LanPortBindingStatus.Active)
                ?? EngineStateStore.CountDeclaredLanPorts(containers, "tcp");
            int udpCount = lanSnapshot?.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Udp && b.Status == LanPortBindingStatus.Active)
                ?? EngineStateStore.CountDeclaredLanPorts(containers, "udp");
            bool hasPortIssues = lanSnapshot?.Bindings.Any(static b => b.Status != LanPortBindingStatus.Active) == true;

            StateStore.Publish(new EngineStateSnapshot(
                EngineState: hasPortIssues ? TrayEngineState.Warning : TrayEngineState.Running,
                DockerVersion: status.DockerVersion,
                LanAddress: lanSnapshot?.ListenAddress ?? ganchoStatus?.LanAddress ?? _lanAddress,
                Containers: containers,
                LanSnapshot: lanSnapshot,
                RunningContainers: status.ContainersRunning,
                TotalContainers: status.ContainersTotal,
                TcpCount: tcpCount,
                UdpCount: udpCount,
                UpdatedAtUtc: DateTimeOffset.UtcNow));
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on shutdown.
        }
        catch (Exception ex)
        {
            _logger.Debug(LogChannel.App, "tray", $"Engine refresh failed: {ex.Message}");
            StateStore.PublishUnavailable();
        }
    }

    public Task StartEngineAsync(CancellationToken cancellationToken = default)
        => RunElevatedEngineCommandAsync("start", new GanchoRequest(GanchoCommands.Start, ConfigPath: _config.ConfigPath), async () =>
        {
            StartResult result = await _lifecycleFactory()
                .StartAsync(_config, new StartOptions(NonInteractive: true), progress: null, cancellationToken)
                .ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.Message);
            }

            _lanAddress = result.WindowsHostAddress ?? _lanAddress;
        }, cancellationToken);

    public Task StopEngineAsync(CancellationToken cancellationToken = default)
        => RunElevatedEngineCommandAsync("stop", new GanchoRequest(GanchoCommands.Stop, Force: false, ConfigPath: _config.ConfigPath), async () =>
        {
            StopResult result = await _lifecycleFactory()
                .StopAsync(_config, new StopOptions(Force: false), progress: null, cancellationToken)
                .ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.Message);
            }
        }, cancellationToken);

    public Task RestartEngineAsync(CancellationToken cancellationToken = default)
        => RunElevatedEngineCommandAsync("restart", new GanchoRequest(GanchoCommands.Restart, Force: false, ConfigPath: _config.ConfigPath), async () =>
        {
            RestartResult result = await _lifecycleFactory()
                .RestartAsync(_config, new RestartOptions(Force: false), progress: null, cancellationToken)
                .ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.Message);
            }

            _lanAddress = result.StartResult?.WindowsHostAddress ?? _lanAddress;
        }, cancellationToken);

    public async Task ToggleAutostartAsync(bool desired, CancellationToken cancellationToken = default)
    {
        if (await TryRunViaGanchoAsync(
                new GanchoRequest(GanchoCommands.ToggleAutostart, BoolArg: desired, ConfigPath: _config.ConfigPath),
                () =>
                {
                    AutostartEnabled = desired;
                    StatusBannerMessage = L.StatusAutostartUpdated(desired);
                },
                cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (!EnsureElevatedOrRelaunch(desired ? "enable-autostart" : "disable-autostart"))
        {
            _uiPost(() => OnPropertyChanged(nameof(AutostartEnabled)));
            return;
        }

        IsBusy = true;
        StatusBannerMessage = null;
        try
        {
            IScheduledTaskService taskService = _scheduledTaskFactory();
            ScheduledTaskActionResult result = desired
                ? await taskService.EnableAsync(_config, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await taskService.DisableAsync(_config, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.Message);
            }

            _uiPost(() =>
            {
                AutostartEnabled = desired;
                StatusBannerMessage = L.StatusAutostartUpdated(desired);
            });
        }
        catch (Exception ex)
        {
            _logger.Error(LogChannel.App, "tray", ex.Message);
            _uiPost(() =>
            {
                OnPropertyChanged(nameof(AutostartEnabled));
                StatusBannerMessage = L.StatusOperationFailed(ex.Message);
            });
        }
        finally
        {
            _uiPost(() => IsBusy = false);
        }
    }

    public async Task ToggleLanExposureAsync(bool desired, CancellationToken cancellationToken = default)
    {
        if (await TryRunViaGanchoAsync(
                new GanchoRequest(GanchoCommands.ToggleLan, BoolArg: desired, ConfigPath: _config.ConfigPath),
                () =>
                {
                    LanExposureEnabled = desired;
                    StatusBannerMessage = L.StatusLanUpdated(desired);
                },
                cancellationToken).ConfigureAwait(false))
        {
            await RefreshStateAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!EnsureElevatedOrRelaunch(desired ? "enable-lan" : "disable-lan"))
        {
            _uiPost(() => OnPropertyChanged(nameof(LanExposureEnabled)));
            return;
        }

        IsBusy = true;
        StatusBannerMessage = null;
        try
        {
            ReloadConfigSafely();
            EslingaConfig updated = CloneWithLanEnabled(_config.Config, desired);
            if (File.Exists(_config.ConfigPath))
            {
                await _configStore.SaveAtomicAsync(_config.ConfigPath, updated, cancellationToken).ConfigureAwait(false);
                ReloadConfigSafely();
            }

            if (_lanCoordinator is not null)
            {
                if (desired)
                {
                    await _lanCoordinator.StartAsync(cancellationToken).ConfigureAwait(false);
                    await _lanCoordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _lanCoordinator.ClearAsync(cancellationToken).ConfigureAwait(false);
                    await _lanCoordinator.StopAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            _uiPost(() =>
            {
                LanExposureEnabled = desired;
                StatusBannerMessage = L.StatusLanUpdated(desired);
            });

            await RefreshStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(LogChannel.Expose, "tray", ex.Message);
            _uiPost(() =>
            {
                OnPropertyChanged(nameof(LanExposureEnabled));
                StatusBannerMessage = L.StatusOperationFailed(ex.Message);
            });
        }
        finally
        {
            _uiPost(() => IsBusy = false);
        }
    }

    public async Task ExecuteElevatedStartupActionAsync(string action, CancellationToken cancellationToken = default)
    {
        switch (action.Trim().ToLowerInvariant())
        {
            case "start":
                await StartEngineAsync(cancellationToken).ConfigureAwait(false);
                break;
            case "stop":
                await StopEngineAsync(cancellationToken).ConfigureAwait(false);
                break;
            case "restart":
                await RestartEngineAsync(cancellationToken).ConfigureAwait(false);
                break;
            case "enable-autostart":
                await ToggleAutostartAsync(true, cancellationToken).ConfigureAwait(false);
                break;
            case "disable-autostart":
                await ToggleAutostartAsync(false, cancellationToken).ConfigureAwait(false);
                break;
            case "enable-lan":
                await ToggleLanExposureAsync(true, cancellationToken).ConfigureAwait(false);
                break;
            case "disable-lan":
                await ToggleLanExposureAsync(false, cancellationToken).ConfigureAwait(false);
                break;
            case "lan-resync":
                _uiPost(() => OpenFullWindow("lan"));
                if (_lanCoordinator is not null)
                {
                    await _lanCoordinator.StartAsync(cancellationToken).ConfigureAwait(false);
                    await _lanCoordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
                    await RefreshStateAsync(cancellationToken).ConfigureAwait(false);
                }
                break;
            case "lan-clear":
                _uiPost(() => OpenFullWindow("lan"));
                if (_lanCoordinator is not null)
                {
                    await _lanCoordinator.ClearAsync(cancellationToken).ConfigureAwait(false);
                    await RefreshStateAsync(cancellationToken).ConfigureAwait(false);
                }
                break;
            case "open-engine":
                _uiPost(() => OpenFullWindow("engine"));
                break;
            case "open-lan":
                _uiPost(() => OpenFullWindow("lan"));
                break;
            case "open-containers":
                _uiPost(() => OpenFullWindow("containers"));
                break;
        }
    }

    public void OpenServiceInBrowser(FlyoutServiceItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.BrowserUrl))
        {
            return;
        }

        OpenUrl(item.BrowserUrl);
    }

    public void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            _deElevatedLauncher.LaunchUrl(url);
        }
        catch (Exception ex)
        {
            _logger.Warning(LogChannel.App, "tray", ex.Message);
            StatusBannerMessage = L.StatusOperationFailed(ex.Message);
        }
    }

    public void CopyServiceAddress(FlyoutServiceItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.CopyAddress))
        {
            return;
        }

        _clipboardCopy?.Invoke(item.CopyAddress);
        StatusBannerMessage = L.StatusCopied(item.CopyAddress);
    }

    public void OpenFullWindow(string? initialTab = null)
    {
        if (RequestOpenWorkbench is not null)
        {
            RequestOpenWorkbench.Invoke(initialTab);
            return;
        }

        StatusBannerMessage = L.StatusWorkbenchPending;
    }

    public void ExitApplication()
    {
        if (RequestInteractiveExit is not null)
        {
            RequestInteractiveExit.Invoke();
            return;
        }

        RequestExit?.Invoke();
    }

    public async Task ShutdownGanchoAsync(bool stopEngine, CancellationToken cancellationToken = default)
    {
        if (_ganchoClient is not null && await _ganchoClient.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            _uiPost(() => { IsBusy = true; StatusBannerMessage = null; });
            if (stopEngine)
            {
                StateStore.PublishTransitioning();
            }

            try
            {
                GanchoResponse resp = await _ganchoClient
                    .SendAsync(new GanchoRequest(GanchoCommands.Shutdown, BoolArg: stopEngine, ConfigPath: _config.ConfigPath), TimeSpan.FromMinutes(2), cancellationToken)
                    .ConfigureAwait(false);
                if (!resp.Ok)
                {
                    _uiPost(() => StatusBannerMessage = L.StatusOperationFailed(resp.Message ?? "Shutdown failed."));
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(LogChannel.App, "tray", $"Gancho shutdown request failed: {ex.Message}");
            }
            finally
            {
                _uiPost(() => IsBusy = false);
            }

            return;
        }

        if (stopEngine)
        {
            await StopEngineAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryEnsureGanchoAvailableAsync(CancellationToken cancellationToken)
    {
        if (_ganchoClient is null)
        {
            return false;
        }

        if (await _ganchoClient.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            _uiPost(() => IsGanchoConnected = true);
            return true;
        }

        if (_elevationService.IsElevated())
        {
            return false;
        }

        ElevationRelaunchResult launch = _elevationRelauncher.TryLaunchGanchoElevated(
            _config.LoadedFromUserFile ? _config.ConfigPath : null);
        if (launch.Status == ElevationRelaunchStatus.Cancelled)
        {
            _uiPost(() => StatusBannerMessage = L.StatusUacCancelled);
            return false;
        }

        if (launch.Status != ElevationRelaunchStatus.Launched)
        {
            return false;
        }

        for (int attempt = 0; attempt < 25; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _ganchoClient.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            {
                _uiPost(() => IsGanchoConnected = true);
                return true;
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<bool> TryRunViaGanchoAsync(
        GanchoRequest request,
        Action? onSuccessUi = null,
        CancellationToken cancellationToken = default)
    {
        if (!await TryEnsureGanchoAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        _uiPost(() =>
        {
            IsBusy = true;
            StatusBannerMessage = null;
        });

        try
        {
            GanchoResponse response = await _ganchoClient!
                .SendAsync(request, TimeSpan.FromMinutes(3), cancellationToken)
                .ConfigureAwait(false);
            if (!response.Ok)
            {
                throw new InvalidOperationException(response.Message ?? $"Gancho rejected command '{request.Command}'.");
            }

            if (onSuccessUi is not null)
            {
                _uiPost(onSuccessUi);
            }

            _uiPost(() => IsGanchoConnected = true);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(LogChannel.App, "tray", ex.Message);
            _uiPost(() => StatusBannerMessage = L.StatusOperationFailed(ex.Message));
            return true;
        }
        finally
        {
            _uiPost(() => IsBusy = false);
        }
    }

    private async Task RunElevatedEngineCommandAsync(
        string actionName,
        GanchoRequest ganchoRequest,
        Func<Task> operation,
        CancellationToken cancellationToken)
    {
        if (await TryEnsureGanchoAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            _uiPost(() =>
            {
                IsBusy = true;
                StatusBannerMessage = null;
            });
            StateStore.PublishTransitioning();

            try
            {
                GanchoResponse response = await _ganchoClient!
                    .SendAsync(ganchoRequest, TimeSpan.FromMinutes(3), cancellationToken)
                    .ConfigureAwait(false);
                if (!response.Ok)
                {
                    throw new InvalidOperationException(response.Message ?? $"Gancho command '{actionName}' failed.");
                }

                await RefreshStateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error(LogChannel.Start, "tray", ex.Message);
                _uiPost(() => StatusBannerMessage = L.StatusOperationFailed(ex.Message));
                StateStore.PublishWarning();
            }
            finally
            {
                _uiPost(() => IsBusy = false);
            }

            return;
        }

        if (string.Equals(StatusBannerMessage, L.StatusUacCancelled, StringComparison.Ordinal))
        {
            return;
        }

        if (!EnsureElevatedOrRelaunch(actionName))
        {
            return;
        }

        IsBusy = true;
        StatusBannerMessage = null;
        StateStore.PublishTransitioning();

        try
        {
            ReloadConfigSafely();
            await operation().ConfigureAwait(false);
            await RefreshStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(LogChannel.Start, "tray", ex.Message);
            _uiPost(() => StatusBannerMessage = L.StatusOperationFailed(ex.Message));
            StateStore.PublishWarning();
        }
        finally
        {
            _uiPost(() => IsBusy = false);
        }
    }

    private bool EnsureElevatedOrRelaunch(string elevatedAction)
    {
        if (_elevationService.IsElevated())
        {
            return true;
        }

        ElevationRelaunchResult relaunch = _elevationRelauncher.TryRelaunchElevated(
            elevatedAction,
            _config.LoadedFromUserFile ? _config.ConfigPath : null);

        if (relaunch.Status == ElevationRelaunchStatus.Launched)
        {
            _uiPost(() => RequestExit?.Invoke());
            return false;
        }

        _uiPost(() =>
        {
            StatusBannerMessage = relaunch.Status == ElevationRelaunchStatus.Cancelled
                ? L.StatusUacCancelled
                : L.StatusUacFailed;
        });

        return false;
    }

    private void OnLanSnapshotChanged(LanExposureSnapshot snapshot)
        => ApplyLanSnapshot(snapshot);

    private void ApplyLanSnapshot(LanExposureSnapshot snapshot)
    {
        int tcpCount = snapshot.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Tcp && b.Status == LanPortBindingStatus.Active);
        int udpCount = snapshot.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Udp && b.Status == LanPortBindingStatus.Active);
        bool hasPortIssues = snapshot.Bindings.Any(static b => b.Status != LanPortBindingStatus.Active);
        StateStore.PublishLanSnapshot(snapshot, tcpCount, udpCount, hasPortIssues);
    }

    private void OnStateSnapshot(EngineStateSnapshot snapshot)
    {
        if (_isConstructing)
        {
            ApplySnapshot(snapshot);
            return;
        }

        _uiPost(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(EngineStateSnapshot snapshot)
    {
        _dockerVersion = snapshot.DockerVersion;
        _lanAddress = snapshot.EngineState == TrayEngineState.Stopped
            ? null
            : snapshot.LanAddress ?? _lanAddress;
        _runningContainers = snapshot.RunningContainers;
        _totalContainers = snapshot.TotalContainers;
        _tcpCount = snapshot.TcpCount;
        _udpCount = snapshot.UdpCount;

        List<FlyoutServiceItem> nextServices = snapshot.Containers.Count > 0
            ? BuildServiceItems(snapshot.Containers, snapshot.LanSnapshot)
            : [];

        Services.Clear();
        foreach (FlyoutServiceItem item in nextServices)
        {
            Services.Add(item);
        }

        EngineState = snapshot.EngineState;
        OnPropertyChanged(nameof(ShowEmptyServicesMessage));
        UpdateLocalizedPresentation();
    }

    private void ReloadConfigSafely()
    {
        try
        {
            _config = _configStore.LoadOrDefault(_initialConfig.ConfigPath);
            _lanExposureEnabled = _config.Config.LanExposure.Enabled;
            OnPropertyChanged(nameof(LanExposureEnabled));
        }
        catch
        {
            // Keep last valid config snapshot if user file is momentarily invalid.
        }
    }

    private void UpdateLocalizedPresentation(bool rebuildServices = false)
    {
        string stateLabel = _engineState switch
        {
            TrayEngineState.Running => L.StateRunning,
            TrayEngineState.Transitioning => L.StateTransitioning,
            TrayEngineState.Warning => L.StateWarning,
            _ => L.StateStopped
        };

        List<string> parts = [stateLabel];
        if (!string.IsNullOrWhiteSpace(_lanAddress) && _engineState != TrayEngineState.Stopped)
        {
            parts.Add(_lanAddress);
        }

        if (!string.IsNullOrWhiteSpace(_dockerVersion) && _engineState != TrayEngineState.Stopped)
        {
            parts.Add($"Docker {_dockerVersion}");
        }

        StatusSubtitle = string.Join(" · ", parts);
        CountsSummary = L.FormatCounts(_runningContainers, _totalContainers, _tcpCount, _udpCount);

        if (rebuildServices && StateStore.Current.Containers.Count > 0)
        {
            List<FlyoutServiceItem> rebuilt = BuildServiceItems(StateStore.Current.Containers, StateStore.Current.LanSnapshot);
            Services.Clear();
            foreach (FlyoutServiceItem item in rebuilt)
            {
                Services.Add(item);
            }
        }
        else
        {
            for (int i = 0; i < Services.Count; i++)
            {
                FlyoutServiceItem existing = Services[i];
                IReadOnlyList<BrowserPortTarget>? updatedTargets = existing.BrowserTargets?
                    .Select(t => t with { MenuLabel = L.FormatOpenScopedPortItem(t.Port, t.IsLocal) })
                    .ToList();

                Services[i] = existing with
                {
                    OpenLabel = L.OpenButton,
                    OpenDropdownLabel = L.OpenDropdownButton,
                    CopyLabel = L.CopyButton,
                    BrowserTargets = updatedTargets
                };
            }
        }

        OnPropertyChanged(nameof(EmptyServicesText));
        OnPropertyChanged(nameof(ShowAdminBadge));
    }

    private List<FlyoutServiceItem> BuildServiceItems(
        IReadOnlyList<DockerContainerSummaryDto> containers,
        LanExposureSnapshot? lanSnapshot)
    {
        string? hostIp = lanSnapshot?.ListenAddress ?? _lanAddress;
        List<FlyoutServiceItem> items = [];

        foreach (DockerContainerSummaryDto c in containers.Where(static c => c.IsRunning))
        {
            List<(DockerPortDto Port, string Protocol, ResolvedPortEndpoint Endpoint)> publishedPorts = [];
            HashSet<(int PublicPort, string Protocol, PortBindScope Scope, string HostPort)> seenPublished = [];

            foreach (DockerPortDto p in (c.Ports ?? []).OrderBy(static p => p.PublicPort ?? 0))
            {
                if (p.PublicPort is not (>= 1 and <= 65535))
                {
                    continue;
                }

                string proto = string.IsNullOrWhiteSpace(p.Type) ? "tcp" : p.Type.Trim().ToLowerInvariant();
                ResolvedPortEndpoint endpoint = PortEndpointClassifier.ResolveEndpoint(p.Ip, p.PublicPort.Value, hostIp);
                if (seenPublished.Add((p.PublicPort.Value, proto, endpoint.Scope, endpoint.HostPort)))
                {
                    publishedPorts.Add((p, proto, endpoint));
                }
            }

            if (publishedPorts.Count == 0)
            {
                continue;
            }

            publishedPorts.Sort(static (a, b) =>
            {
                int cmp = a.Port.PublicPort!.Value.CompareTo(b.Port.PublicPort!.Value);
                if (cmp != 0) return cmp;
                cmp = string.Compare(a.Protocol, b.Protocol, StringComparison.Ordinal);
                return cmp != 0 ? cmp : a.Endpoint.Scope.CompareTo(b.Endpoint.Scope);
            });

            string summary = string.Join(" · ", publishedPorts
                .DistinctBy(static x => (x.Port.PublicPort, x.Protocol, x.Endpoint.Scope))
                .Select(x => x.Endpoint.Scope == PortBindScope.Local
                    ? $"{x.Port.PublicPort}/{x.Protocol} ({L.PortScopeLocal})"
                    : $"{x.Port.PublicPort}/{x.Protocol}"));

            List<BrowserPortTarget> browserTargets = [];
            HashSet<string> seenTargetUrls = new(StringComparer.OrdinalIgnoreCase);
            string? firstCandidateHostPort = null;

            foreach ((DockerPortDto portDto, string proto, ResolvedPortEndpoint endpoint) in publishedPorts)
            {
                int publicPort = portDto.PublicPort!.Value;
                if (!PortEndpointClassifier.IsHttpBrowserCandidate(portDto.PrivatePort, publicPort, proto))
                {
                    continue;
                }

                firstCandidateHostPort ??= endpoint.HostPort;
                string url = $"http://{endpoint.HostPort}";
                if (seenTargetUrls.Add(url))
                {
                    bool isLocal = endpoint.Scope == PortBindScope.Local;
                    browserTargets.Add(new BrowserPortTarget(
                        publicPort,
                        url,
                        L.FormatOpenScopedPortItem(publicPort, isLocal),
                        IsLocal: isLocal));
                }
            }

            string copyAddress = firstCandidateHostPort ?? publishedPorts[0].Endpoint.HostPort;
            string? browserUrl = browserTargets.Count > 0 ? browserTargets[0].Url : null;

            items.Add(new FlyoutServiceItem(
                c.Id,
                c.DisplayName,
                summary,
                copyAddress,
                browserUrl,
                L.OpenButton,
                L.CopyButton,
                L.OpenDropdownButton,
                browserTargets));
        }

        return items;
    }

    private static EslingaConfig CloneWithLanEnabled(EslingaConfig current, bool enabled)
    {
        return new EslingaConfig
        {
            SchemaVersion = current.SchemaVersion,
            DistributionName = current.DistributionName,
            Paths = current.Paths,
            Storage = current.Storage,
            StartupTask = current.StartupTask,
            LanExposure = new LanExposureConfig
            {
                Enabled = enabled,
                TaskName = current.LanExposure.TaskName,
                RuleNamePrefix = current.LanExposure.RuleNamePrefix,
                FirewallProfile = current.LanExposure.FirewallProfile
            },
            WindowsCli = current.WindowsCli,
            Tls = current.Tls,
            Alpine = current.Alpine
        };
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
