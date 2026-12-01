using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Processes;
using Eslinga.Core.Security;

namespace Eslinga.Cli;

public enum GanchoBootstrapResult
{
    Launched,
    Cancelled,
    Unavailable
}

public sealed record EngineServiceSet(
    IInstallService Install,
    ILifecycleService Lifecycle,
    IScheduledTaskService ScheduledTask,
    IMaintenanceService Maintenance);

/// <summary>
/// Dispatches parsed CLI commands via <c>eslinga-gancho.exe</c> IPC (when running) or directly against core services.
/// </summary>
public sealed class CliDispatcher
{
    private readonly ConfigStore _configStore;
    private readonly IElevationService _elevationService;
    private readonly IProcessRunner _processRunner;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly TextReader? _stdin;
    private readonly string? _workspaceBaseOverride;
    private readonly Func<IEslingaLogger?, EngineServiceSet> _serviceFactory;
    private readonly Func<DockerClientOptions, IDockerApiClient>? _dockerClientFactory;
    private readonly Func<LanExposureConfig, IDockerApiClient, IEslingaLogger?, ILanExposureCoordinator>? _lanCoordinatorFactory;
    private readonly Func<IEslingaLogger?, ILegacyLanCleanup>? _legacyCleanupFactory;
    private readonly IGanchoIpcClient? _ganchoClient;
    private readonly Func<string?, GanchoBootstrapResult> _ganchoBootstrapper;

    public CliDispatcher(
        ConfigStore? configStore = null,
        IElevationService? elevationService = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        string? workspaceBaseOverride = null,
        IProcessRunner? processRunner = null,
        Func<IEslingaLogger?, EngineServiceSet>? serviceFactory = null,
        TextReader? stdin = null,
        Func<DockerClientOptions, IDockerApiClient>? dockerClientFactory = null,
        Func<LanExposureConfig, IDockerApiClient, IEslingaLogger?, ILanExposureCoordinator>? lanCoordinatorFactory = null,
        Func<IEslingaLogger?, ILegacyLanCleanup>? legacyCleanupFactory = null,
        IGanchoIpcClient? ganchoClient = null,
        Func<string?, GanchoBootstrapResult>? ganchoBootstrapper = null)
    {
        _configStore = configStore ?? new ConfigStore();
        _elevationService = elevationService ?? new ElevationService();
        _processRunner = processRunner ?? new ProcessRunner();
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
        _stdin = stdin;
        _workspaceBaseOverride = workspaceBaseOverride;
        _serviceFactory = serviceFactory ?? CreateDefaultServices;
        _dockerClientFactory = dockerClientFactory;
        _lanCoordinatorFactory = lanCoordinatorFactory;
        _legacyCleanupFactory = legacyCleanupFactory;
        _ganchoClient = ganchoClient;
        _ganchoBootstrapper = ganchoBootstrapper ?? DefaultBootstrapGancho;
    }

    public int Execute(string[] args)
        => ExecuteAsync(args).GetAwaiter().GetResult();

    public async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken = default)
    {
        CliParseResult parsed = CliParser.Parse(args);
        switch (parsed.Mode)
        {
            case CliMode.Help:
                _stdout.WriteLine(CliParser.GetUsageText());
                return 0;

            case CliMode.Version:
                _stdout.WriteLine($"eslinga {GetAppVersion()}");
                return 0;

            case CliMode.Error:
                _stderr.WriteLine($"ERROR: {parsed.ErrorMessage}");
                return 1;

            case CliMode.Command:
                return await ExecuteCommandAsync(parsed, cancellationToken).ConfigureAwait(false);

            case CliMode.Gui:
            default:
                _stderr.WriteLine("ERROR: Use 'eslinga gui' to launch the desktop workbench.");
                return 1;
        }
    }

    private async Task<int> ExecuteCommandAsync(CliParseResult parsed, CancellationToken cancellationToken)
    {
        string command = parsed.Command!;
        ConfigLocations locations = PathResolver.ResolveConfigLocations(parsed.Options.ConfigPath, _workspaceBaseOverride);

        if (command == "status")
        {
            return await ExecuteStatusAsync(locations, parsed.Options.Json, cancellationToken).ConfigureAwait(false);
        }

        if (command == "stop" && parsed.Options.All && _ganchoClient is not null)
        {
            if (await _ganchoClient.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            {
                return await TryDelegateToGanchoAsync(command, locations.ConfigPath, parsed.Options, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else if (command is "start" or "stop" or "restart" or "enable" or "disable" or "update" &&
            !_elevationService.IsElevated() &&
            _ganchoClient is not null)
        {
            if (await _ganchoClient.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            {
                return await TryDelegateToGanchoAsync(command, locations.ConfigPath, parsed.Options, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (command == "stop")
            {
                // Avoid elevating just to stop when Gancho is not running; stop engine locally if possible.
            }
            else
            {
                GanchoBootstrapResult bootstrap = _ganchoBootstrapper(
                    File.Exists(locations.ConfigPath) ? locations.ConfigPath : null);
                if (bootstrap == GanchoBootstrapResult.Cancelled)
                {
                    _stderr.WriteLine("ERROR: Administrator permission request was cancelled.");
                    return 1;
                }

                if (bootstrap == GanchoBootstrapResult.Launched)
                {
                    for (int attempt = 0; attempt < 25; attempt++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (await _ganchoClient.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
                        {
                            return await TryDelegateToGanchoAsync(command, locations.ConfigPath, parsed.Options, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        await Task.Delay(150, cancellationToken).ConfigureAwait(false);
                    }

                    _stderr.WriteLine("ERROR: eslinga-gancho.exe did not respond over IPC after elevation.");
                    return 1;
                }
            }
        }

        if (command == "expose")
        {
            return await ExecuteExposeAsync(locations, parsed.Options, cancellationToken).ConfigureAwait(false);
        }

        ConfigLoadResult loadedConfig;
        try
        {
            loadedConfig = command is "install" or "uninstall"
                ? _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath)
                : _configStore.LoadRequired(locations.ConfigPath, locations.DefaultConfigPath);
        }
        catch (Exception ex) when (ex is ConfigNotFoundException or ConfigValidationException or JsonException or IOException)
        {
            _stderr.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }

        using EslingaLogger logger = new([new RotatingFileLogSink(loadedConfig.Paths.Logs)]);
        EngineServiceSet services = _serviceFactory(logger);
        SyncProgress progress = new(update => _stdout.WriteLine(update.Message));

        try
        {
            return command switch
            {
                "install" => await RunInstallAsync(services.Install, locations, parsed.Options, progress, cancellationToken).ConfigureAwait(false),
                "start" => await RunStartAsync(services.Lifecycle, loadedConfig, parsed.Options, progress, cancellationToken).ConfigureAwait(false),
                "stop" => await RunStopAsync(services.Lifecycle, loadedConfig, parsed.Options, progress, cancellationToken).ConfigureAwait(false),
                "restart" => await RunRestartAsync(services.Lifecycle, loadedConfig, parsed.Options, progress, cancellationToken).ConfigureAwait(false),
                "enable" => await RunEnableAsync(services.ScheduledTask, loadedConfig, progress, cancellationToken).ConfigureAwait(false),
                "disable" => await RunDisableAsync(services.ScheduledTask, loadedConfig, progress, cancellationToken).ConfigureAwait(false),
                "update" => await RunUpdateAsync(services.Maintenance, loadedConfig, parsed.Options, progress, cancellationToken).ConfigureAwait(false),
                "uninstall" => await RunUninstallAsync(services.Maintenance, loadedConfig, parsed.Options, progress, cancellationToken).ConfigureAwait(false),
                _ => 1
            };
        }
        catch (Exception ex) when (ex is ProcessExecutionException or UnauthorizedAccessException or InvalidOperationException or IOException)
        {
            _stderr.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }
    }

    private async Task<int> TryDelegateToGanchoAsync(
        string command,
        string configPath,
        CliOptions options,
        CancellationToken cancellationToken)
    {
        GanchoRequest request = command switch
        {
            "start" => new GanchoRequest(GanchoCommands.Start, ConfigPath: configPath),
            "stop" => options.All
                ? new GanchoRequest(GanchoCommands.Shutdown, BoolArg: true, Force: options.Force, ConfigPath: configPath)
                : new GanchoRequest(GanchoCommands.Stop, Force: options.Force, ConfigPath: configPath),
            "restart" => new GanchoRequest(GanchoCommands.Restart, Force: options.Force, ConfigPath: configPath),
            "enable" => new GanchoRequest(GanchoCommands.ToggleAutostart, BoolArg: true, ConfigPath: configPath),
            "disable" => new GanchoRequest(GanchoCommands.ToggleAutostart, BoolArg: false, ConfigPath: configPath),
            "update" => new GanchoRequest(GanchoCommands.Update, CreateBackup: !options.SkipBackup, ConfigPath: configPath),
            _ => new GanchoRequest(command, ConfigPath: configPath)
        };

        GanchoResponse response = await _ganchoClient!
            .SendAsync(request, TimeSpan.FromMinutes(5), cancellationToken)
            .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(response.Message))
        {
            (response.Ok ? _stdout : _stderr).WriteLine(response.Ok ? response.Message : $"ERROR: {response.Message}");
        }

        return response.Ok ? response.ExitCode : (response.ExitCode != 0 ? response.ExitCode : 1);
    }

    private async Task<int> RunInstallAsync(
        IInstallService installService,
        ConfigLocations locations,
        CliOptions options,
        IProgress<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        Func<string, string?>? promptVhdx = !options.NonInteractive && CanReadInteractiveInput()
            ? defaultPath =>
            {
                _stdout.Write($"Data VHDX path [{defaultPath}]: ");
                return ReadInputLine();
            }
            : null;

        InstallResult result = await installService.InstallAsync(
            locations,
            new InstallOptions(options.DataVhdxPath, options.NonInteractive, promptVhdx),
            progress,
            cancellationToken).ConfigureAwait(false);

        if (result.RestartRequired)
        {
            _stderr.WriteLine($"WARNING: {result.Message}");
            return result.ExitCode;
        }

        if (!result.Succeeded)
        {
            _stderr.WriteLine($"ERROR: {result.Message}");
            return result.ExitCode != 0 ? result.ExitCode : 1;
        }

        _stdout.WriteLine(result.Message);
        return 0;
    }

    private async Task<int> RunStartAsync(
        ILifecycleService lifecycle,
        ConfigLoadResult config,
        CliOptions options,
        IProgress<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        StartResult result = await lifecycle.StartAsync(
            config,
            new StartOptions(options.NonInteractive),
            progress,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _stderr.WriteLine($"ERROR: {result.Message}");
            return 1;
        }

        _stdout.WriteLine(result.Message);
        return 0;
    }

    private async Task<int> RunStopAsync(
        ILifecycleService lifecycle,
        ConfigLoadResult config,
        CliOptions options,
        IProgress<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        StopResult result = await lifecycle.StopAsync(
            config,
            new StopOptions(options.Force),
            progress,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _stderr.WriteLine($"ERROR: {result.Message}");
            return 1;
        }

        return 0;
    }

    private async Task<int> RunRestartAsync(
        ILifecycleService lifecycle,
        ConfigLoadResult config,
        CliOptions options,
        IProgress<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        RestartResult result = await lifecycle.RestartAsync(
            config,
            new RestartOptions(options.Force),
            progress,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _stderr.WriteLine($"ERROR: {result.Message}");
            return 1;
        }

        _stdout.WriteLine(result.Message);
        return 0;
    }

    private async Task<int> RunEnableAsync(
        IScheduledTaskService scheduledTask,
        ConfigLoadResult config,
        IProgress<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        ScheduledTaskActionResult result = await scheduledTask.EnableAsync(
            config,
            executablePath: null,
            progress,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _stderr.WriteLine($"ERROR: {result.Message}");
            return 1;
        }

        _stdout.WriteLine(result.EngineRunning
            ? "Docker Engine is already running."
            : "Docker Engine remains stopped. Start it manually with 'eslinga start'.");
        return 0;
    }

    private async Task<int> RunDisableAsync(
        IScheduledTaskService scheduledTask,
        ConfigLoadResult config,
        IProgress<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        ScheduledTaskActionResult result = await scheduledTask.DisableAsync(
            config,
            progress,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _stderr.WriteLine($"ERROR: {result.Message}");
            return 1;
        }

        if (result.EngineRunning)
        {
            _stdout.WriteLine("WARNING: Docker Engine is still running. Use 'eslinga stop' to stop the Engine.");
        }

        return 0;
    }

    private async Task<int> RunUpdateAsync(
        IMaintenanceService maintenance,
        ConfigLoadResult config,
        CliOptions options,
        IProgress<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        UpdateResult result = await maintenance.UpdateAsync(
            config,
            new UpdateOptions(options.SkipBackup),
            progress,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _stderr.WriteLine($"ERROR: {result.Message}");
            return 1;
        }

        return 0;
    }

    private async Task<int> RunUninstallAsync(
        IMaintenanceService maintenance,
        ConfigLoadResult config,
        CliOptions options,
        IProgress<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        Func<string, bool>? confirmDelete = !options.DeleteDockerData && !options.NonInteractive && CanReadInteractiveInput()
            ? vhdxPath =>
            {
                while (true)
                {
                    _stdout.Write($"Permanently delete the data VHDX '{vhdxPath}'? [y/N]: ");
                    string answer = (ReadInputLine() ?? string.Empty).Trim().ToUpperInvariant();
                    if (answer is "Y" or "YES")
                    {
                        return true;
                    }

                    if (answer is "" or "N" or "NO")
                    {
                        return false;
                    }
                }
            }
            : null;

        UninstallResult result = await maintenance.UninstallAsync(
            config,
            new UninstallOptions(
                DeleteDockerData: options.DeleteDockerData,
                RemoveConfiguration: options.RemoveConfiguration,
                NonInteractive: options.NonInteractive,
                ConfirmDeleteDockerData: confirmDelete),
            progress,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            _stderr.WriteLine($"ERROR: {result.Message}");
            return 1;
        }

        return 0;
    }

    private async Task<int> ExecuteExposeAsync(
        ConfigLocations locations,
        CliOptions options,
        CancellationToken cancellationToken)
    {
        ConfigLoadResult loadedConfig;
        try
        {
            loadedConfig = _configStore.LoadRequired(locations.ConfigPath, locations.DefaultConfigPath);
        }
        catch (Exception ex) when (ex is ConfigNotFoundException or ConfigValidationException or JsonException or IOException)
        {
            _stderr.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }

        using EslingaLogger logger = new([new RotatingFileLogSink(loadedConfig.Paths.Logs)]);
        ILegacyLanCleanup legacyCleanup = _legacyCleanupFactory is not null
            ? _legacyCleanupFactory(logger)
            : new LegacyLanCleanup(_processRunner, new FirewallManager(logger), logger);

        if (options.Clear)
        {
            IReadOnlyList<string> removed = await legacyCleanup
                .CleanupAsync(loadedConfig.Config.LanExposure, includeAlternateKnownPrefixes: true, cancellationToken)
                .ConfigureAwait(false);

            if (removed.Count == 0)
            {
                _stdout.WriteLine("No LAN-exposed ports to remove.");
            }
            else
            {
                string summary = string.Join(", ", removed);
                logger.Info(LogChannel.Expose, "cli", $"Removed LAN exposure for: {summary}");
                _stdout.WriteLine($"Removed LAN exposure for: {summary}");
            }

            return 0;
        }

        if (!loadedConfig.Config.LanExposure.Enabled)
        {
            await legacyCleanup
                .CleanupAsync(loadedConfig.Config.LanExposure, includeAlternateKnownPrefixes: true, cancellationToken)
                .ConfigureAwait(false);
            _stdout.WriteLine("LAN exposure is disabled in etc/config.json (lanExposure.enabled).");
            return 0;
        }

        DockerClientOptions clientOptions = DockerClientOptions.FromConfig(loadedConfig.Config, loadedConfig.Paths);
        if (_dockerClientFactory is null && !clientOptions.CertificatesExist())
        {
            _stderr.WriteLine($"ERROR: Docker TLS client certificates were not found in '{loadedConfig.Paths.ClientCertificates}'.");
            return 1;
        }

        using IDockerApiClient dockerClient = _dockerClientFactory is not null
            ? _dockerClientFactory(clientOptions)
            : new DockerApiClient(clientOptions, logger);

        if (!options.Watch)
        {
            bool engineReady = false;
            try
            {
                engineReady = await dockerClient.PingAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or DockerApiException or TimeoutException)
            {
                logger.Error(LogChannel.Expose, "cli", $"Docker Engine ping failed: {ex.Message}");
            }

            if (!engineReady)
            {
                _stderr.WriteLine("ERROR: Docker Engine is not running.");
                return 1;
            }
        }

        await using ILanExposureCoordinator coordinator = _lanCoordinatorFactory is not null
            ? _lanCoordinatorFactory(loadedConfig.Config.LanExposure, dockerClient, logger)
            : new LanExposureCoordinator(
                loadedConfig.Config.LanExposure,
                dockerClient,
                new FirewallManager(logger),
                new HostNetworkMonitor(logger),
                legacyCleanup,
                logger: logger);

        string? lastRenderedSummary = null;
        void RenderSnapshot(LanExposureSnapshot snapshot)
        {
            string summary = FormatSnapshotSummary(snapshot);
            if (string.Equals(summary, lastRenderedSummary, StringComparison.Ordinal))
            {
                return;
            }

            lastRenderedSummary = summary;
            _stdout.WriteLine(summary);
        }

        coordinator.SnapshotChanged += RenderSnapshot;
        try
        {
            await coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
            RenderSnapshot(coordinator.CurrentSnapshot);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Graceful Ctrl+C / cancellation shutdown.
            }
        }
        finally
        {
            coordinator.SnapshotChanged -= RenderSnapshot;
            await coordinator.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return 0;
    }

    private static string FormatSnapshotSummary(LanExposureSnapshot snapshot)
    {
        if (!snapshot.IsEnabled)
        {
            return "LAN exposure is disabled.";
        }

        if (string.IsNullOrWhiteSpace(snapshot.ListenAddress))
        {
            return "No active Windows LAN IPv4 address detected; waiting for network adapter.";
        }

        List<string> activePorts = [.. snapshot.Bindings
            .Where(static b => b.Status == LanPortBindingStatus.Active)
            .Select(static b => b.Key.ToString())];

        List<string> problemPorts = [.. snapshot.Bindings
            .Where(static b => b.Status != LanPortBindingStatus.Active)
            .Select(static b => $"{b.Key} ({b.Status}: {b.ErrorMessage})")];

        if (activePorts.Count == 0 && problemPorts.Count == 0)
        {
            return $"No container publishes a port on 0.0.0.0; listening for container events on {snapshot.ListenAddress}.";
        }

        if (problemPorts.Count == 0)
        {
            return $"Exposed on {snapshot.ListenAddress}: {string.Join(", ", activePorts)}";
        }

        if (activePorts.Count == 0)
        {
            return $"LAN exposure issues on {snapshot.ListenAddress}: {string.Join("; ", problemPorts)}";
        }

        return $"Exposed on {snapshot.ListenAddress}: {string.Join(", ", activePorts)} | Issues: {string.Join("; ", problemPorts)}";
    }

    private async Task<int> ExecuteStatusAsync(ConfigLocations locations, bool asJson, CancellationToken cancellationToken)
    {
        UserIdentityInfo user = _elevationService.GetCurrentUser();
        DesktopSessionCheckResult sessionCheck = _elevationService.CheckDesktopSessionUserMatch();

        bool configExists = File.Exists(locations.ConfigPath);
        ConfigLoadResult? loadResult = null;
        string? configError = null;

        try
        {
            loadResult = _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);
        }
        catch (Exception ex) when (ex is ConfigValidationException or JsonException or IOException)
        {
            configError = ex.Message;
        }

        EngineStatusDto? engineDto = null;
        if (loadResult is not null)
        {
            DockerClientOptions clientOptions = DockerClientOptions.FromConfig(
                loadResult.Config,
                loadResult.Paths,
                requestTimeout: TimeSpan.FromSeconds(3));

            if (_dockerClientFactory is not null || clientOptions.CertificatesExist())
            {
                using IDockerApiClient dockerClient = _dockerClientFactory is not null
                    ? _dockerClientFactory(clientOptions)
                    : new DockerApiClient(clientOptions);

                DockerEngineStatus engineStatus = await dockerClient.GetEngineStatusAsync(cancellationToken).ConfigureAwait(false);
                engineDto = new EngineStatusDto(
                    IsAvailable: engineStatus.IsAvailable,
                    ErrorMessage: engineStatus.ErrorMessage,
                    LatencyMs: Math.Round(engineStatus.Latency.TotalMilliseconds, 2),
                    DockerVersion: engineStatus.DockerVersion,
                    ApiVersion: engineStatus.ApiVersion,
                    KernelVersion: engineStatus.KernelVersion,
                    ContainersTotal: engineStatus.ContainersTotal,
                    ContainersRunning: engineStatus.ContainersRunning,
                    ContainersPaused: engineStatus.ContainersPaused,
                    ContainersStopped: engineStatus.ContainersStopped,
                    ImagesCount: engineStatus.ImagesCount,
                    CpuCount: engineStatus.CpuCount,
                    MemoryTotalBytes: engineStatus.MemoryTotalBytes);
            }
        }

        GanchoStatusReportDto? ganchoDto = null;
        if (_ganchoClient is not null)
        {
            try
            {
                GanchoResponse ganchoResp = await _ganchoClient
                    .SendAsync(new GanchoRequest(GanchoCommands.Status, ConfigPath: loadResult?.ConfigPath), TimeSpan.FromMilliseconds(500), cancellationToken)
                    .ConfigureAwait(false);
                if (ganchoResp.Ok && ganchoResp.Status is { } s)
                {
                    ganchoDto = new GanchoStatusReportDto(true, s.ProcessId, s.IsElevated, s.LanExposureEnabled);
                }
            }
            catch
            {
                ganchoDto = new GanchoStatusReportDto(false, null, false, false);
            }

            ganchoDto ??= new GanchoStatusReportDto(false, null, false, false);
        }

        if (asJson)
        {
            StatusReportDto dto = new(
                Version: GetAppVersion(),
                ConfigPath: locations.ConfigPath,
                ConfigExists: configExists,
                ConfigValid: loadResult is not null,
                ConfigError: configError,
                DistributionName: loadResult?.Config.DistributionName,
                ResolvedPaths: loadResult is null
                    ? null
                    : new ResolvedPathsDto(
                        loadResult.Paths.DistributionDirectory,
                        loadResult.Paths.DataVhdx,
                        loadResult.Paths.Downloads,
                        loadResult.Paths.Logs,
                        loadResult.Paths.Backups,
                        loadResult.Paths.ClientCertificates),
                Elevation: new ElevationStatusDto(
                    user.AccountName,
                    user.IsElevated,
                    user.IsLocalSystem,
                    sessionCheck.IsMismatch,
                    sessionCheck.DesktopUser,
                    sessionCheck.WarningMessage),
                Engine: engineDto,
                Gancho: ganchoDto);

            _stdout.WriteLine(JsonSerializer.Serialize(dto, AppJsonContext.Default.StatusReportDto));
            return loadResult is null ? 1 : 0;
        }

        _stdout.WriteLine($"eslinga version: {GetAppVersion()}");
        _stdout.WriteLine($"User:        {user.AccountName} (Elevated: {user.IsElevated})");
        if (ganchoDto is not null)
        {
            _stdout.WriteLine(ganchoDto.IsRunning
                ? $"Servicio:    running (eslinga-gancho.exe, PID {ganchoDto.ProcessId}, Elevated: {ganchoDto.IsElevated})"
                : "Servicio:    stopped");
        }
        if (sessionCheck.IsMismatch && !string.IsNullOrWhiteSpace(sessionCheck.WarningMessage))
        {
            _stdout.WriteLine($"WARNING:     {sessionCheck.WarningMessage}");
        }

        _stdout.WriteLine($"Config path: {locations.ConfigPath} ({(configExists ? "present" : "missing, using defaults")})");
        if (loadResult is null)
        {
            _stderr.WriteLine($"Config error: {configError}");
            return 1;
        }

        _stdout.WriteLine($"Distro:      {loadResult.Config.DistributionName}");
        _stdout.WriteLine($"Distro dir:  {loadResult.Paths.DistributionDirectory}");
        _stdout.WriteLine($"Data VHDX:   {loadResult.Paths.DataVhdx}");
        _stdout.WriteLine($"Logs dir:    {loadResult.Paths.Logs}");
        _stdout.WriteLine($"Certs dir:   {loadResult.Paths.ClientCertificates}");

        if (engineDto is not null)
        {
            if (engineDto.IsAvailable)
            {
                double memGiB = engineDto.MemoryTotalBytes / (1024.0 * 1024.0 * 1024.0);
                _stdout.WriteLine($"Engine:      running (Docker {engineDto.DockerVersion}, API {engineDto.ApiVersion}, {engineDto.LatencyMs:F1} ms)");
                _stdout.WriteLine($"Resources:   {engineDto.CpuCount} CPUs, {memGiB:F2} GiB RAM, kernel {engineDto.KernelVersion}");
                _stdout.WriteLine($"Containers:  {engineDto.ContainersRunning} running / {engineDto.ContainersPaused} paused / {engineDto.ContainersStopped} stopped ({engineDto.ContainersTotal} total, {engineDto.ImagesCount} images)");
            }
            else
            {
                _stdout.WriteLine($"Engine:      unavailable ({engineDto.ErrorMessage})");
            }
        }

        return 0;
    }

    private EngineServiceSet CreateDefaultServices(IEslingaLogger? logger)
    {
        WslManager wsl = new(_processRunner);
        VhdxManager vhdx = new(wsl, _processRunner);
        CertificateService certificates = new(wsl, _processRunner, _elevationService);
        HostNetworkResolver networkResolver = new(wsl);
        EnvironmentVariableService environmentService = new();
        FirewallManager firewallManager = new(logger);
        LegacyLanCleanup legacyCleanup = new(_processRunner, firewallManager, logger);
        NativeLanExposureBridge lanExposure = new(legacyCleanup, coordinator: null, logger);
        ScheduledTaskService scheduledTask = new(_processRunner, wsl, _elevationService, logger);
        LifecycleService lifecycle = new(wsl, vhdx, networkResolver, environmentService, lanExposure, _processRunner, logger);
        HttpAlpineReleaseClient alpineClient = new();
        InstallService install = new(_configStore, wsl, vhdx, certificates, environmentService, scheduledTask, lifecycle, alpineClient, _processRunner, _elevationService, logger);
        MaintenanceService maintenance = new(wsl, vhdx, lifecycle, scheduledTask, lanExposure, environmentService, logger);

        return new EngineServiceSet(install, lifecycle, scheduledTask, maintenance);
    }

    private bool CanReadInteractiveInput()
        => _stdin is not null || !Console.IsInputRedirected;

    private string? ReadInputLine()
        => _stdin is not null ? _stdin.ReadLine() : Console.ReadLine();

    private static string GetAppVersion()
    {
        AssemblyInformationalVersionAttribute? info = typeof(CliDispatcher).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(info?.InformationalVersion))
        {
            int plusIndex = info.InformationalVersion.IndexOf('+');
            return plusIndex > 0 ? info.InformationalVersion[..plusIndex] : info.InformationalVersion;
        }

        return typeof(CliDispatcher).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    }

    private static GanchoBootstrapResult DefaultBootstrapGancho(string? configPath)
    {
        string? processDir = !string.IsNullOrWhiteSpace(Environment.ProcessPath)
            ? Path.GetDirectoryName(Environment.ProcessPath)
            : null;
        string baseDir = !string.IsNullOrWhiteSpace(processDir) ? processDir : AppContext.BaseDirectory;
        string ganchoPath = Path.GetFullPath(Path.Combine(baseDir, "eslinga-gancho.exe"));
        if (!File.Exists(ganchoPath))
        {
            return GanchoBootstrapResult.Unavailable;
        }

        string arguments = string.IsNullOrWhiteSpace(configPath)
            ? string.Empty
            : $"--config \"{(configPath.Replace("\"", "\\\""))}\"";

        ProcessStartInfo startInfo = new()
        {
            FileName = ganchoPath,
            Arguments = arguments,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(ganchoPath) ?? baseDir
        };

        try
        {
            using Process? proc = Process.Start(startInfo);
            return proc is not null ? GanchoBootstrapResult.Launched : GanchoBootstrapResult.Unavailable;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return GanchoBootstrapResult.Cancelled;
        }
        catch
        {
            return GanchoBootstrapResult.Unavailable;
        }
    }

    private sealed class SyncProgress(Action<OperationProgress> handler) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => handler(value);
    }
}
