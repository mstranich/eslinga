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

            Report(progress, "uninstall", "Cleaning up runtime files, downloads, certificates, and environment variables...", 3, 5);
            CleanupDistributionDirectory(paths.DistributionDirectory);
            CleanupDownloadsDirectory(paths.Downloads);
            _environmentService.ClearManagedEnvironment(config);
            CleanupClientCertificates(paths.ClientCertificates);

            Report(progress, "uninstall", "Finalizing data, backups, and configuration disposition...", 4, 5);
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

            bool backupsDeleted = CleanupBackupsDirectory(paths.Backups, options.DeleteBackups);

            bool configRemoved = false;
            if (options.RemoveConfiguration && File.Exists(configResult.ConfigPath))
            {
                File.Delete(configResult.ConfigPath);
                configRemoved = true;
            }

            const string completedMessage = "Uninstallation completed.";
            Report(progress, "uninstall", completedMessage, 5, 5);

            // Clean logs last so step 4-5 log messages do not recreate runtime/logs/app.log.
            CleanupLogsDirectory(paths.Logs);

            return new UninstallResult(
                Succeeded: true,
                Message: completedMessage,
                DataVhdxDeleted: dataDeleted,
                BackupsDeleted: backupsDeleted,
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

    private void CleanupDistributionDirectory(string distributionDirectory)
        => CleanupDirectoryBestEffort(distributionDirectory, "distribution directory");

    private void CleanupDownloadsDirectory(string downloadsDirectory)
        => CleanupDirectoryBestEffort(downloadsDirectory, "downloads directory");

    private void CleanupDirectoryBestEffort(string directoryPath, string label)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return;
        }

        string fullPath = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullPath))
        {
            return;
        }

        if (!IsSafeDirectoryToDelete(fullPath))
        {
            _logger?.Warning(LogChannel.App, "uninstall", $"Refused to delete protected directory: {fullPath}");
            return;
        }

        try
        {
            Directory.Delete(fullPath, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Warning(LogChannel.App, "uninstall", $"Could not delete {label} '{fullPath}': {ex.Message}");
        }
    }

    private void CleanupLogsDirectory(string logsDirectory)
    {
        if (string.IsNullOrWhiteSpace(logsDirectory))
        {
            return;
        }

        string fullLogsDir = Path.GetFullPath(logsDirectory);
        if (!Directory.Exists(fullLogsDir) || !IsSafeDirectoryToDelete(fullLogsDir))
        {
            return;
        }

        foreach (string filePath in Directory.EnumerateFiles(fullLogsDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.Delete(filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort: an active process (eslinga-gancho / eslinga-gui) may still hold a log handle.
                _logger?.Warning(LogChannel.App, "uninstall", $"Could not delete log file '{filePath}': {ex.Message}");
            }
        }

        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(fullLogsDir))
            {
                if (!Directory.EnumerateFileSystemEntries(subDir).Any())
                {
                    Directory.Delete(subDir, recursive: false);
                }
            }

            if (!Directory.EnumerateFileSystemEntries(fullLogsDir).Any())
            {
                Directory.Delete(fullLogsDir, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore locked subdirectories.
        }
    }

    private bool CleanupBackupsDirectory(string backupsDirectory, bool deleteBackups)
    {
        if (!deleteBackups || string.IsNullOrWhiteSpace(backupsDirectory))
        {
            return false;
        }

        string fullBackupsDir = Path.GetFullPath(backupsDirectory);
        if (!Directory.Exists(fullBackupsDir) || !IsSafeDirectoryToDelete(fullBackupsDir))
        {
            return false;
        }

        try
        {
            Directory.Delete(fullBackupsDir, recursive: true);
            _logger?.Warning(LogChannel.App, "uninstall", $"The backups directory was deleted: {fullBackupsDir}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Warning(LogChannel.App, "uninstall", $"Could not delete backups directory '{fullBackupsDir}': {ex.Message}");
            return false;
        }
    }

    private static bool IsSafeDirectoryToDelete(string fullPath)
    {
        string normalized = Path.GetFullPath(fullPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? root = Path.GetPathRoot(normalized)?
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.IsNullOrWhiteSpace(normalized) ||
            string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Environment.SpecialFolder[] protectedFolders =
        [
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.SystemX86,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonProgramFiles,
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.CommonApplicationData
        ];

        foreach (Environment.SpecialFolder folder in protectedFolders)
        {
            string protectedPath = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(protectedPath))
            {
                string normProtected = Path.GetFullPath(protectedPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(normalized, normProtected, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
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
