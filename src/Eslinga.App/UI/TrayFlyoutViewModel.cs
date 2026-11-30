using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Eslinga.App.Localization;
using Eslinga.App.Security;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Security;

namespace Eslinga.App.UI;

public sealed record BrowserPortTarget(int Port, string Url, string MenuLabel);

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
    private readonly Action<Action> _uiPost;
    private readonly Action<string>? _clipboardCopy;

    private ConfigLoadResult _config;
    private TrayEngineState _engineState = TrayEngineState.Stopped;
    private bool _isBusy;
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
    private ILanExposureCoordinator? _lanCoordinator;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? StateVisualChanged;
    public event Action? RequestExit;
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
        Action<string>? clipboardCopy = null)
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
        _configStore = configStore ?? new ConfigStore();
        _uiPost = uiPost ?? (action => action());
        _clipboardCopy = clipboardCopy;

        _lanExposureEnabled = initialConfig.Config.LanExposure.Enabled;
        L.PropertyChanged += (_, _) => _uiPost(UpdateLocalizedPresentation);
        UpdateLocalizedPresentation();
    }

    public LocalizationService L { get; }

    internal ConfigLoadResult CurrentConfig => _config;
    internal string? LanAddress => _lanAddress;
    internal ILanExposureCoordinator? ActiveLanCoordinator => _lanCoordinator;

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

    internal void ReportEngineUnavailable()
    {
        _uiPost(() =>
        {
            _dockerVersion = null;
            _runningContainers = 0;
            _totalContainers = 0;
            _tcpCount = 0;
            _udpCount = 0;
            Services.Clear();
            EngineState = TrayEngineState.Stopped;
            OnPropertyChanged(nameof(ShowEmptyServicesMessage));
            UpdateLocalizedPresentation();
        });
    }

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

        try
        {
            using IDockerApiClient docker = _dockerClientFactory(_config);
            DockerEngineStatus status = await docker.GetEngineStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!status.IsAvailable)
            {
                _uiPost(() =>
                {
                    _dockerVersion = null;
                    _runningContainers = 0;
                    _totalContainers = 0;
                    Services.Clear();
                    _tcpCount = 0;
                    _udpCount = 0;
                    EngineState = TrayEngineState.Stopped;
                    OnPropertyChanged(nameof(ShowEmptyServicesMessage));
                });
                return;
            }

            IReadOnlyList<DockerContainerSummaryDto> containers = await docker
                .ListContainersAsync(all: true, cancellationToken)
                .ConfigureAwait(false);

            LanExposureSnapshot? lanSnapshot = _lanCoordinator?.CurrentSnapshot;
            if (lanSnapshot is null && _lanCoordinatorFactory is not null && _config.Config.LanExposure.Enabled && ShowAdminBadge)
            {
                await using ILanExposureCoordinator tempCoord = _lanCoordinatorFactory(_config.Config.LanExposure, docker);
                lanSnapshot = await tempCoord.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
            }

            List<FlyoutServiceItem> nextServices = BuildServiceItems(containers, lanSnapshot);
            int tcpCount = lanSnapshot?.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Tcp && b.Status == LanPortBindingStatus.Active)
                ?? CountDeclaredLanPorts(containers, "tcp");
            int udpCount = lanSnapshot?.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Udp && b.Status == LanPortBindingStatus.Active)
                ?? CountDeclaredLanPorts(containers, "udp");
            bool hasPortIssues = lanSnapshot?.Bindings.Any(static b => b.Status != LanPortBindingStatus.Active) == true;

            _uiPost(() =>
            {
                _dockerVersion = status.DockerVersion;
                _lanAddress = lanSnapshot?.ListenAddress ?? _lanAddress;
                _runningContainers = status.ContainersRunning;
                _totalContainers = status.ContainersTotal;
                _tcpCount = tcpCount;
                _udpCount = udpCount;

                Services.Clear();
                foreach (FlyoutServiceItem item in nextServices)
                {
                    Services.Add(item);
                }

                EngineState = hasPortIssues ? TrayEngineState.Warning : TrayEngineState.Running;
                OnPropertyChanged(nameof(ShowEmptyServicesMessage));
                UpdateLocalizedPresentation();
            });
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on shutdown.
        }
        catch (Exception ex)
        {
            _logger.Debug(LogChannel.App, "tray", $"Engine refresh failed: {ex.Message}");
            _uiPost(() =>
            {
                _dockerVersion = null;
                Services.Clear();
                EngineState = TrayEngineState.Stopped;
                OnPropertyChanged(nameof(ShowEmptyServicesMessage));
            });
        }
    }

    public Task StartEngineAsync(CancellationToken cancellationToken = default)
        => RunElevatedEngineCommandAsync("start", async () =>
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
        => RunElevatedEngineCommandAsync("stop", async () =>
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
        => RunElevatedEngineCommandAsync("restart", async () =>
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

    public void ExitApplication() => RequestExit?.Invoke();

    private async Task RunElevatedEngineCommandAsync(string actionName, Func<Task> operation, CancellationToken cancellationToken)
    {
        if (!EnsureElevatedOrRelaunch(actionName))
        {
            return;
        }

        IsBusy = true;
        StatusBannerMessage = null;
        _uiPost(() => EngineState = TrayEngineState.Transitioning);

        try
        {
            ReloadConfigSafely();
            await operation().ConfigureAwait(false);
            await RefreshStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(LogChannel.Start, "tray", ex.Message);
            _uiPost(() =>
            {
                StatusBannerMessage = L.StatusOperationFailed(ex.Message);
                EngineState = TrayEngineState.Warning;
            });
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
        => _uiPost(() => ApplyLanSnapshot(snapshot));

    private void ApplyLanSnapshot(LanExposureSnapshot snapshot)
    {
        _lanAddress = snapshot.ListenAddress ?? _lanAddress;
        _tcpCount = snapshot.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Tcp && b.Status == LanPortBindingStatus.Active);
        _udpCount = snapshot.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Udp && b.Status == LanPortBindingStatus.Active);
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

    private void UpdateLocalizedPresentation()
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

        for (int i = 0; i < Services.Count; i++)
        {
            FlyoutServiceItem existing = Services[i];
            IReadOnlyList<BrowserPortTarget>? updatedTargets = existing.BrowserTargets?
                .Select(t => t with { MenuLabel = L.FormatOpenPortItem(t.Port) })
                .ToList();

            Services[i] = existing with
            {
                OpenLabel = L.OpenButton,
                OpenDropdownLabel = L.OpenDropdownButton,
                CopyLabel = L.CopyButton,
                BrowserTargets = updatedTargets
            };
        }

        OnPropertyChanged(nameof(EmptyServicesText));
        OnPropertyChanged(nameof(ShowAdminBadge));
    }

    private List<FlyoutServiceItem> BuildServiceItems(
        IReadOnlyList<DockerContainerSummaryDto> containers,
        LanExposureSnapshot? lanSnapshot)
    {
        string hostIp = lanSnapshot?.ListenAddress ?? _lanAddress ?? "127.0.0.1";
        List<FlyoutServiceItem> items = [];

        foreach (DockerContainerSummaryDto c in containers.Where(static c => c.IsRunning))
        {
            List<DockerPortDto> lanPorts = (c.Ports ?? [])
                .Where(static p => p.PublicPort is > 0 && (string.IsNullOrWhiteSpace(p.Ip) || p.Ip is "0.0.0.0" or "::"))
                .DistinctBy(static p => (p.PublicPort, p.Type))
                .OrderBy(static p => p.PublicPort)
                .ToList();

            if (lanPorts.Count == 0)
            {
                continue;
            }

            string summary = string.Join(" · ", lanPorts.Select(static p => $"{p.PublicPort}/{(string.IsNullOrWhiteSpace(p.Type) ? "tcp" : p.Type.ToLowerInvariant())}"));
            List<BrowserPortTarget> browserTargets = lanPorts
                .Where(static p => !string.Equals(p.Type, "udp", StringComparison.OrdinalIgnoreCase))
                .Select(p =>
                {
                    int port = p.PublicPort!.Value;
                    return new BrowserPortTarget(port, $"http://{hostIp}:{port}", L.FormatOpenPortItem(port));
                })
                .ToList();

            string copyAddress = $"{hostIp}:{lanPorts[0].PublicPort}";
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

    private static int CountDeclaredLanPorts(IReadOnlyList<DockerContainerSummaryDto> containers, string protocol)
    {
        return containers
            .Where(static c => c.IsRunning)
            .SelectMany(static c => c.Ports ?? [])
            .Count(p => p.PublicPort is > 0 &&
                        (string.IsNullOrWhiteSpace(p.Ip) || p.Ip is "0.0.0.0" or "::") &&
                        string.Equals(string.IsNullOrWhiteSpace(p.Type) ? "tcp" : p.Type, protocol, StringComparison.OrdinalIgnoreCase));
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
