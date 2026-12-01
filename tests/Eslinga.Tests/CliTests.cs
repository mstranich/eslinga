using System.Text.Json;
using Eslinga.Cli;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Xunit;

namespace Eslinga.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string _tempRoot;

    public CliTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eslinga-cli-tests-{Guid.NewGuid():N}");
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
    public void Parse_EmptyArgs_SelectsGuiMode()
    {
        CliParseResult result = CliParser.Parse([]);
        Assert.Equal(CliMode.Gui, result.Mode);
    }

    [Theory]
    [InlineData(new[] { "--help" }, CliMode.Help)]
    [InlineData(new[] { "-h" }, CliMode.Help)]
    [InlineData(new[] { "--version" }, CliMode.Version)]
    [InlineData(new[] { "-v" }, CliMode.Version)]
    public void Parse_HelpAndVersionFlags_Work(string[] args, CliMode expectedMode)
    {
        CliParseResult result = CliParser.Parse(args);
        Assert.Equal(expectedMode, result.Mode);
    }

    [Theory]
    [InlineData("install", new[] { "install", "--data-vhdx-path", @"C:\data\docker.vhdx", "--non-interactive" })]
    [InlineData("install", new[] { "install", "-DataVhdxPath", @"C:\data\docker.vhdx", "-NonInteractive" })]
    [InlineData("uninstall", new[] { "uninstall", "--delete-docker-data", "--remove-configuration" })]
    [InlineData("uninstall", new[] { "uninstall", "-DeleteDockerData", "-RemoveConfiguration" })]
    [InlineData("start", new[] { "start", "-NonInteractive" })]
    [InlineData("update", new[] { "update", "--skip-backup" })]
    [InlineData("enable", new[] { "enable" })]
    [InlineData("disable", new[] { "disable" })]
    [InlineData("stop", new[] { "stop", "--force" })]
    [InlineData("restart", new[] { "restart", "-Force" })]
    [InlineData("expose", new[] { "expose", "--watch" })]
    [InlineData("expose", new[] { "expose", "-Clear" })]
    [InlineData("status", new[] { "status", "--json" })]
    public void Parse_AllCommandsAndFlags_Succeed(string expectedCommand, string[] args)
    {
        CliParseResult result = CliParser.Parse(args);
        Assert.Equal(CliMode.Command, result.Mode);
        Assert.Equal(expectedCommand, result.Command);
    }

    [Theory]
    [InlineData("unknowncmd")]
    [InlineData("install", "--force")]
    [InlineData("stop", "--skip-backup")]
    [InlineData("install", "--data-vhdx-path")]
    [InlineData("--config")]
    public void Parse_InvalidCommandOrFlags_ReturnsError(params string[] args)
    {
        CliParseResult result = CliParser.Parse(args);
        Assert.Equal(CliMode.Error, result.Mode);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void Dispatcher_StatusJson_OutputsValidReport()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        File.WriteAllText(configPath, """
            {
              "distributionName": "status-distro"
            }
            """);

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliDispatcher dispatcher = new(stdout: stdout, stderr: stderr, workspaceBaseOverride: _tempRoot);

        int exitCode = dispatcher.Execute(["status", "--config", configPath, "--json"]);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());

        StatusReportDto? report = JsonSerializer.Deserialize(stdout.ToString(), AppJsonContext.Default.StatusReportDto);
        Assert.NotNull(report);
        Assert.True(report.ConfigExists);
        Assert.True(report.ConfigValid);
        Assert.Equal("status-distro", report.DistributionName);
        Assert.NotNull(report.ResolvedPaths);
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempRoot, "runtime", "data.vhdx")), report.ResolvedPaths.DataVhdx);
    }

    [Fact]
    public void Dispatcher_StatusJson_IncludesEngineStatusWhenClientAvailable()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        File.WriteAllText(configPath, """
            {
              "distributionName": "status-distro"
            }
            """);

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliDispatcher dispatcher = new(
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            dockerClientFactory: _ => new StubDockerApiClient(new DockerEngineStatus(
                IsAvailable: true,
                ErrorMessage: null,
                Latency: TimeSpan.FromMilliseconds(12.5),
                DockerVersion: "27.3.1",
                ApiVersion: "1.47",
                KernelVersion: "6.6.36",
                OperatingSystem: "Alpine Linux",
                Architecture: "x86_64",
                ContainersTotal: 4,
                ContainersRunning: 3,
                ContainersPaused: 0,
                ContainersStopped: 1,
                ImagesCount: 6,
                CpuCount: 8,
                MemoryTotalBytes: 8589934592,
                DockerRootDir: "/mnt/docker-data/docker",
                CheckedAt: DateTimeOffset.UtcNow)));

        int exitCode = dispatcher.Execute(["status", "--config", configPath, "--json"]);

        Assert.Equal(0, exitCode);
        StatusReportDto? report = JsonSerializer.Deserialize(stdout.ToString(), AppJsonContext.Default.StatusReportDto);
        Assert.NotNull(report?.Engine);
        Assert.True(report.Engine.IsAvailable);
        Assert.Equal("27.3.1", report.Engine.DockerVersion);
        Assert.Equal(3, report.Engine.ContainersRunning);
        Assert.Equal(8, report.Engine.CpuCount);
    }

    [Fact]
    public async Task Dispatcher_ExposeClear_RemovesManagedExposureAndLogs()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        await File.WriteAllTextAsync(configPath, """{ "distributionName": "bare-docker" }""");

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        StubLegacyLanCleanup cleanup = new(["8080/tcp", "51413/udp"]);
        CliDispatcher dispatcher = new(
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            legacyCleanupFactory: _ => cleanup);

        int exitCode = await dispatcher.ExecuteAsync(["expose", "--config", configPath, "--clear"]);

        Assert.Equal(0, exitCode);
        Assert.Equal(1, cleanup.Calls);
        Assert.Contains("8080/tcp, 51413/udp", stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.True(File.Exists(Path.Combine(_tempRoot, "runtime", "logs", "expose.log")));
    }

    [Fact]
    public async Task Dispatcher_ExposeWhenDisabled_CleansResidualsAndReturnsZero()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        await File.WriteAllTextAsync(configPath, """
            {
              "distributionName": "bare-docker",
              "lanExposure": { "enabled": false }
            }
            """);

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        StubLegacyLanCleanup cleanup = new([]);
        CliDispatcher dispatcher = new(
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            legacyCleanupFactory: _ => cleanup);

        int exitCode = await dispatcher.ExecuteAsync(["expose", "--config", configPath]);

        Assert.Equal(0, exitCode);
        Assert.Equal(1, cleanup.Calls);
        Assert.Contains("disabled", stdout.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Dispatcher_ExposeWhenDockerUnavailable_ReturnsExitCode1()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        await File.WriteAllTextAsync(configPath, """{ "distributionName": "bare-docker" }""");

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliDispatcher dispatcher = new(
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            dockerClientFactory: _ => new StubDockerApiClient(new DockerEngineStatus(
                IsAvailable: false,
                ErrorMessage: "down",
                Latency: TimeSpan.Zero,
                DockerVersion: null,
                ApiVersion: null,
                KernelVersion: null,
                OperatingSystem: null,
                Architecture: null,
                ContainersTotal: 0,
                ContainersRunning: 0,
                ContainersPaused: 0,
                ContainersStopped: 0,
                ImagesCount: 0,
                CpuCount: 0,
                MemoryTotalBytes: 0,
                DockerRootDir: null,
                CheckedAt: DateTimeOffset.UtcNow)));

        int exitCode = await dispatcher.ExecuteAsync(["expose", "--config", configPath]);

        Assert.Equal(1, exitCode);
        Assert.Contains("not running", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Dispatcher_ExposeRunning_StartsAndStopsCleanlyOnCancellation()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        await File.WriteAllTextAsync(configPath, """{ "distributionName": "bare-docker" }""");

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        StubLanCoordinator coordinator = new(new LanExposureSnapshot(
            IsRunning: true,
            IsEnabled: true,
            ListenAddress: "192.168.1.50",
            LastReconciledAt: DateTimeOffset.UtcNow,
            Bindings:
            [
                new LanPortBindingState(
                    new LanPortKey(51413, LanProtocol.Udp),
                    "c1",
                    "transmission",
                    51413,
                    "192.168.1.50",
                    "127.0.0.1",
                    "bwd LAN: 51413/udp",
                    LanPortBindingStatus.Active)
            ]));

        CliDispatcher dispatcher = new(
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            dockerClientFactory: _ => new StubDockerApiClient(new DockerEngineStatus(
                IsAvailable: true,
                ErrorMessage: null,
                Latency: TimeSpan.FromMilliseconds(5),
                DockerVersion: "27.3.1",
                ApiVersion: "1.47",
                KernelVersion: "6.6.36",
                OperatingSystem: "Alpine Linux",
                Architecture: "x86_64",
                ContainersTotal: 1,
                ContainersRunning: 1,
                ContainersPaused: 0,
                ContainersStopped: 0,
                ImagesCount: 1,
                CpuCount: 4,
                MemoryTotalBytes: 4294967296,
                DockerRootDir: "/mnt/docker-data/docker",
                CheckedAt: DateTimeOffset.UtcNow)),
            lanCoordinatorFactory: (_, _, _) => coordinator);

        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(80));
        int exitCode = await dispatcher.ExecuteAsync(["expose", "--config", configPath], cts.Token);

        Assert.Equal(0, exitCode);
        Assert.True(coordinator.Started);
        Assert.True(coordinator.Stopped);
        Assert.True(coordinator.Disposed);
        Assert.Contains("Exposed on 192.168.1.50: 51413/udp", stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public void Dispatcher_InstallReturning3010_PropagatesExitCode3010()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        using StringWriter stdout = new();
        using StringWriter stderr = new();

        StubEngineServiceSet stub = new()
        {
            InstallResultToReturn = new InstallResult(false, 3010, "Reboot required", RestartRequired: true)
        };

        CliDispatcher dispatcher = new(
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            serviceFactory: _ => stub.CreateSet());

        int exitCode = dispatcher.Execute(["install", "--config", configPath, "--non-interactive"]);

        Assert.Equal(3010, exitCode);
        Assert.Contains("Reboot required", stderr.ToString());
    }

    [Theory]
    [InlineData(new[] { "start", "-NonInteractive" }, "start")]
    [InlineData(new[] { "stop", "--force" }, "stop")]
    [InlineData(new[] { "restart", "-Force" }, "restart")]
    [InlineData(new[] { "enable" }, "enable")]
    [InlineData(new[] { "disable" }, "disable")]
    [InlineData(new[] { "update", "--skip-backup" }, "update")]
    [InlineData(new[] { "uninstall", "--delete-docker-data", "--remove-configuration" }, "uninstall")]
    public void Dispatcher_EngineAndMaintenanceCommands_DispatchCorrectly(string[] commandArgs, string expectedAction)
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        File.WriteAllText(configPath, """{ "distributionName": "bare-docker" }""");

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        StubEngineServiceSet stub = new();

        CliDispatcher dispatcher = new(
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            serviceFactory: _ => stub.CreateSet());

        string[] fullArgs = [.. commandArgs, "--config", configPath];
        int exitCode = dispatcher.Execute(fullArgs);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains(expectedAction, stub.ExecutedActions);
    }

    private sealed class StubEngineServiceSet : IInstallService, ILifecycleService, IScheduledTaskService, IMaintenanceService
    {
        public List<string> ExecutedActions { get; } = [];
        public InstallResult InstallResultToReturn { get; init; } = new(true, 0, "Installed");

        public EngineServiceSet CreateSet() => new(this, this, this, this);

        public Task<InstallResult> InstallAsync(ConfigLocations locations, InstallOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add("install");
            return Task.FromResult(InstallResultToReturn);
        }

        public Task<StartResult> StartAsync(ConfigLoadResult configResult, StartOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add("start");
            return Task.FromResult(new StartResult(true, "Started", "192.168.1.10"));
        }

        public Task<StopResult> StopAsync(ConfigLoadResult configResult, StopOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add("stop");
            return Task.FromResult(new StopResult(true, "Stopped"));
        }

        public Task<RestartResult> RestartAsync(ConfigLoadResult configResult, RestartOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add("restart");
            return Task.FromResult(new RestartResult(true, "Restarted"));
        }

        public Task<ScheduledTaskState> GetTaskStateAsync(string taskName, CancellationToken cancellationToken = default)
            => Task.FromResult(ScheduledTaskState.Enabled);

        public Task<ScheduledTaskActionResult> EnableAsync(ConfigLoadResult configResult, string? executablePath = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add("enable");
            return Task.FromResult(new ScheduledTaskActionResult(true, "Enabled", ScheduledTaskState.NotRegistered, ScheduledTaskState.Enabled, false));
        }

        public Task<ScheduledTaskActionResult> DisableAsync(ConfigLoadResult configResult, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add("disable");
            return Task.FromResult(new ScheduledTaskActionResult(true, "Disabled", ScheduledTaskState.Enabled, ScheduledTaskState.Disabled, false));
        }

        public Task UnregisterTaskAsync(string taskName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<UpdateResult> UpdateAsync(ConfigLoadResult configResult, UpdateOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add("update");
            return Task.FromResult(new UpdateResult(true, "Updated"));
        }

        public Task<UninstallResult> UninstallAsync(ConfigLoadResult configResult, UninstallOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add("uninstall");
            return Task.FromResult(new UninstallResult(true, "Uninstalled"));
        }
    }

    private sealed class StubDockerApiClient(DockerEngineStatus status) : IDockerApiClient
    {
        public Task<bool> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(status.IsAvailable);
        public Task<DockerVersionDto> GetVersionAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DockerInfoDto> GetInfoAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DockerEngineStatus> GetEngineStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(status);
        public Task<IReadOnlyList<DockerContainerSummaryDto>> ListContainersAsync(bool all = true, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DockerContainerInspectDto> InspectContainerAsync(string containerId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task StartContainerAsync(string containerId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task StopContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RestartContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task PauseContainerAsync(string containerId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UnpauseContainerAsync(string containerId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveContainerAsync(string containerId, bool force = false, bool removeVolumes = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IAsyncEnumerable<DockerEventDto> StreamEventsOnceAsync(IReadOnlyCollection<string>? containerActions = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IAsyncEnumerable<DockerLogEntry> StreamContainerLogsAsync(string containerId, DockerLogOptions? options = null, bool? isTty = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IAsyncEnumerable<DockerContainerStatsSample> StreamContainerStatsAsync(string containerId, bool stream = true, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Dispose() { }
    }

    private sealed class StubLegacyLanCleanup(IReadOnlyList<string> removed) : ILegacyLanCleanup
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<string>> CleanupAsync(
            LanExposureConfig config,
            bool includeAlternateKnownPrefixes = true,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(removed);
        }
    }

    private sealed class StubLanCoordinator(LanExposureSnapshot snapshot) : ILanExposureCoordinator
    {
        public bool Started { get; private set; }
        public bool Stopped { get; private set; }
        public bool Disposed { get; private set; }

        public LanExposureSnapshot CurrentSnapshot { get; } = snapshot;
        public event Action<LanExposureSnapshot>? SnapshotChanged;

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            Started = true;
            SnapshotChanged?.Invoke(CurrentSnapshot);
            return Task.CompletedTask;
        }

        public Task<LanExposureSnapshot> ReconcileOnceAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CurrentSnapshot);

        public Task<IReadOnlyList<string>> ClearAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            Stopped = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
