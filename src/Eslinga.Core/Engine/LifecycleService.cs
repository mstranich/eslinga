using System.Text;
using System.Text.Json;
using Eslinga.Core.Configuration;
using Eslinga.Core.Logging;
using Eslinga.Core.Processes;

namespace Eslinga.Core.Engine;

public interface ILifecycleService
{
    Task<StartResult> StartAsync(
        ConfigLoadResult configResult,
        StartOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<StopResult> StopAsync(
        ConfigLoadResult configResult,
        StopOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<RestartResult> RestartAsync(
        ConfigLoadResult configResult,
        RestartOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages starting, stopping, and restarting the Docker Engine inside the Alpine WSL 2 distribution.
/// </summary>
public sealed class LifecycleService : ILifecycleService
{
    private readonly IWslManager _wsl;
    private readonly IVhdxManager _vhdx;
    private readonly IHostNetworkResolver _networkResolver;
    private readonly IEnvironmentVariableService _environmentService;
    private readonly ILanExposureBridge _lanExposure;
    private readonly IProcessRunner _processRunner;
    private readonly IEslingaLogger? _logger;
    private readonly int _maxReadyAttempts;
    private readonly TimeSpan _readyPollInterval;

    public LifecycleService(
        IWslManager wsl,
        IVhdxManager vhdx,
        IHostNetworkResolver networkResolver,
        IEnvironmentVariableService environmentService,
        ILanExposureBridge lanExposure,
        IProcessRunner processRunner,
        IEslingaLogger? logger = null,
        int maxReadyAttempts = 30,
        TimeSpan? readyPollInterval = null)
    {
        _wsl = wsl ?? throw new ArgumentNullException(nameof(wsl));
        _vhdx = vhdx ?? throw new ArgumentNullException(nameof(vhdx));
        _networkResolver = networkResolver ?? throw new ArgumentNullException(nameof(networkResolver));
        _environmentService = environmentService ?? throw new ArgumentNullException(nameof(environmentService));
        _lanExposure = lanExposure ?? throw new ArgumentNullException(nameof(lanExposure));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _logger = logger;
        _maxReadyAttempts = Math.Max(1, maxReadyAttempts);
        _readyPollInterval = readyPollInterval ?? TimeSpan.FromSeconds(1);
    }

    public async Task<StartResult> StartAsync(
        ConfigLoadResult configResult,
        StartOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configResult);
        EslingaConfig config = configResult.Config;
        ResolvedConfigPaths paths = configResult.Paths;
        string distro = config.DistributionName;

        try
        {
            if (!await _wsl.DistroExistsAsync(distro, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"The distribution '{distro}' does not exist.");
            }

            Report(progress, LogChannel.Start, "start", "Mounting the data VHDX...", 1, 5);
            await _vhdx.MountAndVerifyAsync(
                distro,
                paths.DataVhdx,
                config.Storage.Label,
                config.Storage.MountPoint,
                config.Storage.DockerDataRoot,
                cancellationToken).ConfigureAwait(false);

            string windowsHostAddress = await _networkResolver
                .ResolveWindowsHostAddressAsync(distro, cancellationToken)
                .ConfigureAwait(false);
            Report(progress, LogChannel.Start, "start", $"Configuring host-gateway for Windows at {windowsHostAddress}...", 2, 5);

            bool engineWasRunning = await _wsl.IsDockerEngineRunningAsync(distro, cancellationToken).ConfigureAwait(false);
            bool daemonConfigChanged = await ApplyDaemonConfigurationAsync(config, windowsHostAddress, cancellationToken)
                .ConfigureAwait(false);

            Report(progress, LogChannel.Start, "start", "Starting Docker Engine...", 3, 5);
            string startScript = BuildStartDockerScript(
                config.Storage.MountPoint,
                config.Storage.DockerDataRoot,
                daemonConfigChanged);
            await _wsl.RunScriptAsync(distro, startScript, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (engineWasRunning && daemonConfigChanged)
            {
                LogInfo("start", "Docker Engine was restarted to apply the new host-gateway target.");
            }

            Report(progress, LogChannel.Start, "start", "Waiting for Docker Engine readiness...", 4, 5);
            await WaitForWslDockerReadyAsync(distro, cancellationToken).ConfigureAwait(false);
            await _wsl.EnsureDistroKeepAliveAsync(distro, cancellationToken).ConfigureAwait(false);

            _environmentService.SetDockerClientEnvironment(config, paths, persist: false);
            await WaitForWindowsTlsDockerReadyAsync(cancellationToken).ConfigureAwait(false);

            string readyMessage = $"Docker Engine is ready. host-gateway points to Windows ({windowsHostAddress}).";
            LogInfo("start", readyMessage);

            if (config.LanExposure.Enabled)
            {
                Report(progress, LogChannel.Start, "start", $"Syncing LAN exposure on {windowsHostAddress}...", 5, 5);
                await _lanExposure.OnEngineStartedAsync(config, windowsHostAddress, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Report(progress, LogChannel.Start, "start", readyMessage, 5, 5);
            }

            return new StartResult(
                Succeeded: true,
                Message: readyMessage,
                WindowsHostAddress: windowsHostAddress,
                DaemonConfigChanged: daemonConfigChanged);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.Error(LogChannel.Start, "start", ex.Message);
            return new StartResult(Succeeded: false, Message: ex.Message);
        }
    }

    public async Task<StopResult> StopAsync(
        ConfigLoadResult configResult,
        StopOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configResult);
        options ??= new StopOptions();
        EslingaConfig config = configResult.Config;
        string distro = config.DistributionName;

        try
        {
            if (!await _wsl.DistroExistsAsync(distro, cancellationToken).ConfigureAwait(false))
            {
                string notInstalled = $"Docker Engine is not installed: distribution '{distro}'.";
                progress?.Report(new OperationProgress("stop", notInstalled));
                return new StopResult(Succeeded: true, Message: notInstalled, WasRunning: false);
            }

            Report(progress, LogChannel.Start, "stop", "Cleaning up LAN exposure rules...", 1, 2);
            IReadOnlyList<string> removedRules = await _lanExposure
                .StopAndClearAsync(config, cancellationToken)
                .ConfigureAwait(false);

            if (removedRules.Count > 0)
            {
                LogInfo("stop", $"Removed LAN exposure for: {string.Join(", ", removedRules)}");
            }

            if (options.Force)
            {
                _logger?.Warning(LogChannel.Start, "stop", "Stopping Docker Engine immediately; in-progress operations will be interrupted.");
                progress?.Report(new OperationProgress("stop", "Terminating WSL distribution...", 2, 2));
                await _wsl.TerminateDistroAsync(distro, cancellationToken).ConfigureAwait(false);
                const string forcedMessage = "Docker Engine was stopped immediately.";
                LogInfo("stop", forcedMessage);
                progress?.Report(new OperationProgress("stop", forcedMessage, 2, 2));
                return new StopResult(Succeeded: true, Message: forcedMessage, WasRunning: true, RemovedLanRules: removedRules);
            }

            bool isRunning = await _wsl.IsDockerEngineRunningAsync(distro, cancellationToken).ConfigureAwait(false);
            if (!isRunning)
            {
                const string alreadyStopped = "Docker Engine is already stopped.";
                LogInfo("stop", alreadyStopped);
                progress?.Report(new OperationProgress("stop", alreadyStopped, 2, 2));
                return new StopResult(Succeeded: true, Message: alreadyStopped, WasRunning: false, RemovedLanRules: removedRules);
            }

            Report(progress, LogChannel.Start, "stop", "Stopping Docker Engine gracefully...", 2, 2);
            await _wsl.RunScriptAsync(distro, "rc-service docker stop", cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await _wsl.StopDistroKeepAliveAsync(distro, cancellationToken).ConfigureAwait(false);
            const string stoppedMessage = "Docker Engine is stopped.";
            LogInfo("stop", stoppedMessage);
            progress?.Report(new OperationProgress("stop", stoppedMessage, 2, 2));
            return new StopResult(Succeeded: true, Message: stoppedMessage, WasRunning: true, RemovedLanRules: removedRules);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.Error(LogChannel.Start, "stop", ex.Message);
            return new StopResult(Succeeded: false, Message: ex.Message);
        }
    }

    public async Task<RestartResult> RestartAsync(
        ConfigLoadResult configResult,
        RestartOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configResult);
        options ??= new RestartOptions();

        StopResult stopResult = await StopAsync(
            configResult,
            new StopOptions(Force: options.Force),
            progress,
            cancellationToken).ConfigureAwait(false);

        if (!stopResult.Succeeded)
        {
            string message = $"Could not stop Docker Engine; it will not be started. {stopResult.Message}";
            _logger?.Error(LogChannel.Start, "restart", message);
            return new RestartResult(Succeeded: false, Message: message);
        }

        StartResult startResult = await StartAsync(
            configResult,
            new StartOptions(NonInteractive: true),
            progress,
            cancellationToken).ConfigureAwait(false);

        return new RestartResult(
            Succeeded: startResult.Succeeded,
            Message: startResult.Message,
            StartResult: startResult);
    }

    private async Task<bool> ApplyDaemonConfigurationAsync(
        EslingaConfig config,
        string windowsHostAddress,
        CancellationToken cancellationToken)
    {
        if (!HostNetworkResolver.IsValidIpv4(windowsHostAddress))
        {
            throw new ArgumentException($"The Windows address is not a valid IPv4 address: {windowsHostAddress}", nameof(windowsHostAddress));
        }

        DockerDaemonConfig daemonConfig = new()
        {
            DataRoot = config.Storage.DockerDataRoot,
            Hosts =
            [
                "unix:///var/run/docker.sock",
                $"tcp://127.0.0.1:{config.WindowsCli.TlsPort}"
            ],
            HostGatewayIps = [windowsHostAddress]
        };

        string desiredJson = JsonSerializer.Serialize(daemonConfig, EslingaJsonContext.Default.DockerDaemonConfig).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        string currentJson = await _wsl.RunCommandOutputAsync(
            config.DistributionName,
            "cat /etc/docker/daemon.json 2>/dev/null || true",
            allowFailure: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        string normalizedCurrent = string.IsNullOrWhiteSpace(currentJson)
            ? string.Empty
            : currentJson.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd() + "\n";

        if (string.Equals(normalizedCurrent, desiredJson, StringComparison.Ordinal))
        {
            return false;
        }

        string base64Payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(desiredJson));
        string script = $"""
            set -eu
            mkdir -p /etc/docker /run/bare-docker
            printf '%s' '{base64Payload}' | base64 -d > /run/bare-docker/daemon.json.new
            dockerd --validate --config-file /run/bare-docker/daemon.json.new >/dev/null
            chmod 600 /run/bare-docker/daemon.json.new
            mv /run/bare-docker/daemon.json.new /run/bare-docker/daemon.json
            ln -sfn /run/bare-docker/daemon.json /etc/docker/daemon.json
            """;

        await _wsl.RunScriptAsync(config.DistributionName, script, cancellationToken: cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static string BuildStartDockerScript(string mountPoint, string dockerDataRoot, bool daemonConfigChanged)
    {
        string quotedMount = WslManager.QuoteShellArg(mountPoint);
        string quotedDataRootProbe = WslManager.QuoteShellArg(dockerDataRoot.TrimEnd('/') + "/");
        string quotedMountPrefix = WslManager.QuoteShellArg(mountPoint.TrimEnd('/') + "/");
        string restartFlag = daemonConfigChanged ? "true" : "false";

        return $"""
            set -eu
            mountpoint -q {quotedMount}
            test "$(findmnt -n -o FSTYPE {quotedMount})" = ext4
            case {quotedDataRootProbe} in {quotedMountPrefix}*) ;; *) echo 'data-root is outside the VHDX' >&2; exit 1;; esac
            mkdir -p /run/openrc
            touch /run/openrc/softlevel
            if rc-service docker status >/dev/null 2>&1; then
              if [ '{restartFlag}' = true ]; then
                rc-service docker restart
              fi
            else
              rc-service docker start
            fi
            """;
    }

    private async Task WaitForWslDockerReadyAsync(string distro, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < _maxReadyAttempts; attempt++)
        {
            string result = await _wsl.RunCommandOutputAsync(
                distro,
                "docker info >/dev/null 2>&1 && echo ready || true",
                allowFailure: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (string.Equals(result, "ready", StringComparison.Ordinal))
            {
                return;
            }

            if (attempt + 1 < _maxReadyAttempts && _readyPollInterval > TimeSpan.Zero)
            {
                await Task.Delay(_readyPollInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException($"Docker Engine did not respond within {_maxReadyAttempts} attempts.");
    }

    private async Task WaitForWindowsTlsDockerReadyAsync(CancellationToken cancellationToken)
    {
        ProcessRunResult probe = await _processRunner.RunAsync(new ProcessRunRequest
        {
            FileName = "where.exe",
            Arguments = ["docker.exe"]
        }, cancellationToken).ConfigureAwait(false);

        if (!probe.Succeeded)
        {
            return;
        }

        for (int attempt = 0; attempt < _maxReadyAttempts; attempt++)
        {
            ProcessRunResult versionResult = await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "docker.exe",
                Arguments = ["version"]
            }, cancellationToken).ConfigureAwait(false);

            if (versionResult.Succeeded)
            {
                return;
            }

            if (attempt + 1 < _maxReadyAttempts && _readyPollInterval > TimeSpan.Zero)
            {
                await Task.Delay(_readyPollInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException($"Docker works inside Alpine, but docker.exe could not connect over TLS within {_maxReadyAttempts} attempts.");
    }

    private void Report(
        IProgress<OperationProgress>? progress,
        LogChannel channel,
        string category,
        string message,
        int step,
        int total)
    {
        _logger?.Info(channel, category, message);
        progress?.Report(new OperationProgress(category, message, step, total));
    }

    private void LogInfo(string category, string message)
        => _logger?.Info(LogChannel.Start, category, message);
}
