using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using Avalonia;
using Eslinga.Gui;
using Eslinga.Gui.Localization;
using Eslinga.Gui.Security;
using Eslinga.Gui.UI;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Security;
using Xunit;

namespace Eslinga.Tests;

public sealed class TrayFlyoutTests
{
    [Theory]
    [InlineData(1.0, 1920, 1032)]
    [InlineData(1.25, 1920, 1032)]
    [InlineData(1.5, 2880, 1548)]
    public void Positioner_AnchorsBottomRightWithinWorkingAreaAcrossDpi(double scaling, int workRight, int workBottom)
    {
        PixelRect workingArea = new(0, 0, workRight, workBottom);
        PixelPoint pos = TrayFlyoutPositioner.ComputePosition(workingArea, scaling, logicalWidth: 390, logicalHeight: 430);

        int expectedPhysicalWidth = (int)Math.Ceiling(390 * scaling);
        int expectedPhysicalHeight = (int)Math.Ceiling(430 * scaling);

        Assert.True(pos.X >= 0);
        Assert.True(pos.Y >= 0);
        Assert.True(pos.X + expectedPhysicalWidth <= workRight);
        Assert.True(pos.Y + expectedPhysicalHeight <= workBottom);
    }

    [Fact]
    public void TrayIconGenerator_ProducesValidPngSignatureForEveryState()
    {
        foreach (TrayEngineState state in Enum.GetValues<TrayEngineState>())
        {
            byte[] png = TrayIconGenerator.BuildPngBytes(state);
            Assert.True(png.Length > 64);
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        }
    }

    [Fact]
    public async Task ViewModel_HidesAdminBadgeWhenNonElevated_AndLaunchesGanchoInsteadOfSelfElevating()
    {
        FakeElevationService elevation = new(isElevated: false);
        FakeGanchoIpcClient gancho = new() { Available = false };
        FakeRelauncher relauncher = new(ElevationRelaunchStatus.Launched)
        {
            OnLaunchGancho = () => gancho.Available = true
        };
        FakeDeElevatedLauncher browserLauncher = new();
        bool exitRequested = false;

        TrayFlyoutViewModel vm = CreateViewModel(elevation, relauncher, browserLauncher, gancho);
        vm.RequestExit += () => exitRequested = true;

        Assert.False(vm.ShowAdminBadge);

        await vm.StartEngineAsync();

        Assert.Null(relauncher.LastAction);
        Assert.Equal(1, relauncher.GanchoLaunchCount);
        Assert.Contains(gancho.SentRequests, r => r.Command == GanchoCommands.Start);
        Assert.False(exitRequested);
    }

    [Fact]
    public async Task ViewModel_ShowsAdminBadgeWhenElevated_AndLaunchesBrowserDeElevated()
    {
        FakeElevationService elevation = new(isElevated: true);
        FakeRelauncher relauncher = new(ElevationRelaunchStatus.Launched);
        FakeDeElevatedLauncher browserLauncher = new();

        TrayFlyoutViewModel vm = CreateViewModel(elevation, relauncher, browserLauncher);
        Assert.True(vm.ShowAdminBadge);

        await vm.RefreshStateAsync();
        Assert.Equal(TrayEngineState.Running, vm.EngineState);
        Assert.Single(vm.Services);

        vm.OpenServiceInBrowser(vm.Services[0]);
        Assert.Equal("http://127.0.0.1:8080", browserLauncher.LastUrl);
        Assert.Null(relauncher.LastAction);
    }

    [Fact]
    public async Task ViewModel_IncludesLoopbackBoundContainersInServicesWithLocalUrl()
    {
        FakeElevationService elevation = new(isElevated: false);
        FakeRelauncher relauncher = new(ElevationRelaunchStatus.Launched);
        FakeDeElevatedLauncher browserLauncher = new();

        ConfigLoadResult cfg = new(
            EslingaConfig.CreateDefault(),
            new ResolvedConfigPaths("d", "v", "dl", "logs", "bk", "certs"),
            @"C:\fake\etc\config.json",
            @"C:\fake\etc",
            false);

        TrayFlyoutViewModel vm = new(
            cfg,
            new LocalizationService(AppLanguagePreference.English),
            elevation,
            relauncher,
            browserLauncher,
            new EslingaLogger([]),
            _ => new DockerApiClient(
                new StubDockerHandler("""[{"Id":"j1","Names":["/servarr-jackett-1"],"State":"running","Ports":[{"IP":"127.0.0.1","PrivatePort":9117,"PublicPort":9117,"Type":"tcp"}]}]"""),
                new Uri("https://127.0.0.1:2376")),
            () => new FakeLifecycleService(),
            () => new FakeScheduledTaskService());

        await vm.RefreshStateAsync();

        FlyoutServiceItem svc = Assert.Single(vm.Services);
        Assert.Equal("servarr-jackett-1", svc.ContainerName);
        Assert.Equal("http://127.0.0.1:9117", svc.BrowserUrl);
        Assert.Equal("127.0.0.1:9117", svc.CopyAddress);
        Assert.Contains("Local", svc.PortsSummary, StringComparison.Ordinal);

        vm.OpenServiceInBrowser(svc);
        Assert.Equal("http://127.0.0.1:9117", browserLauncher.LastUrl);
    }

    [Fact]
    public void Program_TryExtractGuiStartupArgs_RecognizesElevatedAndTrayGuiLaunch()
    {
        Assert.True(Program.TryExtractGuiStartupArgs([], out string? action0, out _, out bool tray0));
        Assert.Null(action0);
        Assert.False(tray0);

        Assert.False(Program.TryExtractGuiStartupArgs(["gui"], out _, out _, out _));
        Assert.False(Program.TryExtractGuiStartupArgs(["gui", "--tray"], out _, out _, out _));

        Assert.True(Program.TryExtractGuiStartupArgs(["--tray"], out string? actionFlagTray, out _, out bool trayDirect));
        Assert.Null(actionFlagTray);
        Assert.True(trayDirect);

        Assert.True(Program.TryExtractGuiStartupArgs(["-Tray", "--config", @"C:\repo\etc\config.json"], out string? actionTrayCfg, out string? cfgTray, out bool trayCfg));
        Assert.Null(actionTrayCfg);
        Assert.Equal(@"C:\repo\etc\config.json", cfgTray);
        Assert.True(trayCfg);

        Assert.False(Program.TryExtractGuiStartupArgs(["--help"], out _, out _, out _));

        Assert.True(Program.TryExtractGuiStartupArgs(["--elevated-action", "start", "--config", @"C:\repo\etc\config.json"], out string? action1, out string? cfg1, out bool trayElev));
        Assert.Equal("start", action1);
        Assert.Equal(@"C:\repo\etc\config.json", cfg1);
        Assert.False(trayElev);

        Assert.False(Program.TryExtractGuiStartupArgs(["status", "--json"], out _, out _, out _));
    }

    private static TrayFlyoutViewModel CreateViewModel(
        IElevationService elevation,
        IElevationRelauncher relauncher,
        IDeElevatedProcessLauncher browserLauncher,
        IGanchoIpcClient? ganchoClient = null)
    {
        ConfigLoadResult cfg = new(
            EslingaConfig.CreateDefault(),
            new ResolvedConfigPaths("d", "v", "dl", "logs", "bk", "certs"),
            @"C:\fake\etc\config.json",
            @"C:\fake\etc",
            false);

        return new TrayFlyoutViewModel(
            cfg,
            new LocalizationService(AppLanguagePreference.English),
            elevation,
            relauncher,
            browserLauncher,
            new EslingaLogger([]),
            _ => new DockerApiClient(new StubDockerHandler(), new Uri("https://127.0.0.1:2376")),
            () => new FakeLifecycleService(),
            () => new FakeScheduledTaskService(),
            ganchoClient: ganchoClient);
    }

    private sealed class FakeGanchoIpcClient : IGanchoIpcClient
    {
        public string PipeName => "fake-tray-pipe";
        public bool Available { get; set; }
        public List<GanchoRequest> SentRequests { get; } = [];

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(Available);

        public Task<GanchoResponse> SendAsync(GanchoRequest request, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            SentRequests.Add(request);
            GanchoStatusDto status = new(true, 1234, true, true, false, null);
            return Task.FromResult(new GanchoResponse(Ok: true, ExitCode: 0, Message: "OK", Status: status));
        }
    }

    private sealed class FakeElevationService(bool isElevated) : IElevationService
    {
        public bool IsElevated() => isElevated;
        public UserIdentityInfo GetCurrentUser() => new(@"PC\user", "S-1-5-21-1-1000", isElevated, false);
        public DesktopSessionCheckResult CheckDesktopSessionUserMatch() => new(false, @"PC\user", @"PC\user", null);
    }

    private sealed class FakeRelauncher(ElevationRelaunchStatus status) : IElevationRelauncher
    {
        public string? LastAction { get; private set; }
        public int GanchoLaunchCount { get; private set; }
        public Action? OnLaunchGancho { get; init; }

        public ElevationRelaunchResult TryRelaunchElevated(string elevatedAction, string? configPath = null)
        {
            LastAction = elevatedAction;
            return new ElevationRelaunchResult(status);
        }

        public ElevationRelaunchResult TryLaunchGanchoElevated(string? configPath = null)
        {
            GanchoLaunchCount++;
            OnLaunchGancho?.Invoke();
            return new ElevationRelaunchResult(status);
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
            => Task.FromResult(new StartResult(true, "Started", "192.168.1.24"));
        public Task<StopResult> StopAsync(ConfigLoadResult configResult, StopOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new StopResult(true, "Stopped"));
        public Task<RestartResult> RestartAsync(ConfigLoadResult configResult, RestartOptions? options = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new RestartResult(true, "Restarted", new StartResult(true, "Started", "192.168.1.24")));
    }

    private sealed class FakeScheduledTaskService : IScheduledTaskService
    {
        public Task<ScheduledTaskState> GetTaskStateAsync(string taskName, CancellationToken cancellationToken = default)
            => Task.FromResult(ScheduledTaskState.Enabled);
        public Task<ScheduledTaskActionResult> EnableAsync(ConfigLoadResult configResult, string? executablePath = null, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScheduledTaskActionResult(true, "Enabled", ScheduledTaskState.Disabled, ScheduledTaskState.Enabled, true));
        public Task<ScheduledTaskActionResult> DisableAsync(ConfigLoadResult configResult, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScheduledTaskActionResult(true, "Disabled", ScheduledTaskState.Enabled, ScheduledTaskState.Disabled, true));
        public Task UnregisterTaskAsync(string taskName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubDockerHandler(string? containersJson = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? "/";
            string body = path switch
            {
                "/_ping" => "OK",
                "/version" => """{"Version":"27.5.1","ApiVersion":"1.47"}""",
                "/info" => """{"Containers":1,"ContainersRunning":1,"ContainersPaused":0,"ContainersStopped":0,"Images":1,"NCPU":4,"MemTotal":8589934592}""",
                "/containers/json" => containersJson ?? """[{"Id":"abc","Names":["/plantuml"],"State":"running","Ports":[{"IP":"0.0.0.0","PrivatePort":8080,"PublicPort":8080,"Type":"tcp"}]}]""",
                _ => "{}"
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
