using Eslinga.Core.Configuration;
using Eslinga.Core.Engine;
using Eslinga.Tests.TestHelpers;
using Xunit;

namespace Eslinga.Tests;

public sealed class LifecycleServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public LifecycleServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eslinga-lifecycle-tests-{Guid.NewGuid():N}");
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
    public async Task StartAsync_AbortsBeforeStartingDockerdWhenVhdxMountOrLabelFails()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(config.Paths.DataVhdx)!);
        await File.WriteAllTextAsync(config.Paths.DataVhdx, "stub-vhdx");

        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");
        runner.When(i => i.WslCommand?.Contains("blkid -L", StringComparison.Ordinal) == true, 0, stdout: "");
        runner.When(i => i.JoinedArguments.Contains("--mount", StringComparison.Ordinal), 1, stderr: "Label mismatch");

        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);
        LifecycleService lifecycle = new(
            wsl,
            vhdx,
            new StubNetworkResolver("192.168.1.50"),
            new InMemoryEnvironmentVariableService(),
            new RecordingLanExposureBridge(),
            runner,
            maxReadyAttempts: 2,
            readyPollInterval: TimeSpan.Zero);

        StartResult result = await lifecycle.StartAsync(config);

        Assert.False(result.Succeeded);
        Assert.DoesNotContain(runner.Invocations, i => i.DecodedWslScript?.Contains("rc-service docker", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(runner.Invocations, i => i.DecodedWslScript?.Contains("daemon.json", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task StartAsync_UpdatesDaemonJsonAndRestartsRunningEngineWhenHostIpChanges()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(config.Paths.DataVhdx)!);
        await File.WriteAllTextAsync(config.Paths.DataVhdx, "stub-vhdx");

        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");
        runner.When(i => i.WslCommand?.Contains("blkid -L", StringComparison.Ordinal) == true, 0, stdout: "/dev/sdc");
        runner.When(i => i.WslCommand?.Contains("rc-service docker status", StringComparison.Ordinal) == true, 0, stdout: "running");
        runner.When(i => i.WslCommand?.Contains("cat /etc/docker/daemon.json", StringComparison.Ordinal) == true,
            0,
            stdout: """{ "host-gateway-ips": ["10.0.0.2"] }""");
        runner.When(i => i.WslCommand?.Contains("docker info", StringComparison.Ordinal) == true, 0, stdout: "ready");
        runner.When(i => i.FileName == "where.exe", 0, stdout: @"C:\Program Files\Docker\docker.exe");

        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);
        InMemoryEnvironmentVariableService env = new();
        RecordingLanExposureBridge lan = new();
        LifecycleService lifecycle = new(
            wsl,
            vhdx,
            new StubNetworkResolver("192.168.1.77"),
            env,
            lan,
            runner,
            maxReadyAttempts: 3,
            readyPollInterval: TimeSpan.Zero);

        StartResult result = await lifecycle.StartAsync(config);

        Assert.True(result.Succeeded);
        Assert.True(result.DaemonConfigChanged);
        Assert.Equal("192.168.1.77", result.WindowsHostAddress);
        Assert.Equal("tcp://127.0.0.1:2376", env.ProcessVars["DOCKER_HOST"]);
        Assert.Equal("192.168.1.77", lan.LastStartedAddress);

        RecordedInvocation? daemonWrite = runner.Invocations.FirstOrDefault(i =>
            i.DecodedWslScript?.Contains("dockerd --validate", StringComparison.Ordinal) == true);
        Assert.NotNull(daemonWrite);

        System.Text.RegularExpressions.Match payloadMatch = System.Text.RegularExpressions.Regex.Match(
            daemonWrite.DecodedWslScript!,
            @"printf '%s' '(?<b64>[A-Za-z0-9+/=]+)' \| base64 -d > /run/bare-docker/daemon\.json\.new");
        Assert.True(payloadMatch.Success);
        string decodedDaemonJson = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payloadMatch.Groups["b64"].Value));
        Assert.Contains("192.168.1.77", decodedDaemonJson);

        Assert.Contains(runner.Invocations, i =>
            i.DecodedWslScript?.Contains("if [ 'true' = true ]; then\n    rc-service docker restart", StringComparison.Ordinal) == true);
        Assert.Contains(runner.Invocations, i =>
            i.WslCommand?.Contains("/run/bare-docker/keepalive.pid", StringComparison.Ordinal) == true &&
            i.WslCommand?.Contains("tail -f /dev/null", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task WslManager_EnsureDistroKeepAlive_SkipsDetachedLaunchWhenAlreadyAlive()
    {
        MockProcessRunner runner = new();
        runner.When(i => i.WslCommand?.Contains("keepalive.pid", StringComparison.Ordinal) == true, 0, stdout: "alive");

        WslManager wsl = new(runner);
        await wsl.EnsureDistroKeepAliveAsync("bare-docker");

        Assert.DoesNotContain(runner.Invocations, i =>
            i.WslCommand?.Contains("tail -f /dev/null", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task StopAsync_GracefulClearsLanBeforeStoppingDocker()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        List<string> sequence = [];

        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");
        runner.When(i => i.WslCommand?.Contains("rc-service docker status", StringComparison.Ordinal) == true, 0, stdout: "running");
        runner.When(i => i.DecodedWslScript == "rc-service docker stop", _ =>
        {
            sequence.Add("docker-stop");
            return new(0, string.Empty, string.Empty, TimeSpan.Zero, false);
        });

        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);
        RecordingLanExposureBridge lan = new(() => sequence.Add("lan-clear"), ["8080/tcp"]);
        LifecycleService lifecycle = new(
            wsl,
            vhdx,
            new StubNetworkResolver("192.168.1.50"),
            new InMemoryEnvironmentVariableService(),
            lan,
            runner);

        StopResult result = await lifecycle.StopAsync(config, new StopOptions(Force: false));

        Assert.True(result.Succeeded);
        Assert.Equal(["lan-clear", "docker-stop"], sequence);
        Assert.Equal(["8080/tcp"], result.RemovedLanRules);
        Assert.Contains(runner.Invocations, i =>
            i.DecodedWslScript?.Contains("/run/bare-docker/keepalive.pid", StringComparison.Ordinal) == true &&
            i.DecodedWslScript?.Contains("rm -f /run/bare-docker/keepalive.pid", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task StopAsync_ForceTerminatesWslDistro()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");

        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);
        LifecycleService lifecycle = new(
            wsl,
            vhdx,
            new StubNetworkResolver("192.168.1.50"),
            new InMemoryEnvironmentVariableService(),
            new RecordingLanExposureBridge(),
            runner);

        StopResult result = await lifecycle.StopAsync(config, new StopOptions(Force: true));

        Assert.True(result.Succeeded);
        Assert.Contains(runner.Invocations, i => i.FileName == "wsl.exe" && i.JoinedArguments == "--terminate bare-docker");
    }

    [Fact]
    public async Task RestartAsync_AbortsStartWhenStopFails()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        MockProcessRunner runner = new();
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");
        runner.When(i => i.WslCommand?.Contains("rc-service docker status", StringComparison.Ordinal) == true, 0, stdout: "running");
        runner.When(i => i.DecodedWslScript == "rc-service docker stop", 1, stderr: "stop failed");

        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);
        LifecycleService lifecycle = new(
            wsl,
            vhdx,
            new StubNetworkResolver("192.168.1.50"),
            new InMemoryEnvironmentVariableService(),
            new RecordingLanExposureBridge(),
            runner);

        RestartResult result = await lifecycle.RestartAsync(config);

        Assert.False(result.Succeeded);
        Assert.Null(result.StartResult);
        Assert.DoesNotContain(runner.Invocations, i => i.WslCommand?.Contains("blkid -L", StringComparison.Ordinal) == true);
    }

    private sealed class StubNetworkResolver(string address) : IHostNetworkResolver
    {
        public Task<string> ResolveWindowsHostAddressAsync(string distributionName, CancellationToken cancellationToken = default)
            => Task.FromResult(address);
    }

    private sealed class RecordingLanExposureBridge(
        Action? onStop = null,
        IReadOnlyList<string>? removedRules = null) : ILanExposureBridge
    {
        public string? LastStartedAddress { get; private set; }

        public Task OnEngineStartedAsync(EslingaConfig config, string windowsHostAddress, CancellationToken cancellationToken = default)
        {
            LastStartedAddress = windowsHostAddress;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> StopAndClearAsync(EslingaConfig config, CancellationToken cancellationToken = default)
        {
            onStop?.Invoke();
            return Task.FromResult(removedRules ?? []);
        }
    }
}
