using Eslinga.Core.Configuration;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Engine;

public interface IMaintenanceService
{
    Task<UpdateResult> UpdateAsync(
        ConfigLoadResult configResult,
        UpdateOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<UninstallResult> UninstallAsync(
        ConfigLoadResult configResult,
        UninstallOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Handles distribution backup/package updates and safe uninstallation with data preservation by default.
/// </summary>
public sealed class MaintenanceService : IMaintenanceService
{
    private readonly IWslManager _wsl;
    private readonly IVhdxManager _vhdx;
    private readonly ILifecycleService _lifecycleService;
    private readonly IScheduledTaskService _scheduledTaskService;
    private readonly ILanExposureBridge _lanExposure;
    private readonly IEnvironmentVariableService _environmentService;
    private readonly IEslingaLogger? _logger;
    private readonly TimeProvider _timeProvider;

    public MaintenanceService(
        IWslManager wsl,
        IVhdxManager vhdx,
        ILifecycleService lifecycleService,
        IScheduledTaskService scheduledTaskService,
        ILanExposureBridge lanExposure,
        IEnvironmentVariableService environmentService,
        IEslingaLogger? logger = null,
        TimeProvider? timeProvider = null)
    {
        _wsl = wsl ?? throw new ArgumentNullException(nameof(wsl));
        _vhdx = vhdx ?? throw new ArgumentNullException(nameof(vhdx));
        _lifecycleService = lifecycleService ?? throw new ArgumentNullException(nameof(lifecycleService));
        _scheduledTaskService = scheduledTaskService ?? throw new ArgumentNullException(nameof(scheduledTaskService));
        _lanExposure = lanExposure ?? throw new ArgumentNullException(nameof(lanExposure));
        _environmentService = environmentService ?? throw new ArgumentNullException(nameof(environmentService));
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<UpdateResult> UpdateAsync(
        ConfigLoadResult configResult,
        UpdateOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configResult);
        options ??= new UpdateOptions();

        EslingaConfig config = configResult.Config;
        ResolvedConfigPaths paths = configResult.Paths;
        string distro = config.DistributionName;

        try
        {
            if (!await _wsl.DistroExistsAsync(distro, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"The distribution '{distro}' does not exist.");
            }

            Report(progress, "update", "Preparing Docker Engine before update...", 1, 5);
            StartResult prepareStart = await _lifecycleService.StartAsync(
                configResult,
                new StartOptions(NonInteractive: true),
                progress,
                cancellationToken).ConfigureAwait(false);

            if (!prepareStart.Succeeded)
            {
                throw new InvalidOperationException($"Could not prepare Docker before updating: {prepareStart.Message}");
            }

            string beforeVersions = await GetEngineVersionsAsync(distro, cancellationToken).ConfigureAwait(false);
            progress?.Report(new OperationProgress("update", $"Current versions: {beforeVersions.Replace('\n', ';')}", 1, 5));

            string? backupPath = null;
            if (!options.SkipBackup)
            {
                Directory.CreateDirectory(paths.Backups);
                string timestamp = _timeProvider.GetLocalNow().ToString("yyyyMMdd-HHmmss");
                backupPath = Path.Combine(paths.Backups, $"dockerd-{timestamp}.tar");
                Report(progress, "update", $"Exporting distribution backup to '{backupPath}'...", 2, 5);

                await _wsl.RunScriptAsync(distro, "rc-service docker stop || true", throwOnError: false, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                await _wsl.TerminateDistroAsync(distro, cancellationToken).ConfigureAwait(false);

                try
                {
                    await _wsl.ExportDistroAsync(distro, backupPath, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new InvalidOperationException($"Could not export the backup; the update was canceled. {ex.Message}", ex);
                }
            }

            Report(progress, "update", "Mounting data VHDX and upgrading Alpine/Docker packages...", 3, 5);
            await _vhdx.MountAndVerifyAsync(
                distro,
                paths.DataVhdx,
                config.Storage.Label,
                config.Storage.MountPoint,
                config.Storage.DockerDataRoot,
                cancellationToken).ConfigureAwait(false);

            string expectedBranch = config.Alpine.Branch ?? string.Empty;
            string branchCheck = string.IsNullOrWhiteSpace(expectedBranch)
                ? string.Empty
                : $"grep -q {WslManager.QuoteShellArg($"/{expectedBranch}/")} /etc/apk/repositories\n";

            string upgradeScript = $"""
                set -eux
                {branchCheck}rc-service docker stop || true
                apk update
                apk upgrade --available
                apk add --upgrade docker docker-cli docker-cli-compose
                """;
            await _wsl.RunScriptAsync(distro, upgradeScript, cancellationToken: cancellationToken).ConfigureAwait(false);

            Report(progress, "update", "Restarting Docker Engine...", 4, 5);
            StartResult restartStart = await _lifecycleService.StartAsync(
                configResult,
                new StartOptions(NonInteractive: true),
                progress,
                cancellationToken).ConfigureAwait(false);

            if (!restartStart.Succeeded)
            {
                throw new InvalidOperationException($"The update finished, but Docker did not start correctly again: {restartStart.Message}");
            }

            string afterVersions = await GetEngineVersionsAsync(distro, cancellationToken).ConfigureAwait(false);
            string summary = $"Update completed. {afterVersions.Replace('\n', ';')}";
            Report(progress, "update", summary, 5, 5);

            return new UpdateResult(
                Succeeded: true,
                Message: summary,
                BeforeVersions: beforeVersions,
                AfterVersions: afterVersions,
                BackupPath: backupPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.Error(LogChannel.App, "update", ex.Message);
            return new UpdateResult(Succeeded: false, Message: ex.Message);
        }
    }

    public async Task<UninstallResult> UninstallAsync(
        ConfigLoadResult configResult,
        UninstallOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configResult);
        options ??= new UninstallOptions();

        EslingaConfig config = configResult.Config;
        ResolvedConfigPaths paths = configResult.Paths;
        string distro = config.DistributionName;

        try
        {
            bool dataExists = File.Exists(paths.DataVhdx);
            bool deleteData = false;
            if (dataExists)
            {
                deleteData = options.DeleteDockerData;
                if (!deleteData && !options.NonInteractive && options.ConfirmDeleteDockerData is not null)
                {
                    deleteData = options.ConfirmDeleteDockerData(paths.DataVhdx);
                }
            }

            Report(progress, "uninstall", "Removing scheduled tasks and LAN exposure rules...", 1, 5);
            await _scheduledTaskService.UnregisterTaskAsync(config.StartupTask.Name, cancellationToken).ConfigureAwait(false);
            await _lanExposure.StopAndClearAsync(config, cancellationToken).ConfigureAwait(false);
            await _scheduledTaskService.UnregisterTaskAsync(config.LanExposure.TaskName, cancellationToken).ConfigureAwait(false);

            Report(progress, "uninstall", $"Stopping and unregistering '{distro}'...", 2, 5);
            bool distroExists = await _wsl.DistroExistsAsync(distro, cancellationToken).ConfigureAwait(false);
            if (distroExists)
            {
                try
                {
                    string stopScript = $"rc-service docker stop || true; umount {WslManager.QuoteShellArg(config.Storage.MountPoint)} || true";
                    await _wsl.RunScriptAsync(distro, stopScript, throwOnError: false, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.Warning(LogChannel.App, "uninstall", ex.Message);
                }

                try
                {
                    await _wsl.TerminateDistroAsync(distro, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Distribution may already be stopped.
                }
            }

            if (dataExists)
            {
                try
                {
                    await _vhdx.UnmountAsync(paths.DataVhdx, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // VHDX may already be detached.
                }
            }

            if (distroExists)
            {
                await _wsl.UnregisterDistroAsync(distro, cancellationToken).ConfigureAwait(false);
            }

            Report(progress, "uninstall", "Cleaning up runtime files and environment variables...", 3, 5);
            CleanupDistributionDirectory(configResult.EtcDirectory, paths.DistributionDirectory);
            _environmentService.ClearManagedEnvironment(config);
            CleanupClientCertificates(paths.ClientCertificates);

            Report(progress, "uninstall", "Finalizing data and configuration disposition...", 4, 5);
            bool dataDeleted = false;
            if (dataExists)
            {
                if (deleteData)
                {
                    File.Delete(paths.DataVhdx);
                    dataDeleted = true;
                    _logger?.Warning(LogChannel.App, "uninstall", $"The data VHDX was deleted: {paths.DataVhdx}");
                }
                else
                {
                    _logger?.Info(LogChannel.App, "uninstall", $"Docker data preserved at: {paths.DataVhdx}");
                }
            }

            bool configRemoved = false;
            if (options.RemoveConfiguration && File.Exists(configResult.ConfigPath))
            {
                File.Delete(configResult.ConfigPath);
                configRemoved = true;
            }

            const string completedMessage = "Uninstallation completed.";
            Report(progress, "uninstall", completedMessage, 5, 5);

            return new UninstallResult(
                Succeeded: true,
                Message: completedMessage,
                DataVhdxDeleted: dataDeleted,
                ConfigurationRemoved: configRemoved);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.Error(LogChannel.App, "uninstall", ex.Message);
            return new UninstallResult(Succeeded: false, Message: ex.Message);
        }
    }

    private async Task<string> GetEngineVersionsAsync(string distro, CancellationToken cancellationToken)
    {
        return await _wsl.RunCommandOutputAsync(
            distro,
            "printf 'Alpine '; cat /etc/alpine-release; docker version --format 'Docker {{.Server.Version}}'; docker compose version",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private void CleanupDistributionDirectory(string etcDirectory, string distributionDirectory)
    {
        string fullDistroDir = Path.GetFullPath(distributionDirectory);
        if (!Directory.Exists(fullDistroDir))
        {
            return;
        }

        string runtimeRoot = Path.GetFullPath(Path.Combine(etcDirectory, "..", "runtime"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (fullDistroDir.StartsWith(runtimeRoot, StringComparison.OrdinalIgnoreCase))
        {
            Directory.Delete(fullDistroDir, recursive: true);
        }
        else
        {
            _logger?.Warning(LogChannel.App, "uninstall", $"The external directory was not removed: {fullDistroDir}");
        }
    }

    private static void CleanupClientCertificates(string clientCertDirectory)
    {
        string fullCertDir = Path.GetFullPath(clientCertDirectory);
        foreach (string fileName in new[] { "ca.pem", "cert.pem", "key.pem" })
        {
            string filePath = Path.Combine(fullCertDir, fileName);
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }

        if (Directory.Exists(fullCertDir) && !Directory.EnumerateFileSystemEntries(fullCertDir).Any())
        {
            Directory.Delete(fullCertDir, recursive: false);
        }
    }

    private void Report(IProgress<OperationProgress>? progress, string stage, string message, int step, int total)
    {
        _logger?.Info(LogChannel.App, stage, message);
        progress?.Report(new OperationProgress(stage, message, step, total));
    }
}
