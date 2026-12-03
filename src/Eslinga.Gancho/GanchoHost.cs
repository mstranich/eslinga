using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Security;

namespace Eslinga.Gancho;

/// <summary>
/// Headless elevated daemon hosting the WSL2 Docker keepalive watcher, native TCP/UDP LAN forwarding,
/// Windows Firewall reconciliation, and the user-ACL Named Pipe broker.
/// </summary>
public sealed class GanchoHost : IAsyncDisposable
{
    private static readonly string[] LifecycleEventActions = ["start", "die", "stop", "destroy"];

    private readonly ConfigStore _configStore;
    private readonly ConfigLoadResult _initialConfig;
    private readonly IElevationService _elevationService;
    private readonly ILifecycleService _lifecycleService;
    private readonly IScheduledTaskService _scheduledTaskService;
    private readonly IMaintenanceService _maintenanceService;
    private readonly ILegacyLanCleanup _legacyCleanup;
    private readonly IInstallService? _installService;
    private readonly Func<ConfigLoadResult, IDockerApiClient> _dockerClientFactory;
    private readonly Func<LanExposureConfig, IDockerApiClient, ILanExposureCoordinator> _lanCoordinatorFactory;
    private readonly IEslingaLogger _logger;
    private readonly string? _pipeName;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly TaskCompletionSource _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ConfigLoadResult _config;
    private GanchoIpcServer? _ipcServer;
    private IDockerApiClient? _lanDockerClient;
    private ILanExposureCoordinator? _lanCoordinator;
    private CancellationTokenSource? _watcherCts;
    private Task? _watcherTask;
    private string? _lastLanAddress;
    private bool _disposed;

    public GanchoHost(
        ConfigLoadResult initialConfig,
        ConfigStore configStore,
        IElevationService elevationService,
        ILifecycleService lifecycleService,
        IScheduledTaskService scheduledTaskService,
        IMaintenanceService maintenanceService,
        ILegacyLanCleanup legacyCleanup,
        Func<ConfigLoadResult, IDockerApiClient> dockerClientFactory,
        Func<LanExposureConfig, IDockerApiClient, ILanExposureCoordinator> lanCoordinatorFactory,
        IEslingaLogger logger,
        string? pipeName = null,
        IInstallService? installService = null)
    {
        _initialConfig = initialConfig ?? throw new ArgumentNullException(nameof(initialConfig));
        _config = initialConfig;
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _elevationService = elevationService ?? throw new ArgumentNullException(nameof(elevationService));
        _lifecycleService = lifecycleService ?? throw new ArgumentNullException(nameof(lifecycleService));
        _scheduledTaskService = scheduledTaskService ?? throw new ArgumentNullException(nameof(scheduledTaskService));
        _maintenanceService = maintenanceService ?? throw new ArgumentNullException(nameof(maintenanceService));
        _legacyCleanup = legacyCleanup ?? throw new ArgumentNullException(nameof(legacyCleanup));
        _installService = installService;
        _dockerClientFactory = dockerClientFactory ?? throw new ArgumentNullException(nameof(dockerClientFactory));
        _lanCoordinatorFactory = lanCoordinatorFactory ?? throw new ArgumentNullException(nameof(lanCoordinatorFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pipeName = pipeName;
    }

    public async Task RunAsync(bool startEngineOnLaunch, CancellationToken cancellationToken = default)
    {
        _ipcServer = new GanchoIpcServer(_pipeName);
        _ipcServer.Start((req, ct) => HandleRequestAsync(req, ct));
        _logger.Info(LogChannel.App, "gancho", $"Eslinga Gancho started (PID {Environment.ProcessId}, pipe '{_ipcServer.PipeName}').");

        if (startEngineOnLaunch)
        {
            GanchoResponse startRes = await HandleRequestAsync(new GanchoRequest(GanchoCommands.Start), cancellationToken)
                .ConfigureAwait(false);
            if (!startRes.Ok)
            {
                _logger.Warning(LogChannel.Start, "gancho", $"Startup launch warning: {startRes.Message}");
            }
        }
        else
        {
            await EnsureLanCoordinatorStartedAsync(cancellationToken).ConfigureAwait(false);
        }

        _watcherCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _watcherTask = Task.Run(() => WatchDockerEventsLoopAsync(_watcherCts.Token), CancellationToken.None);

        using CancellationTokenRegistration reg = cancellationToken.Register(() => _exitTcs.TrySetResult());
        await _exitTcs.Task.ConfigureAwait(false);

        await DisposeAsync().ConfigureAwait(false);
    }

    public async Task<GanchoResponse> HandleRequestAsync(GanchoRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!GanchoCommands.IsAllowed(request.Command))
        {
            return new GanchoResponse(Ok: false, ExitCode: 403, Message: $"Command '{request.Command}' is not allowed.");
        }

        string cmd = request.Command.Trim().ToLowerInvariant();
        if (cmd == GanchoCommands.Status)
        {
            GanchoStatusDto status = await BuildStatusAsync(cancellationToken).ConfigureAwait(false);
            return new GanchoResponse(Ok: true, ExitCode: 0, Status: status, LanSnapshot: status.LanSnapshot);
        }

        if (cmd == GanchoCommands.LanSnapshot)
        {
            LanExposureSnapshot? snap = await GetOrRefreshLanSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return new GanchoResponse(
                Ok: true,
                ExitCode: 0,
                LanSnapshot: snap is not null ? GanchoLanSnapshotDto.FromSnapshot(snap) : null);
        }

        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ReloadConfigSafely(request.ConfigPath);

            switch (cmd)
            {
                case GanchoCommands.Start:
                    return await ExecuteStartAsync(cancellationToken).ConfigureAwait(false);

                case GanchoCommands.Stop:
                    return await ExecuteStopAsync(request.Force, cancellationToken).ConfigureAwait(false);

                case GanchoCommands.Restart:
                    return await ExecuteRestartAsync(request.Force, cancellationToken).ConfigureAwait(false);

                case GanchoCommands.LanResync:
                    return await ExecuteLanResyncAsync(cancellationToken).ConfigureAwait(false);

                case GanchoCommands.LanClear:
                    return await ExecuteLanClearAsync(cancellationToken).ConfigureAwait(false);

                case GanchoCommands.ToggleLan:
                    return await ExecuteToggleLanAsync(request.BoolArg ?? !_config.Config.LanExposure.Enabled, cancellationToken)
                        .ConfigureAwait(false);

                case GanchoCommands.ToggleAutostart:
                    return await ExecuteToggleAutostartAsync(request.BoolArg, cancellationToken).ConfigureAwait(false);

                case GanchoCommands.Update:
                    return await ExecuteUpdateAsync(request.CreateBackup, cancellationToken).ConfigureAwait(false);

                case GanchoCommands.Install:
                    return await ExecuteInstallAsync(request.ConfigPath, cancellationToken).ConfigureAwait(false);

                case GanchoCommands.Uninstall:
                    return await ExecuteUninstallAsync(request, cancellationToken).ConfigureAwait(false);

                case GanchoCommands.Shutdown:
                    return await ExecuteShutdownAsync(stopEngine: request.BoolArg == true, force: request.Force, cancellationToken)
                        .ConfigureAwait(false);

                default:
                    return new GanchoResponse(Ok: false, ExitCode: 403, Message: $"Command '{request.Command}' is not allowed.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Error(LogChannel.App, "gancho", $"{cmd} failed: {ex.Message}");
            return new GanchoResponse(Ok: false, ExitCode: 1, Message: ex.Message);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _exitTcs.TrySetResult();

        if (_watcherCts is not null)
        {
            await _watcherCts.CancelAsync().ConfigureAwait(false);
            if (_watcherTask is not null)
            {
                try { await _watcherTask.ConfigureAwait(false); } catch { }
            }

            _watcherCts.Dispose();
            _watcherCts = null;
        }

        if (_ipcServer is not null)
        {
            await _ipcServer.StopAsync().ConfigureAwait(false);
            _ipcServer.Dispose();
            _ipcServer = null;
        }

        await StopLanCoordinatorAsync().ConfigureAwait(false);
        _opLock.Dispose();
    }

    private async Task<GanchoResponse> ExecuteStartAsync(CancellationToken cancellationToken)
    {
        StartResult res = await _lifecycleService
            .StartAsync(_config, new StartOptions(NonInteractive: true), progress: null, cancellationToken)
            .ConfigureAwait(false);

        if (!res.Succeeded)
        {
            return new GanchoResponse(Ok: false, ExitCode: 1, Message: res.Message);
        }

        _lastLanAddress = res.WindowsHostAddress ?? _lastLanAddress;
        await EnsureLanCoordinatorStartedAsync(cancellationToken).ConfigureAwait(false);
        if (_lanCoordinator is not null)
        {
            await _lanCoordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
        }

        GanchoStatusDto status = await BuildStatusAsync(cancellationToken).ConfigureAwait(false);
        return new GanchoResponse(Ok: true, ExitCode: 0, Message: res.Message, Status: status, LanSnapshot: status.LanSnapshot);
    }

    private async Task<GanchoResponse> ExecuteStopAsync(bool force, CancellationToken cancellationToken)
    {
        await StopLanCoordinatorAsync().ConfigureAwait(false);
        StopResult res = await _lifecycleService
            .StopAsync(_config, new StopOptions(Force: force), progress: null, cancellationToken)
            .ConfigureAwait(false);

        GanchoStatusDto status = await BuildStatusAsync(cancellationToken).ConfigureAwait(false);
        return new GanchoResponse(
            Ok: res.Succeeded,
            ExitCode: res.Succeeded ? 0 : 1,
            Message: res.Message,
            Status: status,
            LanSnapshot: status.LanSnapshot);
    }

    private async Task<GanchoResponse> ExecuteRestartAsync(bool force, CancellationToken cancellationToken)
    {
        await StopLanCoordinatorAsync().ConfigureAwait(false);
        RestartResult res = await _lifecycleService
            .RestartAsync(_config, new RestartOptions(Force: force), progress: null, cancellationToken)
            .ConfigureAwait(false);

        if (!res.Succeeded)
        {
            return new GanchoResponse(Ok: false, ExitCode: 1, Message: res.Message);
        }

        _lastLanAddress = res.StartResult?.WindowsHostAddress ?? _lastLanAddress;
        await EnsureLanCoordinatorStartedAsync(cancellationToken).ConfigureAwait(false);
        if (_lanCoordinator is not null)
        {
            await _lanCoordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
        }

        GanchoStatusDto status = await BuildStatusAsync(cancellationToken).ConfigureAwait(false);
        return new GanchoResponse(Ok: true, ExitCode: 0, Message: res.Message, Status: status, LanSnapshot: status.LanSnapshot);
    }

    private async Task<GanchoResponse> ExecuteLanResyncAsync(CancellationToken cancellationToken)
    {
        await EnsureLanCoordinatorStartedAsync(cancellationToken).ConfigureAwait(false);
        if (_lanCoordinator is null)
        {
            return new GanchoResponse(Ok: false, ExitCode: 1, Message: "LAN exposure coordinator requires elevation or is disabled.");
        }

        LanExposureSnapshot snapshot = await _lanCoordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
        _lastLanAddress = snapshot.ListenAddress ?? _lastLanAddress;
        return new GanchoResponse(Ok: true, ExitCode: 0, Message: "LAN rules synchronized.", LanSnapshot: GanchoLanSnapshotDto.FromSnapshot(snapshot));
    }

    private async Task<GanchoResponse> ExecuteLanClearAsync(CancellationToken cancellationToken)
    {
        if (_lanCoordinator is not null)
        {
            await _lanCoordinator.ClearAsync(cancellationToken).ConfigureAwait(false);
            return new GanchoResponse(
                Ok: true,
                ExitCode: 0,
                Message: "LAN rules cleared.",
                LanSnapshot: GanchoLanSnapshotDto.FromSnapshot(_lanCoordinator.CurrentSnapshot));
        }

        await _legacyCleanup.CleanupAsync(_config.Config.LanExposure, includeAlternateKnownPrefixes: true, cancellationToken).ConfigureAwait(false);
        return new GanchoResponse(Ok: true, ExitCode: 0, Message: "LAN rules cleared.");
    }

    private async Task<GanchoResponse> ExecuteToggleLanAsync(bool desired, CancellationToken cancellationToken)
    {
        EslingaConfig updated = CloneWithLanEnabled(_config.Config, desired);
        await _configStore.SaveAtomicAsync(_config.ConfigPath, updated, cancellationToken).ConfigureAwait(false);
        _config = _configStore.LoadOrDefault(_config.ConfigPath, _initialConfig.ConfigPath);

        if (desired)
        {
            await EnsureLanCoordinatorStartedAsync(cancellationToken).ConfigureAwait(false);
            if (_lanCoordinator is not null)
            {
                await _lanCoordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else if (_lanCoordinator is not null)
        {
            await _lanCoordinator.ClearAsync(cancellationToken).ConfigureAwait(false);
            await StopLanCoordinatorAsync().ConfigureAwait(false);
        }

        GanchoStatusDto status = await BuildStatusAsync(cancellationToken).ConfigureAwait(false);
        return new GanchoResponse(
            Ok: true,
            ExitCode: 0,
            Message: desired ? "LAN exposure enabled." : "LAN exposure disabled.",
            Status: status,
            LanSnapshot: status.LanSnapshot);
    }

    private async Task<GanchoResponse> ExecuteToggleAutostartAsync(bool? desiredArg, CancellationToken cancellationToken)
    {
        ScheduledTaskState current = await _scheduledTaskService
            .GetTaskStateAsync(_config.Config.StartupTask.Name, cancellationToken)
            .ConfigureAwait(false);
        bool desired = desiredArg ?? (current != ScheduledTaskState.Enabled);

        ScheduledTaskActionResult actionResult = desired
            ? await _scheduledTaskService.EnableAsync(_config, executablePath: null, progress: null, cancellationToken).ConfigureAwait(false)
            : await _scheduledTaskService.DisableAsync(_config, progress: null, cancellationToken).ConfigureAwait(false);

        GanchoStatusDto status = await BuildStatusAsync(cancellationToken).ConfigureAwait(false);
        return new GanchoResponse(
            Ok: actionResult.Succeeded,
            ExitCode: actionResult.Succeeded ? 0 : 1,
            Message: actionResult.Message,
            Status: status);
    }

    private async Task<GanchoResponse> ExecuteUpdateAsync(bool createBackup, CancellationToken cancellationToken)
    {
        await StopLanCoordinatorAsync().ConfigureAwait(false);
        UpdateResult res = await _maintenanceService
            .UpdateAsync(_config, new UpdateOptions(SkipBackup: !createBackup), progress: null, cancellationToken)
            .ConfigureAwait(false);

        return new GanchoResponse(
            Ok: res.Succeeded,
            ExitCode: res.Succeeded ? 0 : 1,
            Message: res.Message);
    }

    private async Task<GanchoResponse> ExecuteInstallAsync(string? configPath, CancellationToken cancellationToken)
    {
        if (_installService is null)
        {
            return new GanchoResponse(Ok: false, ExitCode: 1, Message: "InstallService is not configured.");
        }

        await StopLanCoordinatorAsync().ConfigureAwait(false);
        string resolvedConfig = string.IsNullOrWhiteSpace(configPath) ? _config.ConfigPath : configPath.Trim();
        ConfigLocations locations = PathResolver.ResolveConfigLocations(resolvedConfig);

        InstallResult res = await _installService
            .InstallAsync(locations, new InstallOptions(NonInteractive: true), progress: null, cancellationToken)
            .ConfigureAwait(false);

        if (!res.Succeeded)
        {
            return new GanchoResponse(Ok: false, ExitCode: res.ExitCode, Message: res.Message);
        }

        _config = _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);
        await EnsureLanCoordinatorStartedAsync(cancellationToken).ConfigureAwait(false);
        if (_lanCoordinator is not null)
        {
            await _lanCoordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
        }

        GanchoStatusDto status = await BuildStatusAsync(cancellationToken).ConfigureAwait(false);
        return new GanchoResponse(
            Ok: true,
            ExitCode: 0,
            Message: res.Message,
            Status: status,
            LanSnapshot: status.LanSnapshot);
    }

    private async Task<GanchoResponse> ExecuteUninstallAsync(GanchoRequest request, CancellationToken cancellationToken)
    {
        await StopLanCoordinatorAsync().ConfigureAwait(false);
        string resolvedConfig = string.IsNullOrWhiteSpace(request.ConfigPath)
            ? _config.ConfigPath
            : request.ConfigPath.Trim();
        ConfigLocations locations = PathResolver.ResolveConfigLocations(resolvedConfig);
        ConfigLoadResult targetConfig = _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);

        UninstallResult res = await _maintenanceService
            .UninstallAsync(
                targetConfig,
                new UninstallOptions(
                    DeleteDockerData: request.DeleteDockerData,
                    DeleteBackups: request.DeleteBackups,
                    RemoveConfiguration: request.RemoveConfiguration,
                    NonInteractive: true),
                progress: null,
                cancellationToken)
            .ConfigureAwait(false);

        return new GanchoResponse(
            Ok: res.Succeeded,
            ExitCode: res.Succeeded ? 0 : 1,
            Message: res.Message);
    }

    private async Task<GanchoResponse> ExecuteShutdownAsync(bool stopEngine, bool force, CancellationToken cancellationToken)
    {
        if (stopEngine)
        {
            await StopLanCoordinatorAsync().ConfigureAwait(false);
            StopResult stopResult = await _lifecycleService
                .StopAsync(_config, new StopOptions(Force: force), progress: null, cancellationToken)
                .ConfigureAwait(false);
            _exitTcs.TrySetResult();
            return new GanchoResponse(Ok: stopResult.Succeeded, ExitCode: stopResult.Succeeded ? 0 : 1, Message: stopResult.Message);
        }

        await StopLanCoordinatorAsync().ConfigureAwait(false);
        _exitTcs.TrySetResult();
        return new GanchoResponse(Ok: true, ExitCode: 0, Message: "Gancho shutting down.");
    }

    private async Task<GanchoStatusDto> BuildStatusAsync(CancellationToken cancellationToken)
    {
        bool engineRunning = false;
        try
        {
            using IDockerApiClient docker = _dockerClientFactory(_config);
            engineRunning = await docker.PingAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            engineRunning = false;
        }

        bool autostartEnabled = false;
        try
        {
            ScheduledTaskState taskState = await _scheduledTaskService
                .GetTaskStateAsync(_config.Config.StartupTask.Name, cancellationToken)
                .ConfigureAwait(false);
            autostartEnabled = taskState == ScheduledTaskState.Enabled;
        }
        catch
        {
            // Ignore task query errors in status snapshot.
        }

        LanExposureSnapshot? snap = _lanCoordinator?.CurrentSnapshot;
        return new GanchoStatusDto(
            IsElevated: _elevationService.IsElevated(),
            ProcessId: Environment.ProcessId,
            EngineRunning: engineRunning,
            AutostartEnabled: autostartEnabled,
            LanExposureEnabled: _config.Config.LanExposure.Enabled,
            LanAddress: snap?.ListenAddress ?? _lastLanAddress,
            LanSnapshot: snap is not null ? GanchoLanSnapshotDto.FromSnapshot(snap) : null);
    }

    private async Task<LanExposureSnapshot?> GetOrRefreshLanSnapshotAsync(CancellationToken cancellationToken)
    {
        if (_lanCoordinator is not null)
        {
            return _lanCoordinator.CurrentSnapshot;
        }

        if (_config.Config.LanExposure.Enabled && _elevationService.IsElevated())
        {
            await EnsureLanCoordinatorStartedAsync(cancellationToken).ConfigureAwait(false);
            if (_lanCoordinator is not null)
            {
                return await _lanCoordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }

    private async Task EnsureLanCoordinatorStartedAsync(CancellationToken cancellationToken)
    {
        if (_lanCoordinator is not null || !_config.Config.LanExposure.Enabled || !_elevationService.IsElevated())
        {
            return;
        }

        try
        {
            _lanDockerClient = _dockerClientFactory(_config);
            _lanCoordinator = _lanCoordinatorFactory(_config.Config.LanExposure, _lanDockerClient);
            await _lanCoordinator.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(LogChannel.Expose, "gancho", $"Deferred LAN coordinator start: {ex.Message}");
            await StopLanCoordinatorAsync().ConfigureAwait(false);
        }
    }

    private async Task StopLanCoordinatorAsync()
    {
        if (_lanCoordinator is not null)
        {
            try { await _lanCoordinator.StopAsync().ConfigureAwait(false); } catch { }
            try { await _lanCoordinator.DisposeAsync().ConfigureAwait(false); } catch { }
            _lanCoordinator = null;
        }

        _lanDockerClient?.Dispose();
        _lanDockerClient = null;
    }

    private async Task WatchDockerEventsLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using IDockerApiClient docker = _dockerClientFactory(_config);
                DockerEventStream stream = new(docker, _logger);
                await foreach (DockerEventDto _ in stream.WatchAsync(LifecycleEventActions, cancellationToken)
                    .ConfigureAwait(false))
                {
                    if (_lanCoordinator is null)
                    {
                        await EnsureLanCoordinatorStartedAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Debug(LogChannel.App, "gancho", $"Docker event watcher waiting: {ex.Message}");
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

    private void ReloadConfigSafely(string? explicitPath = null)
    {
        string targetPath = string.IsNullOrWhiteSpace(explicitPath) ? _initialConfig.ConfigPath : explicitPath;
        try
        {
            _config = _configStore.LoadOrDefault(targetPath, _initialConfig.ConfigPath);
        }
        catch
        {
            // Keep last valid snapshot if user edit is momentarily invalid.
        }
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
}
