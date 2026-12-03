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
using Eslinga.Core.Ipc;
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

    [Fact]
    public async Task ContainersViewModel_LoopbackAndLanPorts_ResolveScopeAddressAndOpenUrlCorrectly()
    {
        FakeDockerApiClient docker = new()
        {
            CustomContainers =
            [
                new DockerContainerSummaryDto(
                    "c-jackett",
                    ["/servarr-jackett-1"],
                    "lscr.io/linuxserver/jackett:latest",
                    "img-j",
                    "/init",
                    0,
                    "running",
                    "Up 10m",
                    [
                        new DockerPortDto("127.0.0.1", 9117, 9117, "tcp"),
                        new DockerPortDto("0.0.0.0", 80, 8080, "tcp"),
                        new DockerPortDto("::", 80, 8080, "tcp")
                    ],
                    null,
                    null)
            ],
            CustomInspects = new Dictionary<string, DockerContainerInspectDto>(StringComparer.Ordinal)
            {
                ["c-jackett"] = new DockerContainerInspectDto(
                    "c-jackett",
                    "/servarr-jackett-1",
                    "2026-12-01T00:00:00Z",
                    new DockerContainerStateDto("running", true, false, false, false, false, 123, 0, null, null, null, null),
                    "img-j",
                    0,
                    "linux",
                    new DockerContainerConfigDto("jackett", "lscr.io/linuxserver/jackett:latest", null, null, null, "/", null, false, null),
                    new DockerHostConfigDto("bridge", null, null, null),
                    new DockerNetworkSettingsDto(
                        "172.22.0.5",
                        new Dictionary<string, IReadOnlyList<DockerPortBindingDto>?>
                        {
                            ["9117/tcp"] = [new DockerPortBindingDto("127.0.0.1", "9117")],
                            ["80/tcp"] = [new DockerPortBindingDto("0.0.0.0", "8080"), new DockerPortBindingDto("::", "8080")]
                        },
                        null),
                    null)
            }
        };

        FakeLanCoordinator lanCoord = new("192.168.1.2");
        using var harness = CreateHarness(isElevated: true, docker, lanCoord);

        await harness.Workbench.Tray.RefreshStateAsync();
        await harness.Workbench.Containers.RefreshContainersAsync();
        for (int i = 0; i < 40 && harness.Workbench.Containers.SelectedPortItems.Count < 2; i++)
        {
            await Task.Delay(25);
        }

        Assert.Equal(2, harness.Workbench.Containers.SelectedPortItems.Count);
        Assert.Contains(harness.Workbench.Containers.SelectedPortItems, r => r.LanAddress == "192.168.1.2:8080" && !r.IsLocalScope && r.ScopeLabel == "LAN");
        Assert.Contains(harness.Workbench.Containers.SelectedPortItems, r => r.LanAddress == "127.0.0.1:9117" && r.IsLocalScope && r.ScopeLabel == "Local");

        ContainerListItem? selected = harness.Workbench.Containers.SelectedContainer;
        Assert.NotNull(selected);
        Assert.Equal("servarr-jackett-1", selected.Name);
        Assert.True(harness.Workbench.Containers.CanOpenMultipleInBrowser);
        Assert.Collection(
            selected.ResolvedBrowserTargets,
            lanTarget =>
            {
                Assert.Equal(8080, lanTarget.Port);
                Assert.Equal("http://192.168.1.2:8080", lanTarget.Url);
                Assert.False(lanTarget.IsLocal);
            },
            localTarget =>
            {
                Assert.Equal(9117, localTarget.Port);
                Assert.Equal("http://127.0.0.1:9117", localTarget.Url);
                Assert.True(localTarget.IsLocal);
                Assert.Equal("Open :9117 (Local)", localTarget.MenuLabel);
            });

        // Also verify single loopback-only container enables CanOpenInBrowser and opens 127.0.0.1
        docker.CustomContainers =
        [
            new DockerContainerSummaryDto(
                "c-jackett-only",
                ["/servarr-jackett-only"],
                "lscr.io/linuxserver/jackett:latest",
                "img-j",
                "/init",
                0,
                "running",
                "Up 10m",
                [new DockerPortDto("127.0.0.1", 9117, 9117, "tcp")],
                null,
                null)
        ];
        docker.CustomInspects["c-jackett-only"] = new DockerContainerInspectDto(
            "c-jackett-only",
            "/servarr-jackett-only",
            "2026-12-01T00:00:00Z",
            new DockerContainerStateDto("running", true, false, false, false, false, 123, 0, null, null, null, null),
            "img-j",
            0,
            "linux",
            new DockerContainerConfigDto("jackett", "lscr.io/linuxserver/jackett:latest", null, null, null, "/", null, false, null),
            new DockerHostConfigDto("bridge", null, null, null),
            new DockerNetworkSettingsDto(
                "172.22.0.5",
                new Dictionary<string, IReadOnlyList<DockerPortBindingDto>?>
                {
                    ["9117/tcp"] = [new DockerPortBindingDto("127.0.0.1", "9117")]
                },
                null),
            null);

        await harness.Workbench.Containers.RefreshContainersAsync();
        for (int i = 0; i < 40 && harness.Workbench.Containers.SelectedPortItems.Count == 0; i++)
        {
            await Task.Delay(25);
        }

        Assert.True(harness.Workbench.Containers.CanOpenInBrowser);
        Assert.Equal("http://127.0.0.1:9117", harness.Workbench.Containers.SelectedContainer?.BrowserUrl);

        ContainerPortRow portRow = Assert.Single(harness.Workbench.Containers.SelectedPortItems);
        Assert.Equal("127.0.0.1:9117", portRow.LanAddress);
        Assert.True(portRow.IsLocalScope);
        Assert.Equal("Local", portRow.ScopeLabel);
        Assert.True(portRow.HasBrowserUrl);
        Assert.Equal("http://127.0.0.1:9117", portRow.BrowserUrl);

        harness.Workbench.Containers.OpenSelectedInBrowser();
        Assert.Equal("http://127.0.0.1:9117", harness.Launcher.LastUrl);
    }

    [Fact]
    public async Task LanPortsViewModel_HidesReadOnlyElevationHint_WhenGanchoConnects()
    {
        FakeDockerApiClient docker = new();
        FakeGanchoIpcClient gancho = new() { Available = false };
        using var harness = CreateHarness(isElevated: false, docker, ganchoClient: gancho);

        List<string?> changedProps = [];
        harness.Workbench.LanPorts.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        Assert.True(harness.Workbench.LanPorts.ShowReadOnlyElevationHint);

        gancho.Available = true;
        await harness.Workbench.Tray.RefreshStateAsync();

        Assert.True(harness.Workbench.Tray.IsGanchoConnected);
        Assert.False(harness.Workbench.LanPorts.ShowReadOnlyElevationHint);
        Assert.Contains(nameof(LanPortsViewModel.ShowReadOnlyElevationHint), changedProps);
    }

    [Fact]
    public async Task NonHttpTcpPorts_OmitBrowserUrlAcrossTrayContainersAndLanPorts_WhileKeepingCopy()
    {
        FakeDockerApiClient docker = new()
        {
            CustomContainers =
            [
                new DockerContainerSummaryDto(
                    "c-tx",
                    ["/servarr-transmission-1"],
                    "lscr.io/linuxserver/transmission:latest",
                    "img-tx",
                    "/init",
                    0,
                    "running",
                    "Up 15m",
                    [
                        new DockerPortDto("0.0.0.0", 9091, 9091, "tcp"),
                        new DockerPortDto("0.0.0.0", 51413, 51413, "tcp"),
                        new DockerPortDto("0.0.0.0", 51413, 51413, "udp")
                    ],
                    null,
                    null)
            ],
            CustomInspects = new Dictionary<string, DockerContainerInspectDto>(StringComparer.Ordinal)
            {
                ["c-tx"] = new DockerContainerInspectDto(
                    "c-tx",
                    "/servarr-transmission-1",
                    "2026-12-01T00:00:00Z",
                    new DockerContainerStateDto("running", true, false, false, false, false, 456, 0, null, null, null, null),
                    "img-tx",
                    0,
                    "linux",
                    new DockerContainerConfigDto("transmission", "lscr.io/linuxserver/transmission:latest", null, null, null, "/", null, false, null),
                    new DockerHostConfigDto("bridge", null, null, null),
                    new DockerNetworkSettingsDto(
                        "172.22.0.8",
                        new Dictionary<string, IReadOnlyList<DockerPortBindingDto>?>
                        {
                            ["9091/tcp"] = [new DockerPortBindingDto("0.0.0.0", "9091")],
                            ["51413/tcp"] = [new DockerPortBindingDto("0.0.0.0", "51413")],
                            ["51413/udp"] = [new DockerPortBindingDto("0.0.0.0", "51413")]
                        },
                        null),
                    null)
            }
        };

        FakeLanCoordinator lanCoord = new("192.168.1.40");
        using var harness = CreateHarness(isElevated: true, docker, lanCoord);

        await harness.Workbench.Tray.RefreshStateAsync();
        await harness.Workbench.Containers.RefreshContainersAsync();
        for (int i = 0; i < 40 && harness.Workbench.Containers.SelectedPortItems.Count < 3; i++)
        {
            await Task.Delay(25);
        }

        // Tray flyout should only expose 9091 for browser opening, not 51413/tcp.
        FlyoutServiceItem flyoutSvc = Assert.Single(harness.Workbench.Tray.Services);
        Assert.True(flyoutSvc.HasSingleBrowserUrl);
        Assert.False(flyoutSvc.HasMultipleBrowserUrls);
        Assert.Equal("http://192.168.1.40:9091", flyoutSvc.BrowserUrl);

        // Container detail ports should allow Open on 9091/tcp and omit Open on 51413/tcp and 51413/udp while preserving Copy.
        ContainerPortRow row9091 = Assert.Single(harness.Workbench.Containers.SelectedPortItems, r => r.PublicPort == 9091);
        Assert.True(row9091.HasBrowserUrl);
        Assert.Equal("http://192.168.1.40:9091", row9091.BrowserUrl);

        ContainerPortRow row51413Tcp = Assert.Single(harness.Workbench.Containers.SelectedPortItems, r => r.PublicPort == 51413 && r.Protocol == "TCP");
        Assert.False(row51413Tcp.HasBrowserUrl);
        Assert.Null(row51413Tcp.BrowserUrl);
        harness.Workbench.Containers.CopyPortAddress(row51413Tcp);
        Assert.Equal("192.168.1.40:51413", harness.CopiedText);

        // LanPortsViewModel should likewise hide Open for 51413/tcp while keeping Copy.
        lanCoord.Publish(new LanExposureSnapshot(
            IsRunning: true,
            IsEnabled: true,
            ListenAddress: "192.168.1.40",
            LastReconciledAt: DateTimeOffset.UtcNow,
            Bindings:
            [
                new LanPortBindingState(new LanPortKey(9091, LanProtocol.Tcp), "c-tx", "servarr-transmission-1", 9091, "192.168.1.40", "172.22.0.8", "rule1", LanPortBindingStatus.Active),
                new LanPortBindingState(new LanPortKey(51413, LanProtocol.Tcp), "c-tx", "servarr-transmission-1", 51413, "192.168.1.40", "172.22.0.8", "rule2", LanPortBindingStatus.Active),
                new LanPortBindingState(new LanPortKey(51413, LanProtocol.Udp), "c-tx", "servarr-transmission-1", 51413, "192.168.1.40", "172.22.0.8", "rule3", LanPortBindingStatus.Active)
            ]));

        LanPortRowItem lan9091 = Assert.Single(harness.Workbench.LanPorts.Rows, r => r.PublicPort == 9091);
        Assert.True(lan9091.HasBrowserUrl);
        Assert.Equal("http://192.168.1.40:9091", lan9091.BrowserUrl);

        LanPortRowItem lan51413Tcp = Assert.Single(harness.Workbench.LanPorts.Rows, r => r.PublicPort == 51413 && r.ProtocolText == "TCP");
        Assert.False(lan51413Tcp.HasBrowserUrl);
        Assert.Null(lan51413Tcp.BrowserUrl);
        Assert.Equal("192.168.1.40:51413", lan51413Tcp.CopyAddress);
    }

    [Fact]
    public async Task ContainersViewModel_InternalOnlyExposePorts_DisplayInternalBadgeWithoutOpenOrCopy()
    {
        FakeDockerApiClient docker = new()
        {
            CustomContainers =
            [
                new DockerContainerSummaryDto(
                    "c-flare",
                    ["/servarr-flaresolverr-1"],
                    "ghcr.io/flaresolverr/flaresolverr:latest",
                    "img-f",
                    "/init",
                    0,
                    "running",
                    "Up 5m (healthy)",
                    [new DockerPortDto(null, 8191, null, "tcp")],
                    null,
                    null)
            ],
            CustomInspects = new Dictionary<string, DockerContainerInspectDto>(StringComparer.Ordinal)
            {
                ["c-flare"] = new DockerContainerInspectDto(
                    "c-flare",
                    "/servarr-flaresolverr-1",
                    "2026-12-01T00:00:00Z",
                    new DockerContainerStateDto("running", true, false, false, false, false, 789, 0, null, null, null, null),
                    "img-f",
                    0,
                    "linux",
                    new DockerContainerConfigDto("flaresolverr", "ghcr.io/flaresolverr/flaresolverr:latest", null, null, null, "/", null, false, null),
                    new DockerHostConfigDto("bridge", null, null, null),
                    new DockerNetworkSettingsDto(
                        "172.22.0.9",
                        new Dictionary<string, IReadOnlyList<DockerPortBindingDto>?>
                        {
                            ["8191/tcp"] = null
                        },
                        null),
                    null)
            }
        };

        using var harness = CreateHarness(isElevated: false, docker);

        await harness.Workbench.Tray.RefreshStateAsync();
        await harness.Workbench.Containers.RefreshContainersAsync();
        for (int i = 0; i < 40 && harness.Workbench.Containers.SelectedPortItems.Count == 0; i++)
        {
            await Task.Delay(25);
        }

        Assert.Empty(harness.Workbench.Tray.Services);
        ContainerPortRow row = Assert.Single(harness.Workbench.Containers.SelectedPortItems);
        Assert.Equal(8191, row.PrivatePort);
        Assert.True(row.IsInternalOnly);
        Assert.Equal("-", row.PublicPortText);
        Assert.Equal("Internal", row.ScopeLabel);
        Assert.False(row.HasBrowserUrl);
        Assert.False(row.HasCopyAddress);
    }

    [Fact]
    public async Task ContainersViewModel_ClearAndRestartSelected_ReattachesLogStreamWithSinceTimestamp()
    {
        FakeDockerApiClient docker = new();
        using var harness = CreateHarness(isElevated: true, docker);

        await harness.Workbench.Containers.RefreshContainersAsync();
        for (int i = 0; i < 40 && docker.LogStreamCount == 0; i++)
        {
            await Task.Delay(25);
        }

        Assert.Equal(1, docker.LogStreamCount);
        Assert.Null(docker.LastLogOptions?.SinceUnixSeconds);

        harness.Workbench.Containers.ClearVisibleLogs();
        Assert.Equal(0, harness.Workbench.Containers.Logs.FilteredCount);

        await harness.Workbench.Containers.RestartSelectedAsync();
        for (int i = 0; i < 40 && (docker.LogStreamCount < 2 || harness.Workbench.Containers.Logs.FilteredCount == 0); i++)
        {
            await Task.Delay(25);
        }

        Assert.True(docker.LogStreamCount >= 2);
        Assert.True(docker.LastLogOptions?.SinceUnixSeconds.HasValue);
        Assert.True(harness.Workbench.Containers.Logs.FilteredCount >= 2);
    }

    [Fact]
    public async Task SettingsDangerZone_UninstallDialogDefaultsAndGanchoOnlyExecution()
    {
        FakeDockerApiClient docker = new();
        FakeGanchoIpcClient gancho = new() { Available = false };
        FakeRelauncher relauncher = new()
        {
            OnLaunchGancho = () => gancho.Available = true
        };
        using var harness = CreateHarness(
            isElevated: false,
            docker,
            ganchoClient: gancho,
            relauncherOverride: relauncher);

        UninstallConfirmationDialogViewModel dialogVm = new(harness.Workbench.Settings);
        Assert.False(dialogVm.DeleteDockerData);
        Assert.False(dialogVm.DeleteBackups);
        Assert.True(dialogVm.RemoveConfiguration);
        Assert.False(dialogVm.IsConfirmed);
        Assert.False(dialogVm.CanUninstall);

        dialogVm.DeleteDockerData = true;
        dialogVm.IsConfirmed = true;
        Assert.True(dialogVm.CanUninstall);

        bool succeeded = await dialogVm.ExecuteAsync();

        Assert.True(succeeded);
        Assert.False(relauncher.CalledGuiRelaunch);
        Assert.Equal(1, relauncher.GanchoLaunchCount);
        Assert.Contains(gancho.SentRequests, r =>
            r.Command == GanchoCommands.Uninstall &&
            r.DeleteDockerData == true &&
            r.DeleteBackups == false &&
            r.RemoveConfiguration == true);
        Assert.Contains(gancho.SentRequests, r => r.Command == GanchoCommands.Shutdown);
    }

    private static TestHarness CreateHarness(
        bool isElevated,
        FakeDockerApiClient docker,
        FakeLanCoordinator? lanCoordinator = null,
        string? configPathOverride = null,
        IGanchoIpcClient? ganchoClient = null,
        IElevationRelauncher? relauncherOverride = null)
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
        IElevationRelauncher relauncher = relauncherOverride ?? new FakeRelauncher();
        FakeDeElevatedLauncher launcher = new();
        harness.Launcher = launcher;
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
            clipboardCopy: txt => harness.CopiedText = txt,
            ganchoClient: ganchoClient);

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
        public FakeDeElevatedLauncher Launcher { get; set; } = null!;
        public string CopiedText { get; set; } = string.Empty;
        public void Dispose() => Workbench.Dispose();
    }

    private sealed class FakeGanchoIpcClient : IGanchoIpcClient
    {
        public string PipeName => "fake-wb-pipe";
        public bool Available { get; set; }
        public List<GanchoRequest> SentRequests { get; } = [];

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(Available);

        public Task<GanchoResponse> SendAsync(GanchoRequest request, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (!Available)
            {
                throw new TimeoutException("Gancho pipe unavailable.");
            }

            SentRequests.Add(request);
            GanchoStatusDto status = new(true, 4321, true, true, true, "192.168.1.40");
            return Task.FromResult(new GanchoResponse(Ok: true, ExitCode: 0, Message: "OK", Status: status));
        }
    }

    private sealed class FakeElevationService(bool isElevated) : IElevationService
    {
        public bool IsElevated() => isElevated;
        public UserIdentityInfo GetCurrentUser() => new(@"PC\user", "S-1-5-21-1-1000", isElevated, false);
        public DesktopSessionCheckResult CheckDesktopSessionUserMatch() => new(false, @"PC\user", @"PC\user", null);
    }

    private sealed class FakeRelauncher : IElevationRelauncher
    {
        public bool CalledGuiRelaunch { get; private set; }
        public int GanchoLaunchCount { get; private set; }
        public Action? OnLaunchGancho { get; init; }

        public ElevationRelaunchResult TryRelaunchElevated(string elevatedAction, string? configPath = null)
        {
            CalledGuiRelaunch = true;
            return new(ElevationRelaunchStatus.Launched);
        }

        public ElevationRelaunchResult TryLaunchGanchoElevated(string? configPath = null)
        {
            GanchoLaunchCount++;
            OnLaunchGancho?.Invoke();
            return new(ElevationRelaunchStatus.Launched);
        }
    }

    private sealed class FakeDeElevatedLauncher : IDeElevatedProcessLauncher
    {
        public string? LastUrl { get; private set; }
        public void LaunchUrl(string url) => LastUrl = url;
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

    private sealed class FakeLanCoordinator(string listenAddress = "192.168.1.40") : ILanExposureCoordinator
    {
        public LanExposureSnapshot CurrentSnapshot { get; private set; } = new(false, true, listenAddress, null, []);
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
        public IReadOnlyList<DockerContainerSummaryDto>? CustomContainers { get; set; }
        public Dictionary<string, DockerContainerInspectDto>? CustomInspects { get; set; }
        public DockerLogOptions? LastLogOptions { get; private set; }
        public int LogStreamCount { get; private set; }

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

            if (CustomContainers is not null)
            {
                return Task.FromResult(CustomContainers);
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
            if (CustomInspects is not null && CustomInspects.TryGetValue(containerId, out DockerContainerInspectDto? custom))
            {
                return Task.FromResult(custom);
            }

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
            LastLogOptions = options;
            LogStreamCount++;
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
