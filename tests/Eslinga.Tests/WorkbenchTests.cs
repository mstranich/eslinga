using System.Collections.ObjectModel;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Eslinga.Gui.Localization;
using Eslinga.Gui.Security;
using Eslinga.Gui.UI;
using Eslinga.Gui.UI.Workbench;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Security;
using Xunit;

namespace Eslinga.Tests;

public sealed class WorkbenchTests
{
    [Fact]
    public void LogBufferAndFilter_Handles12000LinesAndExactMatchFilter()
    {
        LogBufferAndFilter buffer = new(maxLines: 20_000);
        for (int i = 0; i < 12_000; i++)
        {
            string text = i == 9_999
                ? "ERROR critical failure"
                : i == 10_000
                    ? "error lowercase notice"
                    : $"Line number {i}";
            buffer.Append(new DockerLogEntry(
                i % 10 == 0 ? DockerLogStreamType.Stderr : DockerLogStreamType.Stdout,
                text,
                DateTimeOffset.UtcNow));
        }

        Assert.Equal(12_000, buffer.TotalCount);
        Assert.Equal(12_000, buffer.FilteredCount);

        buffer.FilterText = "ERROR";
        Assert.Equal(2, buffer.FilteredCount);

        buffer.ExactMatch = true;
        Assert.Equal(1, buffer.FilteredCount);
        Assert.Equal("ERROR critical failure", buffer.FilteredLines[0].Text);

        string exported = buffer.ExportFilteredText();
        Assert.Contains("ERROR critical failure", exported, StringComparison.Ordinal);
        Assert.DoesNotContain("error lowercase notice", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContainersViewModel_GroupsContainersAndStreamsSelectedDetails()
    {
        FakeDockerApiClient docker = new();
        using var harness = CreateHarness(isElevated: true, docker);

        await harness.Workbench.Containers.RefreshContainersAsync();

        Assert.Single(harness.Workbench.Containers.RunningContainers);
        Assert.Single(harness.Workbench.Containers.StoppedContainers);
        Assert.Equal("web", harness.Workbench.Containers.SelectedContainer?.Name);

        // Wait briefly for the background inspect + log/stats pump to complete.
        for (int i = 0; i < 30 && harness.Workbench.Containers.Logs.FilteredCount == 0; i++)
        {
            await Task.Delay(25);
        }

        Assert.True(harness.Workbench.Containers.Logs.FilteredCount >= 2);
        Assert.True(harness.Workbench.Containers.HasEnvItems);
        Assert.True(harness.Workbench.Containers.HasConfigItems);
        Assert.True(harness.Workbench.Containers.HasLabelItems);
        Assert.True(harness.Workbench.Containers.HasPortItems);

        harness.Workbench.Containers.CopyVisibleLogs();
        Assert.Contains("server listening on 8080", harness.CopiedText, StringComparison.Ordinal);

        await harness.Workbench.Containers.RestartSelectedAsync();
        Assert.Contains("restart:c1", docker.ActionsExecuted);
    }

    [Fact]
    public async Task LanPortsViewModel_ReflectsLiveTcpAndUdpSnapshotUpdates()
    {
        FakeDockerApiClient docker = new();
        FakeLanCoordinator lanCoord = new();
        using var harness = CreateHarness(isElevated: true, docker, lanCoord);

        LanExposureSnapshot snapshot = new(
            IsRunning: true,
            IsEnabled: true,
            ListenAddress: "192.168.1.40",
            LastReconciledAt: DateTimeOffset.UtcNow,
            Bindings:
            [
                new LanPortBindingState(new LanPortKey(8080, LanProtocol.Tcp), "c1", "web", 80, "192.168.1.40", "172.22.0.2", "bwd LAN: web (8080/TCP)", LanPortBindingStatus.Active),
                new LanPortBindingState(new LanPortKey(5353, LanProtocol.Udp), "c1", "web", 5353, "192.168.1.40", "172.22.0.2", "bwd LAN: web (5353/UDP)", LanPortBindingStatus.Active)
            ]);

        lanCoord.Publish(snapshot);
        Assert.Equal(2, harness.Workbench.LanPorts.Rows.Count);
        Assert.Equal("TCP", harness.Workbench.LanPorts.Rows[0].ProtocolText);
        Assert.Equal("UDP", harness.Workbench.LanPorts.Rows[1].ProtocolText);
        Assert.Equal("192.168.1.40", harness.Workbench.LanPorts.ListenAddressText);

        await harness.Workbench.LanPorts.ResyncAsync();
        Assert.Equal(1, lanCoord.ReconcileCalls);

        await harness.Workbench.LanPorts.ClearRulesAsync();
        Assert.Equal(1, lanCoord.ClearCalls);
    }

    [Fact]
    public async Task SettingsViewModel_ValidatesSavesAtomicallyAndSwitchesLanguageLive()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"eslinga-wb-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string etcDir = Path.Combine(tempDir, "etc");
            Directory.CreateDirectory(etcDir);
            string configPath = Path.Combine(etcDir, "config.json");

            ConfigStore store = new();
            await store.SaveAtomicAsync(configPath, EslingaConfig.CreateDefault());

            using var harness = CreateHarness(isElevated: false, new FakeDockerApiClient(), configPathOverride: configPath);
            SettingsViewModel settings = harness.Workbench.Settings;

            Assert.False(harness.Workbench.ShowAdminBadge);

            // Live language switch updates both Workbench and Tray strings.
            settings.SelectedLanguageIndex = 1; // Spanish
            Assert.Equal("2 Puertos LAN", harness.Workbench.L.TabLanPorts);
            settings.SelectedLanguageIndex = 2; // English
            Assert.Equal("2 LAN Ports", harness.Workbench.L.TabLanPorts);

            // Invalid TLS port triggers validation error and blocks save.
            settings.TlsPortText = "99999";
            Assert.True(settings.HasValidationErrors);
            Assert.False(settings.CanSave);
            await settings.SaveAsync();

            // Valid change triggers restart-required warning and persists atomically.
            settings.TlsPortText = "2377";
            Assert.False(settings.HasValidationErrors);
            Assert.True(settings.RequiresEngineRestart);
            await settings.SaveAsync();

            ConfigLoadResult reloaded = store.LoadRequired(configPath);
            Assert.Equal(2377, reloaded.Config.WindowsCli.TlsPort);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LogBufferAndFilter_AppendRange_BatchesWithSingleResetAndMatchesFilter()
    {
        LogBufferAndFilter buffer = new(maxLines: 20_000);
        int resetNotifications = 0;
        buffer.FilteredLines.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                resetNotifications++;
            }
        };

        DockerLogEntry[] batch = Enumerable.Range(0, 500)
            .Select(i => new DockerLogEntry(DockerLogStreamType.Stdout, $"batch-line-{i}", DateTimeOffset.UtcNow))
            .ToArray();

        buffer.AppendRange(batch);

        Assert.Equal(500, buffer.TotalCount);
        Assert.Equal(500, buffer.FilteredCount);
        Assert.Equal(1, resetNotifications);
    }

    [Fact]
    public async Task ContainersViewModel_MarksEngineStoppedWhenDockerFails()
    {
        FakeDockerApiClient docker = new();
        using var harness = CreateHarness(isElevated: true, docker);

        await harness.Workbench.Tray.RefreshStateAsync();
        Assert.Equal(TrayEngineState.Running, harness.Workbench.Tray.EngineState);

        docker.ThrowOnList = true;
        await harness.Workbench.Containers.RefreshContainersAsync();

        Assert.Equal(TrayEngineState.Stopped, harness.Workbench.Tray.EngineState);
        Assert.Empty(harness.Workbench.Containers.RunningContainers);
    }

    [Fact]
    public void EngineStateStore_ReplaysCurrentSnapshotBroadcastsAndUnsubscribes()
    {
        EngineStateStore store = new();
        List<TrayEngineState> receivedA = [];
        List<TrayEngineState> receivedB = [];

        using IDisposable subA = store.Subscribe(new RecordingObserver<EngineStateSnapshot>(s => receivedA.Add(s.EngineState)));
        Assert.Equal([TrayEngineState.Stopped], receivedA);

        store.PublishTransitioning();
        using IDisposable subB = store.Subscribe(new RecordingObserver<EngineStateSnapshot>(s => receivedB.Add(s.EngineState)));

        Assert.Equal([TrayEngineState.Stopped, TrayEngineState.Transitioning], receivedA);
        Assert.Equal([TrayEngineState.Transitioning], receivedB);

        subA.Dispose();
        store.PublishUnavailable();

        Assert.Equal([TrayEngineState.Stopped, TrayEngineState.Transitioning], receivedA);
        Assert.Equal([TrayEngineState.Transitioning, TrayEngineState.Stopped], receivedB);
    }

    [Fact]
    public async Task ContainersViewModel_RefreshSyncsRunningStateToTrayAndWorkbenchHeader()
    {
        FakeDockerApiClient docker = new();
        using var harness = CreateHarness(isElevated: true, docker);

        Assert.Equal(TrayEngineState.Stopped, harness.Workbench.Tray.EngineState);
        Assert.StartsWith("Stopped", harness.Workbench.StatusSubtitle, StringComparison.Ordinal);

        await harness.Workbench.Containers.RefreshContainersAsync();

        Assert.Equal(TrayEngineState.Running, harness.Workbench.Tray.EngineState);
        Assert.StartsWith("Running", harness.Workbench.StatusSubtitle, StringComparison.Ordinal);
        Assert.Single(harness.Workbench.Tray.Services);
        Assert.Single(harness.Workbench.Containers.RunningContainers);
    }

    [Fact]
    public async Task TrayRefresh_PropagatesContainersReactivelyToContainersViewModel()
    {
        FakeDockerApiClient docker = new();
        using var harness = CreateHarness(isElevated: true, docker);

        await harness.Workbench.Tray.RefreshStateAsync();

        Assert.Single(harness.Workbench.Containers.RunningContainers);
        Assert.Single(harness.Workbench.Containers.StoppedContainers);
        Assert.Contains("Docker 29.5.3", harness.Workbench.StatusSubtitle, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultiTcpPorts_ProduceDropdownTargetsExcludingUdpAndFormattedLabels()
    {
        FakeDockerApiClient docker = new() { MultiPortWeb = true };
        using var harness = CreateHarness(isElevated: true, docker);

        await harness.Workbench.Tray.RefreshStateAsync();
        await harness.Workbench.Containers.RefreshContainersAsync();

        FlyoutServiceItem flyoutSvc = Assert.Single(harness.Workbench.Tray.Services);
        Assert.False(flyoutSvc.HasSingleBrowserUrl);
        Assert.True(flyoutSvc.HasMultipleBrowserUrls);
        Assert.Collection(
            flyoutSvc.ResolvedBrowserTargets,
            t1 => Assert.Equal((8080, "Open :8080"), (t1.Port, t1.MenuLabel)),
            t2 => Assert.Equal((8443, "Open :8443"), (t2.Port, t2.MenuLabel)));

        ContainerListItem? container = harness.Workbench.Containers.SelectedContainer;
        Assert.NotNull(container);
        Assert.False(container.HasSingleBrowserUrl);
        Assert.True(container.HasMultipleBrowserUrls);
        Assert.Equal(2, container.ResolvedBrowserTargets.Count);

        harness.Workbench.L.SetLanguage(AppLanguagePreference.Spanish);
        Assert.Equal("Abrir :8080", harness.Workbench.Tray.Services[0].ResolvedBrowserTargets[0].MenuLabel);
    }

    [Fact]
    public void WorkbenchViewModel_TabSelectionAndDisposeWorkCleanly()
    {
        using var harness = CreateHarness(isElevated: true, new FakeDockerApiClient());
        WorkbenchViewModel wb = harness.Workbench;

        Assert.True(wb.ShowAdminBadge);
        wb.SelectTabByName("lan");
        Assert.Equal(1, wb.ActiveTabIndex);
        Assert.True(wb.IsTabLanPorts);

        wb.SelectTabByName("maintenance");
        Assert.Equal(2, wb.ActiveTabIndex);
        Assert.True(wb.IsTabEngineMaintenance);

        wb.SelectTabByName("settings");
        Assert.Equal(3, wb.ActiveTabIndex);
        Assert.True(wb.IsTabSettings);

        wb.Dispose();
    }

    private static TestHarness CreateHarness(
        bool isElevated,
        FakeDockerApiClient docker,
        FakeLanCoordinator? lanCoordinator = null,
        string? configPathOverride = null)
    {
        string configPath = configPathOverride ?? @"C:\fake\etc\config.json";
        string etcDir = Path.GetDirectoryName(configPath) ?? @"C:\fake\etc";
        ConfigLoadResult cfg = new(
            EslingaConfig.CreateDefault(),
            new ResolvedConfigPaths("d", "v", "dl", "logs", "bk", "certs"),
            configPath,
            etcDir,
            true);

        TestHarness harness = new();
        LocalizationService loc = new(AppLanguagePreference.English);
        FakeElevationService elevation = new(isElevated);
        FakeRelauncher relauncher = new();
        FakeDeElevatedLauncher launcher = new();
        EslingaLogger logger = new([]);
        ConfigStore configStore = new();

        TrayFlyoutViewModel trayVm = new(
            cfg,
            loc,
            elevation,
            relauncher,
            launcher,
            logger,
            _ => docker,
            () => new FakeLifecycleService(),
            () => new FakeScheduledTaskService(),
            configStore: configStore,
            clipboardCopy: txt => harness.CopiedText = txt);

        if (lanCoordinator is not null)
        {
            trayVm.AttachLanCoordinator(lanCoordinator);
        }

        ContainersViewModel containersVm = new(trayVm, () => trayVm.CurrentConfig, _ => docker, launcher, logger);
        LanPortsViewModel lanPortsVm = new(trayVm, () => trayVm.CurrentConfig, _ => docker, launcher, logger);
        EngineMaintenanceViewModel maintenanceVm = new(
            trayVm,
            () => trayVm.CurrentConfig,
            _ => docker,
            new FakeInstallService(),
            new FakeMaintenanceService(),
            logger);
        SettingsViewModel settingsVm = new(trayVm, configStore);

        harness.Workbench = new WorkbenchViewModel(trayVm, containersVm, lanPortsVm, maintenanceVm, settingsVm);
        return harness;
    }

    private sealed class RecordingObserver<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private sealed class TestHarness : IDisposable
    {
        public WorkbenchViewModel Workbench { get; set; } = null!;
        public string CopiedText { get; set; } = string.Empty;
        public void Dispose() => Workbench.Dispose();
    }

    private sealed class FakeElevationService(bool isElevated) : IElevationService
    {
        public bool IsElevated() => isElevated;
        public UserIdentityInfo GetCurrentUser() => new(@"PC\user", "S-1-5-21-1-1000", isElevated, false);
        public DesktopSessionCheckResult CheckDesktopSessionUserMatch() => new(false, @"PC\user", @"PC\user", null);
    }

    private sealed class FakeRelauncher : IElevationRelauncher
    {
        public ElevationRelaunchResult TryRelaunchElevated(string elevatedAction, string? configPath = null)
            => new(ElevationRelaunchStatus.Launched);
    }

    private sealed class FakeDeElevatedLauncher : IDeElevatedProcessLauncher
    {
        public void LaunchUrl(string url) { }
        public void OpenFolder(string folderPath) { }
        public void OpenTerminal(string? workingDirectory = null) { }
        public void LaunchProcess(DeElevatedLaunchRequest request) { }
    }

    private sealed class FakeLifecycleService : ILifecycleService
    {
        public Task<StartResult> StartAsync(ConfigLoadResult configResult, StartOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new StartResult(true, "OK", "192.168.1.40"));
        public Task<StopResult> StopAsync(ConfigLoadResult configResult, StopOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new StopResult(true, "OK"));
        public Task<RestartResult> RestartAsync(ConfigLoadResult configResult, RestartOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new RestartResult(true, "OK"));
    }

    private sealed class FakeScheduledTaskService : IScheduledTaskService
    {
        public Task<ScheduledTaskState> GetTaskStateAsync(string taskName, CancellationToken cancellationToken = default)
            => Task.FromResult(ScheduledTaskState.Enabled);
        public Task<ScheduledTaskActionResult> EnableAsync(ConfigLoadResult configResult, string? executablePath = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScheduledTaskActionResult(true, "OK", ScheduledTaskState.Disabled, ScheduledTaskState.Enabled, true));
        public Task<ScheduledTaskActionResult> DisableAsync(ConfigLoadResult configResult, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScheduledTaskActionResult(true, "OK", ScheduledTaskState.Enabled, ScheduledTaskState.Disabled, true));
        public Task UnregisterTaskAsync(string taskName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeInstallService : IInstallService
    {
        public Task<InstallResult> InstallAsync(ConfigLocations locations, InstallOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new InstallResult(true, 0, "Installed"));
    }

    private sealed class FakeMaintenanceService : IMaintenanceService
    {
        public Task<UpdateResult> UpdateAsync(ConfigLoadResult configResult, UpdateOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new UpdateResult(true, "Updated"));
        public Task<UninstallResult> UninstallAsync(ConfigLoadResult configResult, UninstallOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new UninstallResult(true, "Uninstalled"));
    }

    private sealed class FakeLanCoordinator : ILanExposureCoordinator
    {
        public LanExposureSnapshot CurrentSnapshot { get; private set; } = new(false, true, "192.168.1.40", null, []);
        public event Action<LanExposureSnapshot>? SnapshotChanged;
        public int ReconcileCalls { get; private set; }
        public int ClearCalls { get; private set; }

        public void Publish(LanExposureSnapshot snapshot)
        {
            CurrentSnapshot = snapshot;
            SnapshotChanged?.Invoke(snapshot);
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<LanExposureSnapshot> ReconcileOnceAsync(CancellationToken cancellationToken = default)
        {
            ReconcileCalls++;
            return Task.FromResult(CurrentSnapshot);
        }

        public Task<IReadOnlyList<string>> ClearAsync(CancellationToken cancellationToken = default)
        {
            ClearCalls++;
            CurrentSnapshot = CurrentSnapshot with { Bindings = [] };
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeDockerApiClient : IDockerApiClient
    {
        public List<string> ActionsExecuted { get; } = [];
        public bool ThrowOnList { get; set; }
        public bool MultiPortWeb { get; set; }

        public Task<bool> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<DockerVersionDto> GetVersionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DockerVersionDto("29.5.3", "1.47", "1.24", "abc", "go1.24", "linux", "amd64", "6.6"));
        public Task<DockerInfoDto> GetInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DockerInfoDto("id", 2, 1, 0, 1, 2, "29.5.3", "Alpine", "linux", "x86_64", "6.6", 4, 8_000_000_000, "bare-docker", "/mnt/docker-data/docker"));
        public Task<DockerEngineStatus> GetEngineStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DockerEngineStatus(true, null, TimeSpan.FromMilliseconds(5), "29.5.3", "1.47", "6.6", "Alpine", "x86_64", 2, 1, 0, 1, 2, 4, 8_000_000_000, "/mnt/docker-data/docker", DateTimeOffset.UtcNow));

        public Task<IReadOnlyList<DockerContainerSummaryDto>> ListContainersAsync(bool all = true, CancellationToken cancellationToken = default)
        {
            if (ThrowOnList)
            {
                throw new HttpRequestException("Connection refused");
            }

            IReadOnlyList<DockerPortDto> webPorts = MultiPortWeb
                ? [
                    new DockerPortDto("0.0.0.0", 80, 8080, "tcp"),
                    new DockerPortDto("0.0.0.0", 443, 8443, "tcp"),
                    new DockerPortDto("0.0.0.0", 5353, 5353, "udp")
                ]
                : [new DockerPortDto("0.0.0.0", 80, 8080, "tcp")];

            IReadOnlyList<DockerContainerSummaryDto> list =
            [
                new DockerContainerSummaryDto(
                    "c1", ["/web"], "nginx:alpine", "img1", "nginx", 0, "running", "Up 5m",
                    webPorts,
                    new Dictionary<string, string> { ["app"] = "web" },
                    null),
                new DockerContainerSummaryDto(
                    "c2", ["/db"], "postgres:16", "img2", "postgres", 0, "exited", "Exited (0)",
                    [],
                    null,
                    null)
            ];
            return Task.FromResult(list);
        }

        public Task<DockerContainerInspectDto> InspectContainerAsync(string containerId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new DockerContainerInspectDto(
                containerId,
                "/web",
                "2026-11-30T10:00:00Z",
                new DockerContainerStateDto("running", true, false, false, false, false, 123, 0, null, null, null, null),
                "img1",
                0,
                "linux",
                new DockerContainerConfigDto(
                    "web", "nginx:alpine", ["PORT=8080"], ["nginx", "-g", "daemon off;"], null, "/app",
                    new Dictionary<string, string> { ["com.docker.compose.service"] = "web" },
                    false, null),
                new DockerHostConfigDto("bridge", null, new DockerRestartPolicyDto("unless-stopped", 0), null),
                new DockerNetworkSettingsDto(
                    "172.22.0.2",
                    new Dictionary<string, IReadOnlyList<DockerPortBindingDto>?>
                    {
                        ["80/tcp"] = [new DockerPortBindingDto("0.0.0.0", "8080")]
                    },
                    null),
                null));
        }

        public Task StartContainerAsync(string containerId, CancellationToken cancellationToken = default) { ActionsExecuted.Add($"start:{containerId}"); return Task.CompletedTask; }
        public Task StopContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default) { ActionsExecuted.Add($"stop:{containerId}"); return Task.CompletedTask; }
        public Task RestartContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default) { ActionsExecuted.Add($"restart:{containerId}"); return Task.CompletedTask; }
        public Task PauseContainerAsync(string containerId, CancellationToken cancellationToken = default) { ActionsExecuted.Add($"pause:{containerId}"); return Task.CompletedTask; }
        public Task UnpauseContainerAsync(string containerId, CancellationToken cancellationToken = default) { ActionsExecuted.Add($"unpause:{containerId}"); return Task.CompletedTask; }
        public Task RemoveContainerAsync(string containerId, bool force = false, bool removeVolumes = false, CancellationToken cancellationToken = default) { ActionsExecuted.Add($"remove:{containerId}"); return Task.CompletedTask; }

        public async IAsyncEnumerable<DockerEventDto> StreamEventsOnceAsync(
            IReadOnlyCollection<string>? containerActions = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<DockerLogEntry> StreamContainerLogsAsync(
            string containerId,
            DockerLogOptions? options = null,
            bool? isTty = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new DockerLogEntry(DockerLogStreamType.Stdout, "server listening on 8080", DateTimeOffset.UtcNow);
            yield return new DockerLogEntry(DockerLogStreamType.Stderr, "ready", DateTimeOffset.UtcNow);
            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<DockerContainerStatsSample> StreamContainerStatsAsync(
            string containerId,
            bool stream = true,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new DockerContainerStatsSample(DateTimeOffset.UtcNow, 12.5, 64_000_000, 1_000_000_000, 6.4, 2048, 4096);
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
