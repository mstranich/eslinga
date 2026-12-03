using Eslinga.Core.Configuration;
using Eslinga.Core.Engine;
using Eslinga.Tests.TestHelpers;
using Xunit;

namespace Eslinga.Tests;

public sealed class MaintenanceServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public MaintenanceServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eslinga-maint-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateAsync_CancelsWithoutModifyingDistroWhenBackupExportFails()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(config.Paths.DataVhdx)!);
        await File.WriteAllTextAsync(config.Paths.DataVhdx, "vhdx");

        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");
        runner.When(i => i.WslCommand?.Contains("blkid -L", StringComparison.Ordinal) == true, 0, stdout: "/dev/sdc");
        runner.When(i => i.WslCommand?.Contains("docker info", StringComparison.Ordinal) == true, 0, stdout: "ready");
        runner.When(i => i.FileName == "where.exe", 0, stdout: @"C:\tools\docker.exe");
        runner.When(i => i.WslCommand?.Contains("/etc/alpine-release", StringComparison.Ordinal) == true,
            0,
            stdout: "Alpine 3.24.1\nDocker 28.0.0\nDocker Compose v2.34.0");
        runner.When(i => i.FileName == "wsl.exe" && i.JoinedArguments.Contains("--export", StringComparison.Ordinal),
            1,
            stderr: "Disk full during export");

        MaintenanceService maintenance = CreateMaintenanceService(runner, out _);

        UpdateResult result = await maintenance.UpdateAsync(config, new UpdateOptions(SkipBackup: false));

        Assert.False(result.Succeeded);
        Assert.Contains("backup", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(runner.Invocations, i => i.DecodedWslScript?.Contains("apk upgrade", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task UpdateAsync_ExportsBackupAndUpgradesPackages()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(config.Paths.DataVhdx)!);
        await File.WriteAllTextAsync(config.Paths.DataVhdx, "vhdx");

        int versionCalls = 0;
        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");
        runner.When(i => i.WslCommand?.Contains("blkid -L", StringComparison.Ordinal) == true, 0, stdout: "/dev/sdc");
        runner.When(i => i.WslCommand?.Contains("docker info", StringComparison.Ordinal) == true, 0, stdout: "ready");
        runner.When(i => i.FileName == "where.exe", 0, stdout: @"C:\tools\docker.exe");
        runner.When(i => i.WslCommand?.Contains("/etc/alpine-release", StringComparison.Ordinal) == true, _ =>
        {
            versionCalls++;
            string output = versionCalls == 1
                ? "Alpine 3.24.0\nDocker 27.5.1\nDocker Compose v2.33.0"
                : "Alpine 3.24.1\nDocker 28.0.1\nDocker Compose v2.34.0";
            return new(0, output, string.Empty, TimeSpan.Zero, false);
        });

        MaintenanceService maintenance = CreateMaintenanceService(runner, out _);

        UpdateResult result = await maintenance.UpdateAsync(config, new UpdateOptions(SkipBackup: false));

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.BackupPath);
        Assert.Contains("dockerd-", result.BackupPath);
        Assert.Contains("Alpine 3.24.0", result.BeforeVersions);
        Assert.Contains("Alpine 3.24.1", result.AfterVersions);
        Assert.Contains(runner.Invocations, i => i.FileName == "wsl.exe" && i.JoinedArguments.Contains("--export bare-docker", StringComparison.Ordinal));
        Assert.Contains(runner.Invocations, i => i.DecodedWslScript?.Contains("apk upgrade --available", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task UninstallAsync_PreservesDataVhdxAndConfigByDefault()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        Directory.CreateDirectory(config.Paths.DistributionDirectory);
        await File.WriteAllTextAsync(Path.Combine(config.Paths.DistributionDirectory, "ext4.vhdx"), "distro");
        Directory.CreateDirectory(Path.GetDirectoryName(config.Paths.DataVhdx)!);
        await File.WriteAllTextAsync(config.Paths.DataVhdx, "user-docker-data");
        Directory.CreateDirectory(config.Paths.Downloads);
        await File.WriteAllTextAsync(Path.Combine(config.Paths.Downloads, "alpine-minirootfs.tar.gz"), "rootfs");
        Directory.CreateDirectory(config.Paths.ClientCertificates);
        await File.WriteAllTextAsync(Path.Combine(config.Paths.ClientCertificates, "ca.pem"), "ca");
        await File.WriteAllTextAsync(Path.Combine(config.Paths.ClientCertificates, "cert.pem"), "cert");
        await File.WriteAllTextAsync(Path.Combine(config.Paths.ClientCertificates, "key.pem"), "key");

        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");
        runner.When(i => i.FileName == "netsh.exe" && i.JoinedArguments == "advfirewall firewall show rule name=all",
            0,
            stdout: "Rule Name:                            Eslinga - LAN exposure: 8080/tcp\n");
        runner.When(i => i.FileName == "netsh.exe" && i.JoinedArguments == "interface portproxy show v4tov4",
            0,
            stdout: "192.168.1.50    8080        127.0.0.1       8080\n");

        MaintenanceService maintenance = CreateMaintenanceService(runner, out InMemoryEnvironmentVariableService env);
        env.SetVariable("DOCKER_HOST", "tcp://127.0.0.1:2376", EnvironmentVariableTarget.User);
        env.SetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", "1", EnvironmentVariableTarget.User);

        UninstallResult result = await maintenance.UninstallAsync(config, new UninstallOptions());

        Assert.True(result.Succeeded, result.Message);
        Assert.False(result.DataVhdxDeleted);
        Assert.False(result.ConfigurationRemoved);

        // Data and config MUST be preserved by default.
        Assert.True(File.Exists(config.Paths.DataVhdx));
        Assert.True(File.Exists(config.ConfigPath));

        // Distro dir inside runtime/, client certs, env vars, and legacy netsh rules MUST be cleaned up.
        Assert.False(Directory.Exists(config.Paths.DistributionDirectory));
        Assert.False(Directory.Exists(config.Paths.ClientCertificates));
        Assert.False(env.UserVars.ContainsKey("DOCKER_HOST"));
        Assert.False(env.UserVars.ContainsKey("COMPOSE_CONVERT_WINDOWS_PATHS"));
        Assert.Contains(runner.Invocations, i => i.FileName == "netsh.exe" && i.JoinedArguments.Contains("delete v4tov4 listenaddress=192.168.1.50 listenport=8080", StringComparison.Ordinal));
        Assert.Contains(runner.Invocations, i => i.FileName == "netsh.exe" && i.JoinedArguments.Contains("delete rule name=Eslinga - LAN exposure: 8080/tcp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UninstallAsync_DeletesExternalDistroDirLogsAndBackupsWhenRequested()
    {
        string externalDistroDir = Path.Combine(_tempRoot, "custom-external-distro");
        Directory.CreateDirectory(externalDistroDir);
        await File.WriteAllTextAsync(Path.Combine(externalDistroDir, "ext4.vhdx"), "distro-disk");

        string customLogsDir = Path.Combine(_tempRoot, "custom-logs");
        Directory.CreateDirectory(customLogsDir);
        string unlockedLog = Path.Combine(customLogsDir, "start.log");
        await File.WriteAllTextAsync(unlockedLog, "old log");
        string lockedLog = Path.Combine(customLogsDir, "app.log");
        await File.WriteAllTextAsync(lockedLog, "active log");

        string customBackupsDir = Path.Combine(_tempRoot, "custom-backups");
        Directory.CreateDirectory(customBackupsDir);
        await File.WriteAllTextAsync(Path.Combine(customBackupsDir, "backup.tar"), "tar");

        string etcDir = Path.Combine(_tempRoot, "etc");
        Directory.CreateDirectory(etcDir);
        string configPath = Path.Combine(etcDir, "config.json");
        EslingaConfig rawConfig = new()
        {
            Paths = new PathsConfig
            {
                DistributionDirectory = externalDistroDir,
                Logs = customLogsDir,
                Backups = customBackupsDir
            }
        };
        new ConfigStore().SaveAtomic(configPath, rawConfig);
        ConfigLoadResult config = new ConfigStore().LoadRequired(configPath);

        Directory.CreateDirectory(Path.GetDirectoryName(config.Paths.DataVhdx)!);
        await File.WriteAllTextAsync(config.Paths.DataVhdx, "user-docker-data");
        Directory.CreateDirectory(config.Paths.Downloads);
        await File.WriteAllTextAsync(Path.Combine(config.Paths.Downloads, "alpine-minirootfs.tar.gz"), "rootfs");

        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "Eslinga-Marco\n");

        MaintenanceService maintenance = CreateMaintenanceService(runner, out _);

        UninstallResult firstResult;
        using (FileStream _ = new(lockedLog, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            firstResult = await maintenance.UninstallAsync(
                config,
                new UninstallOptions(DeleteDockerData: false, DeleteBackups: false, RemoveConfiguration: false));
        }

        Assert.True(firstResult.Succeeded, firstResult.Message);
        Assert.False(firstResult.DataVhdxDeleted);
        Assert.False(firstResult.BackupsDeleted);
        Assert.False(firstResult.ConfigurationRemoved);
        Assert.False(Directory.Exists(externalDistroDir));
        Assert.False(Directory.Exists(config.Paths.Downloads));
        Assert.False(File.Exists(unlockedLog));
        Assert.True(File.Exists(lockedLog)); // Best-effort skips open handles
        Assert.True(Directory.Exists(customBackupsDir));
        Assert.True(File.Exists(config.Paths.DataVhdx));
        Assert.True(File.Exists(config.ConfigPath));

        UninstallResult secondResult = await maintenance.UninstallAsync(
            config,
            new UninstallOptions(DeleteDockerData: true, DeleteBackups: true, RemoveConfiguration: true));

        Assert.True(secondResult.Succeeded, secondResult.Message);
        Assert.True(secondResult.DataVhdxDeleted);
        Assert.True(secondResult.BackupsDeleted);
        Assert.True(secondResult.ConfigurationRemoved);
        Assert.False(File.Exists(config.Paths.DataVhdx));
        Assert.False(Directory.Exists(customBackupsDir));
        Assert.False(Directory.Exists(customLogsDir));
        Assert.False(File.Exists(config.ConfigPath));
    }

    private static MaintenanceService CreateMaintenanceService(
        MockProcessRunner runner,
        out InMemoryEnvironmentVariableService env)
    {
        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);
        FakeElevationService elevation = new();
        env = new InMemoryEnvironmentVariableService();
        DefensiveLanExposureBridge lan = new(runner);
        ScheduledTaskService task = new(runner, wsl, elevation);
        HostNetworkResolver network = new(wsl, () => "192.168.1.50");
        LifecycleService lifecycle = new(wsl, vhdx, network, env, lan, runner, maxReadyAttempts: 2, readyPollInterval: TimeSpan.Zero);

        return new MaintenanceService(wsl, vhdx, lifecycle, task, lan, env);
    }
}
