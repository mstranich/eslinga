using System.Security.Cryptography;
using Eslinga.Core.Configuration;
using Eslinga.Core.Engine;
using Eslinga.Tests.TestHelpers;
using Xunit;

namespace Eslinga.Tests;

public sealed class InstallServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public InstallServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eslinga-install-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempRoot, "etc"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_RefusesToAdoptExistingDistroWhenConfigMissing()
    {
        ConfigLocations locations = PathResolver.ResolveConfigLocations(workspaceBaseOverride: _tempRoot);
        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "Eslinga-Marco\n");

        InstallService service = CreateInstallService(runner, new StubAlpineClient("stub-rootfs"u8.ToArray()), out _);

        InstallResult result = await service.InstallAsync(locations, new InstallOptions(NonInteractive: true));

        Assert.False(result.Succeeded);
        Assert.Contains("not adopted automatically", result.Message);
        Assert.False(File.Exists(locations.ConfigPath));
    }

    [Fact]
    public async Task InstallAsync_Returns3010AndSavesConfigWhenDismRequiresRestart()
    {
        ConfigLocations locations = PathResolver.ResolveConfigLocations(workspaceBaseOverride: _tempRoot);
        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "");
        runner.When(i => i.FileName == "wsl.exe" && i.JoinedArguments == "--version", 1, stderr: "not installed");
        runner.When(i => i.FileName == "dism.exe" && i.JoinedArguments.Contains("/Get-FeatureInfo", StringComparison.Ordinal),
            0,
            stdout: "Feature Name : VirtualMachinePlatform\nState : Disabled\n");
        runner.When(i => i.FileName == "dism.exe" && i.JoinedArguments.Contains("/Enable-Feature", StringComparison.Ordinal),
            3010,
            stdout: "Restart Required : Yes\n");

        InstallService service = CreateInstallService(runner, new StubAlpineClient("stub-rootfs"u8.ToArray()), out _);

        InstallResult result = await service.InstallAsync(locations, new InstallOptions(NonInteractive: true));

        Assert.False(result.Succeeded);
        Assert.True(result.RestartRequired);
        Assert.Equal(3010, result.ExitCode);
        Assert.True(File.Exists(locations.ConfigPath));
        Assert.DoesNotContain(runner.Invocations, i => i.JoinedArguments.Contains("--import", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallAsync_DeletesCorruptedDownloadAndAbortsOnSha256Mismatch()
    {
        ConfigLocations locations = PathResolver.ResolveConfigLocations(workspaceBaseOverride: _tempRoot);
        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "");
        runner.When(i => i.FileName == "where.exe", 0, stdout: @"C:\tools\docker.exe");

        byte[] corruptedPayload = "not-matching-sha"u8.ToArray();
        StubAlpineClient alpineClient = new(corruptedPayload, overrideSha256: new string('A', 64));
        InstallService service = CreateInstallService(runner, alpineClient, out _);

        InstallResult result = await service.InstallAsync(locations, new InstallOptions(NonInteractive: true));

        Assert.False(result.Succeeded);
        Assert.Contains("SHA-256", result.Message);
        Assert.DoesNotContain(runner.Invocations, i => i.JoinedArguments.Contains("--import", StringComparison.Ordinal));

        string expectedTar = Path.Combine(_tempRoot, "runtime", "downloads", "alpine-minirootfs-3.24.1-x86_64.tar.gz");
        Assert.False(File.Exists(expectedTar));
    }

    [Fact]
    public async Task InstallAsync_FullHappyPathPreservesExistingDataVhdxAndValidatesHelloWorld()
    {
        ConfigLocations locations = PathResolver.ResolveConfigLocations(workspaceBaseOverride: _tempRoot);
        string existingVhdx = Path.Combine(_tempRoot, "runtime", "data.vhdx");
        Directory.CreateDirectory(Path.GetDirectoryName(existingVhdx)!);
        await File.WriteAllTextAsync(existingVhdx, "existing-docker-data");

        string expectedDriveMount = "/" + char.ToLowerInvariant(_tempRoot[0]);
        bool distroImported = false;

        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", _ =>
            new(0, distroImported ? "Eslinga-Marco\n" : string.Empty, string.Empty, TimeSpan.Zero, false));
        runner.When(i => i.FileName == "wsl.exe" && i.JoinedArguments.Contains("--import", StringComparison.Ordinal), _ =>
        {
            distroImported = true;
            return new(0, string.Empty, string.Empty, TimeSpan.Zero, false);
        });
        runner.When(i => i.FileName == "where.exe", 0, stdout: @"C:\tools\tool.exe");
        runner.When(i => i.WslCommand?.Contains("findmnt -n -T", StringComparison.Ordinal) == true, 0, stdout: expectedDriveMount);
        runner.When(i => i.WslCommand?.Contains("echo ok || echo missing", StringComparison.Ordinal) == true, 0, stdout: "missing");
        runner.When(i => i.WslCommand?.Contains("blkid -L", StringComparison.Ordinal) == true, 0, stdout: "/dev/sdc");
        runner.When(i => i.WslCommand?.Contains("rc-service docker status", StringComparison.Ordinal) == true, 0, stdout: "");
        runner.When(i => i.WslCommand?.Contains("cat /etc/docker/daemon.json", StringComparison.Ordinal) == true, 0, stdout: "");
        runner.When(i => i.WslCommand?.Contains("docker info", StringComparison.Ordinal) == true, 0, stdout: "ready");
        runner.When(i => i.WslCommand?.Contains("ip -4 route show default", StringComparison.Ordinal) == true, 0, stdout: "192.168.1.25");
        runner.When(i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/Query"), 1, stderr: "not registered");
        runner.When(i => i.FileName == "docker.exe" && i.JoinedArguments == "run --rm hello-world", 0, stdout: "Hello from Docker!");

        byte[] validPayload = "valid-alpine-tarball"u8.ToArray();
        StubAlpineClient alpineClient = new(validPayload);
        InstallService service = CreateInstallService(runner, alpineClient, out InMemoryEnvironmentVariableService env);

        InstallResult result = await service.InstallAsync(locations, new InstallOptions(NonInteractive: true));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Eslinga-Marco", result.DistributionName);
        Assert.Equal("1", env.UserVars["COMPOSE_CONVERT_WINDOWS_PATHS"]);
        Assert.Equal("tcp://127.0.0.1:2376", env.UserVars["DOCKER_HOST"]);
        Assert.Equal("existing-docker-data", await File.ReadAllTextAsync(existingVhdx));
        Assert.DoesNotContain(runner.Invocations, i => i.FileName == "diskpart.exe");
        Assert.Contains(runner.Invocations, i => i.FileName == "docker.exe" && i.JoinedArguments == "run --rm hello-world");
        Assert.False(File.Exists(Path.Combine(_tempRoot, "runtime", "downloads", "alpine-minirootfs-3.24.1-x86_64.tar.gz")));
    }

    private InstallService CreateInstallService(
        MockProcessRunner runner,
        IAlpineReleaseClient alpineClient,
        out InMemoryEnvironmentVariableService env)
    {
        ConfigStore store = new();
        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);
        FakeElevationService elevation = new();
        CertificateService certs = new(wsl, runner, elevation);
        env = new InMemoryEnvironmentVariableService();
        ScheduledTaskService task = new(runner, wsl, elevation);
        HostNetworkResolver network = new(wsl, () => "192.168.1.25");
        DefensiveLanExposureBridge lan = new(runner);
        LifecycleService lifecycle = new(wsl, vhdx, network, env, lan, runner, maxReadyAttempts: 2, readyPollInterval: TimeSpan.Zero);

        return new InstallService(
            store,
            wsl,
            vhdx,
            certs,
            env,
            task,
            lifecycle,
            alpineClient,
            runner,
            elevation,
            executablePathOverride: Path.Combine(_tempRoot, "eslinga.exe"));
    }

    private sealed class StubAlpineClient(byte[] tarballBytes, string? overrideSha256 = null) : IAlpineReleaseClient
    {
        public Task<ResolvedAlpineRelease> ResolveReleaseAsync(AlpineConfig alpine, CancellationToken cancellationToken = default)
        {
            string sha = overrideSha256 ?? Convert.ToHexString(SHA256.HashData(tarballBytes));
            return Task.FromResult(new ResolvedAlpineRelease(
                Version: "3.24.1",
                Branch: "v3.24",
                RootfsUrl: "https://dl-cdn.alpinelinux.org/alpine/latest-stable/releases/x86_64/alpine-minirootfs-3.24.1-x86_64.tar.gz",
                RootfsSha256: sha));
        }

        public async Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await File.WriteAllBytesAsync(destinationPath, tarballBytes, cancellationToken);
        }
    }
}
