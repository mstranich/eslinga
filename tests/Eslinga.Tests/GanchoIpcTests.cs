using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Eslinga.Cli;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Processes;
using Eslinga.Core.Security;
using Eslinga.Gancho;
using Eslinga.Gui.Localization;
using Eslinga.Gui.Security;
using Eslinga.Gui.UI;
using Eslinga.Tests.TestHelpers;
using Xunit;

namespace Eslinga.Tests;

public sealed class GanchoIpcTests : IDisposable
{
    private readonly string _tempRoot;

    public GanchoIpcTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eslinga-gancho-tests-{Guid.NewGuid():N}");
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
    public async Task GanchoIpcServer_AllowsTypedCommandsAndRejectsDisallowedCommands()
    {
        string pipeName = $"eslinga-gancho-test-{Guid.NewGuid():N}";
        using GanchoIpcServer server = new(pipeName);
        GanchoIpcClient client = new(pipeName);

        server.Start((req, _) => Task.FromResult(new GanchoResponse(
            Ok: true,
            ExitCode: 0,
            Message: $"handled:{req.Command}")));

        GanchoResponse allowed = await client.SendAsync(new GanchoRequest(GanchoCommands.Status));
        Assert.True(allowed.Ok);
        Assert.Equal("handled:status", allowed.Message);

        GanchoResponse rejected = await client.SendAsync(new GanchoRequest("exec-arbitrary-shell"));
        Assert.False(rejected.Ok);
        Assert.Equal(403, rejected.ExitCode);

        await server.StopAsync();
    }

    [Fact]
    public void UserPipeSecurity_RestrictsAclToCurrentUserAndAdminsWithoutEveryone()
    {
        PipeSecurity security = UserPipeSecurity.BuildCurrentUserPipeSecurity();
        AuthorizationRuleCollection rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));

        SecurityIdentifier everyoneSid = new(WellKnownSidType.WorldSid, null);
        SecurityIdentifier adminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();

        bool hasCurrentUser = false;
        bool hasAdmins = false;
        foreach (PipeAccessRule rule in rules)
        {
            Assert.NotEqual(everyoneSid, rule.IdentityReference);
            if (identity.User is not null && rule.IdentityReference.Equals(identity.User))
            {
                hasCurrentUser = true;
            }

            if (rule.IdentityReference.Equals(adminsSid))
            {
                hasAdmins = true;
            }
        }

        Assert.True(hasCurrentUser);
        Assert.True(hasAdmins);
    }

    [Fact]
    public void CliParser_RoutesDirectAndTrayFlagsToCliModeGui()
    {
        CliParseResult guiDefault = CliParser.Parse([]);
        Assert.Equal(CliMode.Gui, guiDefault.Mode);
        Assert.Null(guiDefault.Command);
        Assert.False(guiDefault.Options.Tray);

        CliParseResult guiTray = CliParser.Parse(["--tray", "--config", @"C:\repo\etc\config.json"]);
        Assert.Equal(CliMode.Gui, guiTray.Mode);
        Assert.Null(guiTray.Command);
        Assert.True(guiTray.Options.Tray);
        Assert.Equal(@"C:\repo\etc\config.json", guiTray.Options.ConfigPath);

        CliParseResult directTray = CliParser.Parse(["-Tray"]);
        Assert.Equal(CliMode.Gui, directTray.Mode);
        Assert.Null(directTray.Command);
        Assert.True(directTray.Options.Tray);

        CliParseResult legacyGui = CliParser.Parse(["gui"]);
        Assert.Equal(CliMode.Error, legacyGui.Mode);
    }

    [Fact]
    public async Task ScheduledTaskService_EmitsStartupArgumentForEslingaGanchoExe()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        string? capturedXml = null;

        MockProcessRunner runner = new();
        runner.When(i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/Query"), 1);
        runner.When(i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/Create"), i =>
        {
            int idx = i.Arguments.ToList().IndexOf("/XML");
            capturedXml = File.ReadAllText(i.Arguments[idx + 1], Encoding.Unicode);
            return new(0, "SUCCESS", string.Empty, TimeSpan.Zero, false);
        });
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");

        WslManager wsl = new(runner);
        ScheduledTaskService svc = new(runner, wsl, new StubElevationService(true));
        string ganchoExe = Path.Combine(_tempRoot, "eslinga-gancho.exe");

        ScheduledTaskActionResult res = await svc.EnableAsync(config, executablePath: ganchoExe);

        Assert.True(res.Succeeded);
        Assert.NotNull(capturedXml);
        XDocument doc = XDocument.Parse(capturedXml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        XElement exec = doc.Descendants(ns + "Exec").Single();
        Assert.Equal(Path.GetFullPath(ganchoExe), exec.Element(ns + "Command")!.Value);
        Assert.Equal("--startup", exec.Element(ns + "Arguments")!.Value);
        Assert.Equal("PT0S", doc.Descendants(ns + "ExecutionTimeLimit").Single().Value);
    }

    [Fact]
    public async Task TrayFlyoutViewModel_DelegatesPrivilegedActionsViaGanchoWithoutUacRelaunch()
    {
        ConfigLoadResult cfg = TestConfigHelper.CreateConfigResult(_tempRoot);
        FakeGanchoIpcClient gancho = new();
        RecordingRelauncher relauncher = new();

        TrayFlyoutViewModel vm = new(
            cfg,
            new LocalizationService(AppLanguagePreference.English),
            new StubElevationService(isElevated: false),
            relauncher,
            new StubDeElevatedLauncher(),
            new EslingaLogger([]),
            _ => new StubDockerClient(),
            () => new StubLifecycleService(),
            () => new StubScheduledTaskService(),
            ganchoClient: gancho);

        await vm.RefreshStateAsync();
        Assert.True(vm.IsGanchoConnected);
        Assert.Equal(TrayEngineState.Running, vm.EngineState);

        await vm.StartEngineAsync();
        await vm.StopEngineAsync();
        await vm.ToggleLanExposureAsync(true);
        await vm.ShutdownGanchoAsync(stopEngine: true);

        Assert.Null(relauncher.LastAction);
        Assert.Contains(gancho.SentRequests, r => r.Command == GanchoCommands.Start);
        Assert.Contains(gancho.SentRequests, r => r.Command == GanchoCommands.Stop);
        Assert.Contains(gancho.SentRequests, r => r.Command == GanchoCommands.ToggleLan && r.BoolArg == true);
        Assert.Contains(gancho.SentRequests, r => r.Command == GanchoCommands.Shutdown && r.BoolArg == true);
    }

    [Fact]
    public async Task GanchoHost_HandlesStatusLanAndShutdownCommandsCleanly()
    {
        string cfgPath = Path.Combine(_tempRoot, "etc", "config.json");
        ConfigStore store = new();
        await store.SaveAtomicAsync(cfgPath, EslingaConfig.CreateDefault());
        ConfigLoadResult cfg = store.LoadRequired(cfgPath);

        StubLifecycleService lifecycle = new();
        StubLanCoordinator lanCoord = new();

        await using GanchoHost host = new(
            cfg,
            store,
            new StubElevationService(isElevated: true),
            lifecycle,
            new StubScheduledTaskService(),
            new StubMaintenanceService(),
            new StubLegacyCleanup(),
            _ => new StubDockerClient(),
            (_, _) => lanCoord,
            new EslingaLogger([]));

        GanchoResponse statusResp = await host.HandleRequestAsync(new GanchoRequest(GanchoCommands.Status));
        Assert.True(statusResp.Ok);
        Assert.NotNull(statusResp.Status);
        Assert.True(statusResp.Status.EngineRunning);

        GanchoResponse resyncResp = await host.HandleRequestAsync(new GanchoRequest(GanchoCommands.LanResync));
        Assert.True(resyncResp.Ok);
        Assert.Equal(1, lanCoord.ReconcileCount);

        GanchoResponse shutdownResp = await host.HandleRequestAsync(new GanchoRequest(GanchoCommands.Shutdown, BoolArg: true));
        Assert.True(shutdownResp.Ok);
        Assert.Equal(1, lifecycle.StopCount);
    }

    [Fact]
    public void LocalizationService_ExposesLocalizedThreeOptionExitDialogStrings()
    {
        LocalizationService es = new(AppLanguagePreference.Spanish);
        Assert.Contains("eslinga-gancho.exe", es.ExitConfirmBody, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(es.ExitCloseUiOnlyButton));
        Assert.False(string.IsNullOrWhiteSpace(es.ExitStopEngineButton));
        Assert.False(string.IsNullOrWhiteSpace(es.ExitCancelButton));

        LocalizationService en = new(AppLanguagePreference.English);
        Assert.Contains("eslinga-gancho.exe", en.ExitConfirmBody, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(en.ExitCloseUiOnlyButton));
        Assert.False(string.IsNullOrWhiteSpace(en.ExitStopEngineButton));
        Assert.False(string.IsNullOrWhiteSpace(en.ExitCancelButton));
    }

    [Fact]
    public async Task CliDispatcher_BootstrapsGanchoOnEnableAndDelegatesViaIpc()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        await File.WriteAllTextAsync(configPath, """{ "distributionName": "bare-docker" }""");

        FakeGanchoIpcClient gancho = new() { Available = false };
        int bootstrapCount = 0;

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliDispatcher dispatcher = new(
            elevationService: new StubElevationService(isElevated: false),
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            ganchoClient: gancho,
            ganchoBootstrapper: _ =>
            {
                bootstrapCount++;
                gancho.Available = true;
                return GanchoBootstrapResult.Launched;
            });

        int exitCode = await dispatcher.ExecuteAsync(["enable", "--config", configPath]);

        Assert.Equal(0, exitCode);
        Assert.Equal(1, bootstrapCount);
        Assert.Contains(gancho.SentRequests, r => r.Command == GanchoCommands.ToggleAutostart && r.BoolArg == true);
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task CliDispatcher_ReturnsCleanErrorWhenUacBootstrapCancelled()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        await File.WriteAllTextAsync(configPath, """{ "distributionName": "bare-docker" }""");

        FakeGanchoIpcClient gancho = new() { Available = false };
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliDispatcher dispatcher = new(
            elevationService: new StubElevationService(isElevated: false),
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            ganchoClient: gancho,
            ganchoBootstrapper: _ => GanchoBootstrapResult.Cancelled);

        int exitCode = await dispatcher.ExecuteAsync(["enable", "--config", configPath]);

        Assert.Equal(1, exitCode);
        Assert.Contains("ERROR:", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("cancelled", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CliDispatcher_CatchesProcessExecutionExceptionWithoutUnhandledCrash()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        await File.WriteAllTextAsync(configPath, """{ "distributionName": "bare-docker" }""");

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliDispatcher dispatcher = new(
            elevationService: new StubElevationService(isElevated: true),
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            serviceFactory: _ => new EngineServiceSet(
                new StubInstallService(),
                new StubLifecycleService(),
                new ThrowingScheduledTaskService(),
                new StubMaintenanceService()));

        int exitCode = await dispatcher.ExecuteAsync(["disable", "--config", configPath]);

        Assert.Equal(1, exitCode);
        Assert.Contains("ERROR:", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Acceso denegado", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliDispatcher_StatusReportsGanchoRunningAndStopped()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        await File.WriteAllTextAsync(configPath, """{ "distributionName": "bare-docker" }""");

        FakeGanchoIpcClient gancho = new() { Available = true };
        using StringWriter stdoutRunning = new();
        CliDispatcher dispatcherRunning = new(
            elevationService: new StubElevationService(isElevated: false),
            stdout: stdoutRunning,
            stderr: new StringWriter(),
            workspaceBaseOverride: _tempRoot,
            ganchoClient: gancho);

        Assert.Equal(0, await dispatcherRunning.ExecuteAsync(["status", "--config", configPath]));
        Assert.Contains("Servicio:    running (eslinga-gancho.exe, PID 1234, Elevated: True)", stdoutRunning.ToString(), StringComparison.Ordinal);

        gancho.Available = false;
        using StringWriter stdoutStopped = new();
        CliDispatcher dispatcherStopped = new(
            elevationService: new StubElevationService(isElevated: false),
            stdout: stdoutStopped,
            stderr: new StringWriter(),
            workspaceBaseOverride: _tempRoot,
            ganchoClient: gancho);

        Assert.Equal(0, await dispatcherStopped.ExecuteAsync(["status", "--config", configPath]));
        Assert.Contains("Servicio:    stopped", stdoutStopped.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CliParser_ParsesStopAllAndForceFlags()
    {
        CliParseResult stopAll = CliParser.Parse(["stop", "--all"]);
        Assert.Equal(CliMode.Command, stopAll.Mode);
        Assert.Equal("stop", stopAll.Command);
        Assert.True(stopAll.Options.All);
        Assert.False(stopAll.Options.Force);

        CliParseResult stopAllForce = CliParser.Parse(["stop", "-All", "-Force"]);
        Assert.Equal(CliMode.Command, stopAllForce.Mode);
        Assert.True(stopAllForce.Options.All);
        Assert.True(stopAllForce.Options.Force);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CliDispatcher_StopAllSendsShutdownWithStopEngineTrueToGancho(bool isElevated)
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        await File.WriteAllTextAsync(configPath, """{ "distributionName": "bare-docker" }""");

        FakeGanchoIpcClient gancho = new() { Available = true };
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliDispatcher dispatcher = new(
            elevationService: new StubElevationService(isElevated: isElevated),
            stdout: stdout,
            stderr: stderr,
            workspaceBaseOverride: _tempRoot,
            ganchoClient: gancho);

        int exitCode = await dispatcher.ExecuteAsync(["stop", "--all", "--force", "--config", configPath]);

        Assert.Equal(0, exitCode);
        Assert.Contains(gancho.SentRequests, r =>
            r.Command == GanchoCommands.Shutdown &&
            r.BoolArg == true &&
            r.Force == true);
    }

    private sealed class FakeGanchoIpcClient : IGanchoIpcClient
    {
        public string PipeName => "fake-pipe";
        public bool Available { get; set; } = true;
        public List<GanchoRequest> SentRequests { get; } = [];

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(Available);

        public Task<GanchoResponse> SendAsync(GanchoRequest request, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (!Available)
            {
                throw new TimeoutException("Gancho pipe unavailable.");
            }

            SentRequests.Add(request);
            GanchoStatusDto status = new(true, 1234, true, true, true, "192.168.1.40");
            return Task.FromResult(new GanchoResponse(Ok: true, ExitCode: 0, Message: "OK", Status: status));
        }
    }

    private sealed class StubInstallService : IInstallService
    {
        public Task<InstallResult> InstallAsync(ConfigLocations locations, InstallOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new InstallResult(true, 0, "OK"));
    }

    private sealed class ThrowingScheduledTaskService : IScheduledTaskService
    {
        public Task<ScheduledTaskState> GetTaskStateAsync(string taskName, CancellationToken cancellationToken = default)
            => Task.FromResult(ScheduledTaskState.Enabled);
        public Task<ScheduledTaskActionResult> EnableAsync(ConfigLoadResult configResult, string? executablePath = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => throw new ProcessExecutionException("schtasks /Create", 1, string.Empty, "Acceso denegado.");
        public Task<ScheduledTaskActionResult> DisableAsync(ConfigLoadResult configResult, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => throw new ProcessExecutionException("schtasks /Change", 1, string.Empty, "Acceso denegado.");
        public Task UnregisterTaskAsync(string taskName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingRelauncher : IElevationRelauncher
    {
        public string? LastAction { get; private set; }
        public ElevationRelaunchResult TryRelaunchElevated(string elevatedAction, string? configPath = null)
        {
            LastAction = elevatedAction;
            return new ElevationRelaunchResult(ElevationRelaunchStatus.Launched);
        }
    }

    private sealed class StubElevationService(bool isElevated) : IElevationService
    {
        public bool IsElevated() => isElevated;
        public UserIdentityInfo GetCurrentUser() => new(@"PC\user", "S-1-5-21-1-1000", isElevated, false);
        public DesktopSessionCheckResult CheckDesktopSessionUserMatch() => new(false, @"PC\user", @"PC\user", null);
    }

    private sealed class StubDeElevatedLauncher : IDeElevatedProcessLauncher
    {
        public void LaunchUrl(string url) { }
        public void OpenFolder(string folderPath) { }
        public void OpenTerminal(string? workingDirectory = null) { }
        public void LaunchProcess(DeElevatedLaunchRequest request) { }
    }

    private sealed class StubLifecycleService : ILifecycleService
    {
        public int StopCount { get; private set; }
        public Task<StartResult> StartAsync(ConfigLoadResult configResult, StartOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new StartResult(true, "OK", "192.168.1.40"));
        public Task<StopResult> StopAsync(ConfigLoadResult configResult, StopOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            StopCount++;
            return Task.FromResult(new StopResult(true, "OK"));
        }

        public Task<RestartResult> RestartAsync(ConfigLoadResult configResult, RestartOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new RestartResult(true, "OK"));
    }

    private sealed class StubScheduledTaskService : IScheduledTaskService
    {
        public Task<ScheduledTaskState> GetTaskStateAsync(string taskName, CancellationToken cancellationToken = default)
            => Task.FromResult(ScheduledTaskState.Enabled);
        public Task<ScheduledTaskActionResult> EnableAsync(ConfigLoadResult configResult, string? executablePath = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScheduledTaskActionResult(true, "OK", ScheduledTaskState.Disabled, ScheduledTaskState.Enabled, true));
        public Task<ScheduledTaskActionResult> DisableAsync(ConfigLoadResult configResult, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScheduledTaskActionResult(true, "OK", ScheduledTaskState.Enabled, ScheduledTaskState.Disabled, true));
        public Task UnregisterTaskAsync(string taskName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubMaintenanceService : IMaintenanceService
    {
        public Task<UpdateResult> UpdateAsync(ConfigLoadResult configResult, UpdateOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new UpdateResult(true, "OK"));
        public Task<UninstallResult> UninstallAsync(ConfigLoadResult configResult, UninstallOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new UninstallResult(true, "OK"));
    }

    private sealed class StubLegacyCleanup : ILegacyLanCleanup
    {
        public Task<IReadOnlyList<string>> CleanupAsync(LanExposureConfig config, bool includeAlternateKnownPrefixes = true, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class StubLanCoordinator : ILanExposureCoordinator
    {
        public int ReconcileCount { get; private set; }
        public LanExposureSnapshot CurrentSnapshot { get; private set; } = new(true, true, "192.168.1.40", DateTimeOffset.UtcNow, []);
        public event Action<LanExposureSnapshot>? SnapshotChanged;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<LanExposureSnapshot> ReconcileOnceAsync(CancellationToken cancellationToken = default)
        {
            ReconcileCount++;
            SnapshotChanged?.Invoke(CurrentSnapshot);
            return Task.FromResult(CurrentSnapshot);
        }
        public Task<IReadOnlyList<string>> ClearAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubDockerClient : IDockerApiClient
    {
        public Task<bool> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<DockerVersionDto> GetVersionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DockerVersionDto("29.9.3", "1.47", "1.24", "abc", "go1.24", "linux", "amd64", "6.6"));
        public Task<DockerInfoDto> GetInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DockerInfoDto("id", 0, 0, 0, 0, 0, "29.9.3", "Alpine", "linux", "x86_64", "6.6", 4, 8_000_000_000, "bare-docker", "/mnt/docker-data/docker"));
        public Task<DockerEngineStatus> GetEngineStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DockerEngineStatus(true, null, TimeSpan.FromMilliseconds(2), "29.9.3", "1.47", "6.6", "Alpine", "x86_64", 0, 0, 0, 0, 0, 4, 8_000_000_000, "/mnt/docker-data/docker", DateTimeOffset.UtcNow));
        public Task<IReadOnlyList<DockerContainerSummaryDto>> ListContainersAsync(bool all = true, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DockerContainerSummaryDto>>([]);
        public Task<DockerContainerInspectDto> InspectContainerAsync(string containerId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task StartContainerAsync(string containerId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestartContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PauseContainerAsync(string containerId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnpauseContainerAsync(string containerId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveContainerAsync(string containerId, bool force = false, bool removeVolumes = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async IAsyncEnumerable<DockerEventDto> StreamEventsOnceAsync(IReadOnlyCollection<string>? containerActions = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public async IAsyncEnumerable<DockerLogEntry> StreamContainerLogsAsync(string containerId, DockerLogOptions? options = null, bool? isTty = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public async IAsyncEnumerable<DockerContainerStatsSample> StreamContainerStatsAsync(string containerId, bool stream = true, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public void Dispose() { }
    }
}
