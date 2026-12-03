using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Eslinga.Core.Configuration;
using Eslinga.Core.Logging;
using Eslinga.Core.Processes;
using Eslinga.Core.Security;

namespace Eslinga.Core.Engine;

public interface IInstallService
{
    Task<InstallResult> InstallAsync(
        ConfigLocations locations,
        InstallOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Installs Alpine WSL 2, Windows Docker CLI tools, mTLS certificates, expandable <c>data.vhdx</c>, and Docker Engine.
/// </summary>
public sealed partial class InstallService : IInstallService
{
    private readonly ConfigStore _configStore;
    private readonly IWslManager _wsl;
    private readonly IVhdxManager _vhdx;
    private readonly ICertificateService _certificates;
    private readonly IEnvironmentVariableService _environmentService;
    private readonly IScheduledTaskService _scheduledTaskService;
    private readonly ILifecycleService _lifecycleService;
    private readonly IAlpineReleaseClient _alpineClient;
    private readonly IProcessRunner _processRunner;
    private readonly IElevationService _elevationService;
    private readonly IEslingaLogger? _logger;
    private readonly string? _executablePathOverride;

    public InstallService(
        ConfigStore configStore,
        IWslManager wsl,
        IVhdxManager vhdx,
        ICertificateService certificates,
        IEnvironmentVariableService environmentService,
        IScheduledTaskService scheduledTaskService,
        ILifecycleService lifecycleService,
        IAlpineReleaseClient alpineClient,
        IProcessRunner processRunner,
        IElevationService? elevationService = null,
        IEslingaLogger? logger = null,
        string? executablePathOverride = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _wsl = wsl ?? throw new ArgumentNullException(nameof(wsl));
        _vhdx = vhdx ?? throw new ArgumentNullException(nameof(vhdx));
        _certificates = certificates ?? throw new ArgumentNullException(nameof(certificates));
        _environmentService = environmentService ?? throw new ArgumentNullException(nameof(environmentService));
        _scheduledTaskService = scheduledTaskService ?? throw new ArgumentNullException(nameof(scheduledTaskService));
        _lifecycleService = lifecycleService ?? throw new ArgumentNullException(nameof(lifecycleService));
        _alpineClient = alpineClient ?? throw new ArgumentNullException(nameof(alpineClient));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _elevationService = elevationService ?? new ElevationService();
        _logger = logger;
        _executablePathOverride = executablePathOverride;
    }

    [GeneratedRegex(@"(?m)^\s*State\s*:\s*Enabled\s*$")]
    private static partial Regex DismEnabledRegex();

    [GeneratedRegex(@"(?im)^\s*Restart Required\s*:\s*Yes\s*$")]
    private static partial Regex DismRestartRequiredRegex();

    [GeneratedRegex(@"^/mnt/(?=[a-z]/)")]
    private static partial Regex MntDrivePrefixRegex();

    public async Task<InstallResult> InstallAsync(
        ConfigLocations locations,
        InstallOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(locations);
        options ??= new InstallOptions();

        try
        {
            Report(progress, "install", "Loading configuration...", 1, 10);
            bool isNewConfig = !File.Exists(locations.ConfigPath);
            ConfigLoadResult initialLoad = _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);
            EslingaConfig config = initialLoad.Config;

            if (isNewConfig && await _wsl.DistroExistsAsync(config.DistributionName, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"A distribution named '{config.DistributionName}' already exists, but there was no local configuration. It was not adopted automatically.");
            }

            string rawVhdx = !string.IsNullOrWhiteSpace(options.DataVhdxPath)
                ? options.DataVhdxPath.Trim().Trim('"')
                : initialLoad.Paths.DataVhdx;

            if (isNewConfig &&
                string.IsNullOrWhiteSpace(options.DataVhdxPath) &&
                !options.NonInteractive &&
                options.PromptDataVhdxPath is not null)
            {
                string? prompted = options.PromptDataVhdxPath(rawVhdx);
                if (!string.IsNullOrWhiteSpace(prompted))
                {
                    rawVhdx = prompted.Trim().Trim('"');
                }
            }

            string fullDataVhdx = Path.GetFullPath(rawVhdx);
            if (!fullDataVhdx.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The data VHDX path must end in .vhdx.");
            }

            string portableVhdx = PathResolver.ConvertToPortablePath(locations.EtcDirectory, fullDataVhdx);
            config = WithDataVhdxPath(config, portableVhdx);
            ResolvedConfigPaths paths = PathResolver.ResolveAll(config, locations.EtcDirectory);

            Report(progress, "install", "Checking WSL 2 prerequisites...", 2, 10);
            bool restartNeeded = await EnsureWslPrerequisitesAsync(cancellationToken).ConfigureAwait(false);
            if (restartNeeded)
            {
                await _configStore.SaveAtomicAsync(locations.ConfigPath, config, cancellationToken).ConfigureAwait(false);
                const string rebootMessage = "Windows must be restarted to finish enabling WSL 2 features. Run 'eslinga install' again after restarting.";
                _logger?.Warning(LogChannel.App, "install", rebootMessage);
                return new InstallResult(
                    Succeeded: false,
                    ExitCode: 3010,
                    Message: rebootMessage,
                    RestartRequired: true,
                    DistributionName: config.DistributionName,
                    DataVhdxPath: paths.DataVhdx);
            }

            Report(progress, "install", "Updating WSL and setting WSL 2 as default...", 3, 10);
            await _wsl.UpdateWslAsync(cancellationToken).ConfigureAwait(false);
            await _wsl.SetDefaultVersion2Async(cancellationToken).ConfigureAwait(false);

            Report(progress, "install", "Checking Windows Docker CLI tools...", 4, 10);
            await EnsureWindowsDockerCliAsync(config, progress, cancellationToken).ConfigureAwait(false);
            _environmentService.SetComposeWindowsPathConversion();

            Report(progress, "install", "Resolving Alpine Linux release...", 5, 10);
            ResolvedAlpineRelease release = await _alpineClient.ResolveReleaseAsync(config.Alpine, cancellationToken).ConfigureAwait(false);
            config = WithAlpineRelease(config, release);
            await _configStore.SaveAtomicAsync(locations.ConfigPath, config, cancellationToken).ConfigureAwait(false);

            EnsureRuntimeDirectories(paths);

            string rootfsFileName = Path.GetFileName(new Uri(release.RootfsUrl).AbsolutePath);
            if (string.IsNullOrWhiteSpace(rootfsFileName))
            {
                rootfsFileName = $"alpine-minirootfs-{release.Version}-{config.Alpine.Architecture}.tar.gz";
            }

            string downloadPath = Path.Combine(paths.Downloads, rootfsFileName);
            bool needsDownload = !File.Exists(downloadPath) ||
                !await VerifyFileSha256Async(downloadPath, release.RootfsSha256, cancellationToken).ConfigureAwait(false);

            if (needsDownload)
            {
                Report(progress, "install", $"Downloading Alpine {release.Version}...", 6, 10);
                await _alpineClient.DownloadFileAsync(release.RootfsUrl, downloadPath, cancellationToken).ConfigureAwait(false);
                if (!await VerifyFileSha256Async(downloadPath, release.RootfsSha256, cancellationToken).ConfigureAwait(false))
                {
                    TryDeleteFile(downloadPath);
                    throw new InvalidOperationException("The Alpine download does not match the official SHA-256.");
                }
            }

            Report(progress, "install", $"Configuring WSL distribution '{config.DistributionName}'...", 7, 10);
            if (!await _wsl.DistroExistsAsync(config.DistributionName, cancellationToken).ConfigureAwait(false))
            {
                await _wsl.ImportDistroAsync(config.DistributionName, paths.DistributionDirectory, downloadPath, cancellationToken)
                    .ConfigureAwait(false);
            }

            TryDeleteFile(downloadPath);

            string mirror = config.Alpine.Mirror.TrimEnd('/');
            string branch = release.Branch;
            await _wsl.RunScriptAsync(config.DistributionName, BuildAlpineProvisionScript(mirror, branch), cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            // Restart the distro so WSL applies automount.root=/ before Windows/WSL drive path verification.
            await _wsl.TerminateDistroAsync(config.DistributionName, cancellationToken).ConfigureAwait(false);

            string clientCertWsl = MntDrivePrefixRegex().Replace(PathResolver.ConvertToWslPath(paths.ClientCertificates), "/");
            string expectedDriveMount = "/" + clientCertWsl.Split('/', StringSplitOptions.RemoveEmptyEntries)[0];
            string detectedMount = await _wsl.RunCommandOutputAsync(
                config.DistributionName,
                $"findmnt -n -T {WslManager.QuoteShellArg(clientCertWsl)} -o TARGET",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!string.Equals(detectedMount.Trim(), expectedDriveMount, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"WSL did not mount the drive for '{paths.ClientCertificates}' at '{expectedDriveMount}' (detected mount: '{detectedMount.Trim()}').");
            }

            Report(progress, "install", "Generating mTLS certificates...", 8, 10);
            string identity = _elevationService.GetCurrentUser().AccountName;
            await _certificates.EnsureCertificatesAsync(
                config.DistributionName,
                paths.ClientCertificates,
                config.Tls.ValidityDays,
                identity,
                cancellationToken).ConfigureAwait(false);

            Report(progress, "install", $"Preparing Docker data disk '{paths.DataVhdx}'...", 9, 10);
            if (!File.Exists(paths.DataVhdx))
            {
                await _vhdx.InitializeAndFormatNewVhdxAsync(
                    config.DistributionName,
                    paths.DataVhdx,
                    config.Storage.MaximumSizeGB,
                    config.Storage.Label,
                    cancellationToken).ConfigureAwait(false);
            }

            await _vhdx.MountAndVerifyAsync(
                config.DistributionName,
                paths.DataVhdx,
                config.Storage.Label,
                config.Storage.MountPoint,
                config.Storage.DockerDataRoot,
                cancellationToken).ConfigureAwait(false);

            await _wsl.RunScriptAsync(
                config.DistributionName,
                "set -eu\nmkdir -p /etc/docker\nrc-service docker stop >/dev/null 2>&1 || true",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (config.WindowsCli.SetEnvironmentVariables)
            {
                _environmentService.SetDockerClientEnvironment(config, paths, persist: true);
            }

            ConfigLoadResult savedConfigResult = new(config, paths, locations.ConfigPath, locations.EtcDirectory, LoadedFromUserFile: true);

            Report(progress, "install", "Registering startup task and validating Docker Engine...", 10, 10);
            await _scheduledTaskService.EnableAsync(savedConfigResult, _executablePathOverride, progress, cancellationToken)
                .ConfigureAwait(false);

            StartResult startResult = await _lifecycleService.StartAsync(
                savedConfigResult,
                new StartOptions(NonInteractive: true),
                progress,
                cancellationToken).ConfigureAwait(false);

            if (!startResult.Succeeded)
            {
                throw new InvalidOperationException($"Installation finished, but startup validation failed: {startResult.Message}");
            }

            ProcessRunResult helloResult = await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "docker.exe",
                Arguments = ["run", "--rm", "hello-world"]
            }, cancellationToken).ConfigureAwait(false);

            if (!helloResult.Succeeded)
            {
                throw new InvalidOperationException(
                    $"Docker Engine is active, but the hello-world test failed (exit code {helloResult.ExitCode}): {helloResult.StandardError.Trim()}");
            }

            string dockerHost = _environmentService.GetDockerHostValue(config);
            string successMessage = $"Installation completed. Distribution: {config.DistributionName}, Docker data: {paths.DataVhdx}, DOCKER_HOST: {dockerHost}";
            _logger?.Info(LogChannel.App, "install", successMessage);

            return new InstallResult(
                Succeeded: true,
                ExitCode: 0,
                Message: successMessage,
                RestartRequired: false,
                DistributionName: config.DistributionName,
                DataVhdxPath: paths.DataVhdx,
                DockerHost: dockerHost);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.Error(LogChannel.App, "install", ex.Message);
            return new InstallResult(Succeeded: false, ExitCode: 1, Message: ex.Message);
        }
    }

    private async Task<bool> EnsureWslPrerequisitesAsync(CancellationToken cancellationToken)
    {
        if (await _wsl.IsWslOperationalAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        bool restartNeeded = false;
        string[] features = ["Microsoft-Windows-Subsystem-Linux", "VirtualMachinePlatform"];

        foreach (string featureName in features)
        {
            ProcessRunResult queryResult = await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "dism.exe",
                Arguments = ["/Online", "/Get-FeatureInfo", $"/FeatureName:{featureName}", "/English"]
            }, cancellationToken).ConfigureAwait(false);

            if (!queryResult.Succeeded)
            {
                throw new InvalidOperationException(
                    $"DISM could not query '{featureName}' (exit code {queryResult.ExitCode}): {queryResult.StandardError.Trim()}");
            }

            if (DismEnabledRegex().IsMatch(queryResult.StandardOutput))
            {
                continue;
            }

            ProcessRunResult enableResult = await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "dism.exe",
                Arguments = ["/Online", "/Enable-Feature", $"/FeatureName:{featureName}", "/All", "/NoRestart", "/English"]
            }, cancellationToken).ConfigureAwait(false);

            if (enableResult.ExitCode is not 0 and not 3010)
            {
                throw new InvalidOperationException(
                    $"DISM could not enable '{featureName}' (exit code {enableResult.ExitCode}): {enableResult.StandardError.Trim()}");
            }

            if (enableResult.ExitCode == 3010 || DismRestartRequiredRegex().IsMatch(enableResult.StandardOutput))
            {
                restartNeeded = true;
            }
        }

        return restartNeeded;
    }

    private async Task EnsureWindowsDockerCliAsync(
        EslingaConfig config,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        (string Command, string PackageId, string DisplayName)[] requiredTools =
        [
            ("docker.exe", "Docker.DockerCLI", "Docker CLI"),
            (config.WindowsCli.ComposeExecutable, "Docker.DockerCompose", "Docker Compose"),
            ("docker-credential-wincred.exe", "Docker.docker-credential-wincred", "Docker Credential Helper for Windows")
        ];

        _environmentService.RefreshProcessPath();

        foreach ((string command, string packageId, string displayName) in requiredTools)
        {
            if (await IsCommandAvailableAsync(command, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (TryEnableWingetPortableCommand(packageId, command) &&
                await IsCommandAvailableAsync(command, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (!config.WindowsCli.InstallWithWinget)
            {
                throw new InvalidOperationException($"{displayName} is not installed and windowsCli.installWithWinget is false.");
            }

            if (!await IsCommandAvailableAsync("winget.exe", cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"{displayName} is not installed and winget.exe is unavailable.");
            }

            progress?.Report(new OperationProgress("install", $"Installing {displayName} through Winget..."));
            ProcessRunResult wingetResult = await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "winget.exe",
                Arguments = ["install", "--id", packageId, "--exact", "--silent", "--accept-package-agreements", "--accept-source-agreements"]
            }, cancellationToken).ConfigureAwait(false);

            _environmentService.RefreshProcessPath();
            TryEnableWingetPortableCommand(packageId, command);

            if (!await IsCommandAvailableAsync(command, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"Winget did not make '{command}' available for '{packageId}' (exit code {wingetResult.ExitCode}).");
            }
        }
    }

    private async Task<bool> IsCommandAvailableAsync(string command, CancellationToken cancellationToken)
    {
        ProcessRunResult result = await _processRunner.RunAsync(new ProcessRunRequest
        {
            FileName = "where.exe",
            Arguments = [command]
        }, cancellationToken).ConfigureAwait(false);

        return result.Succeeded;
    }

    private bool TryEnableWingetPortableCommand(string packageId, string command)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return false;
        }

        string wingetRoot = Path.Combine(localAppData, "Microsoft", "WinGet");
        List<string> discoveredDirectories = [];

        string linksDir = Path.Combine(wingetRoot, "Links");
        if (File.Exists(Path.Combine(linksDir, command)))
        {
            discoveredDirectories.Add(linksDir);
        }

        if (discoveredDirectories.Count == 0)
        {
            string packagesDir = Path.Combine(wingetRoot, "Packages");
            if (Directory.Exists(packagesDir))
            {
                foreach (string packageDir in Directory.EnumerateDirectories(packagesDir, $"{packageId}_*"))
                {
                    string? match = Directory.EnumerateFiles(packageDir, command, SearchOption.AllDirectories)
                        .OrderBy(path => path.Length)
                        .FirstOrDefault();
                    if (!string.IsNullOrEmpty(match))
                    {
                        string? dir = Path.GetDirectoryName(match);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            discoveredDirectories.Add(dir);
                        }
                    }
                }
            }
        }

        if (discoveredDirectories.Count == 0)
        {
            return false;
        }

        foreach (string dir in discoveredDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            _environmentService.AddDirectoryToUserPath(dir);
        }

        _environmentService.RefreshProcessPath();
        return true;
    }

    private static async Task<bool> VerifyFileSha256Async(string filePath, string expectedSha256, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        string actual = Convert.ToHexString(hash);
        return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildAlpineProvisionScript(string mirror, string branch)
    {
        string mainRepo = WslManager.QuoteShellArg($"{mirror}/{branch}/main");
        string communityRepo = WslManager.QuoteShellArg($"{mirror}/{branch}/community");

        return $"""
            set -eux
            printf '%s\n' {mainRepo} {communityRepo} > /etc/apk/repositories
            apk update
            apk add --no-cache openrc docker docker-cli docker-cli-compose openssl e2fsprogs util-linux ca-certificates
            rc-update add docker default || true
            rc-service docker stop >/dev/null 2>&1 || true
            mkdir -p /run/openrc
            touch /run/openrc/softlevel
            mkdir -p /etc/network
            cat > /etc/network/interfaces <<'EOF'
            auto lo
            iface lo inet loopback
            EOF
            cat > /etc/wsl.conf <<'EOF'
            [automount]
            enabled=true
            root=/

            [user]
            default=root
            EOF
            """;
    }

    private static void EnsureRuntimeDirectories(ResolvedConfigPaths paths)
    {
        Directory.CreateDirectory(paths.DistributionDirectory);
        Directory.CreateDirectory(paths.Downloads);
        Directory.CreateDirectory(paths.Logs);
        Directory.CreateDirectory(paths.Backups);
        Directory.CreateDirectory(paths.ClientCertificates);
    }

    private static EslingaConfig WithDataVhdxPath(EslingaConfig source, string portableDataVhdx) => new()
    {
        SchemaVersion = source.SchemaVersion,
        DistributionName = source.DistributionName,
        Paths = new PathsConfig
        {
            DistributionDirectory = source.Paths.DistributionDirectory,
            DataVhdx = portableDataVhdx,
            Downloads = source.Paths.Downloads,
            Logs = source.Paths.Logs,
            Backups = source.Paths.Backups,
            ClientCertificates = source.Paths.ClientCertificates
        },
        Storage = source.Storage,
        StartupTask = source.StartupTask,
        LanExposure = source.LanExposure,
        WindowsCli = source.WindowsCli,
        Tls = source.Tls,
        Alpine = source.Alpine
    };

    private static EslingaConfig WithAlpineRelease(EslingaConfig source, ResolvedAlpineRelease release) => new()
    {
        SchemaVersion = source.SchemaVersion,
        DistributionName = source.DistributionName,
        Paths = source.Paths,
        Storage = source.Storage,
        StartupTask = source.StartupTask,
        LanExposure = source.LanExposure,
        WindowsCli = source.WindowsCli,
        Tls = source.Tls,
        Alpine = new AlpineConfig
        {
            Mirror = source.Alpine.Mirror,
            ReleaseChannel = source.Alpine.ReleaseChannel,
            Architecture = source.Alpine.Architecture,
            Version = release.Version,
            Branch = release.Branch,
            RootfsUrl = release.RootfsUrl,
            RootfsSha256 = release.RootfsSha256
        }
    };

    private void Report(IProgress<OperationProgress>? progress, string stage, string message, int step, int total)
    {
        _logger?.Info(LogChannel.App, stage, message);
        progress?.Report(new OperationProgress(stage, message, step, total));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
