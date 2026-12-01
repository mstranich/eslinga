using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia.Media;
using Eslinga.Gui.Localization;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Security;

namespace Eslinga.Gui.UI.Workbench;

public sealed record ContainerListItem(
    string Id,
    string Name,
    string Image,
    string State,
    string StatusText,
    bool IsRunning,
    bool IsPaused,
    string? BrowserUrl,
    string PortsSummary,
    IReadOnlyList<BrowserPortTarget>? BrowserTargets = null)
{
    private static readonly IBrush RunningBrush = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush PausedBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IBrush StoppedBrush = new SolidColorBrush(Color.Parse("#94A3B8"));

    public IReadOnlyList<BrowserPortTarget> ResolvedBrowserTargets => BrowserTargets ?? [];
    public bool HasSingleBrowserUrl => ResolvedBrowserTargets.Count == 1 || (ResolvedBrowserTargets.Count == 0 && !string.IsNullOrWhiteSpace(BrowserUrl));
    public bool HasMultipleBrowserUrls => ResolvedBrowserTargets.Count > 1;

    public IBrush DotBrush => IsPaused
        ? PausedBrush
        : IsRunning
            ? RunningBrush
            : StoppedBrush;
}

public sealed record KeyValueRow(string Key, string Value, bool IsAlternate)
{
    private static readonly IBrush ZebraBrush = new SolidColorBrush(Color.FromArgb(16, 136, 136, 136));
    public IBrush RowBackground => IsAlternate ? ZebraBrush : Brushes.Transparent;
}

public sealed record ContainerPortRow(
    int PrivatePort,
    int PublicPort,
    string Protocol,
    string LanAddress,
    bool HasBrowserUrl,
    string? BrowserUrl,
    string OpenLabel,
    string CopyLabel,
    bool IsLocalScope = false,
    string ScopeLabel = "LAN",
    bool IsInternalOnly = false)
{
    private static readonly IBrush LanScopeBrush = new SolidColorBrush(Color.Parse("#0284C7"));
    private static readonly IBrush LocalScopeBrush = new SolidColorBrush(Color.Parse("#64748B"));
    private static readonly IBrush InternalScopeBrush = new SolidColorBrush(Color.Parse("#94A3B8"));

    public string PublicPortText => IsInternalOnly || PublicPort <= 0
        ? "-"
        : PublicPort.ToString(CultureInfo.InvariantCulture);

    public bool HasCopyAddress => !IsInternalOnly && !string.IsNullOrWhiteSpace(LanAddress);

    public IBrush ScopeBadgeBrush => IsInternalOnly
        ? InternalScopeBrush
        : IsLocalScope
            ? LocalScopeBrush
            : LanScopeBrush;
}

/// <summary>
/// Master-detail ViewModel for the Containers workbench tab (list, inspect, live logs, stats, lifecycle).
/// </summary>
public sealed class ContainersViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly TrayFlyoutViewModel _trayVm;
    private readonly Func<ConfigLoadResult> _getConfig;
    private readonly Func<ConfigLoadResult, IDockerApiClient> _dockerClientFactory;
    private readonly IDeElevatedProcessLauncher _deElevatedLauncher;
    private readonly IEslingaLogger _logger;
    private readonly Action<Action> _uiPost;

    private readonly List<DockerContainerSummaryDto> _allContainers = [];
    private readonly IDisposable _stateSubscription;
    private readonly Lock _detailSyncGate = new();
    private IReadOnlyList<DockerContainerSummaryDto>? _lastAppliedContainers;
    private string? _lastAppliedLanAddress;
    private CancellationTokenSource? _selectionStreamCts;
    private ContainerListItem? _selectedContainer;
    private DockerContainerInspectDto? _selectedInspect;
    private string? _streamedContainerId;
    private long? _logsClearedSinceUnixSeconds;
    private string _searchText = string.Empty;
    private int _selectedSubTabIndex;
    private bool _autoScrollLogs = true;
    private bool _isLoadingList;
    private bool _isBusyAction;
    private bool _isConfirmingRemove;
    private string? _statusMessage;
    private string _statsCpuText = "0.0%";
    private string _statsMemoryText = "0 MB / 0 MB (0.0%)";
    private string _statsNetworkRxText = "0 B";
    private string _statsNetworkTxText = "0 B";
    private bool _hasStatsSample;
    private bool _disposed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ContainersViewModel(
        TrayFlyoutViewModel trayVm,
        Func<ConfigLoadResult> getConfig,
        Func<ConfigLoadResult, IDockerApiClient> dockerClientFactory,
        IDeElevatedProcessLauncher deElevatedLauncher,
        IEslingaLogger logger,
        Action<Action>? uiPost = null)
    {
        _trayVm = trayVm ?? throw new ArgumentNullException(nameof(trayVm));
        _getConfig = getConfig ?? throw new ArgumentNullException(nameof(getConfig));
        _dockerClientFactory = dockerClientFactory ?? throw new ArgumentNullException(nameof(dockerClientFactory));
        _deElevatedLauncher = deElevatedLauncher ?? throw new ArgumentNullException(nameof(deElevatedLauncher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _uiPost = uiPost ?? (action => action());

        L.PropertyChanged += (_, _) => _uiPost(OnLocalizationChanged);
        _stateSubscription = _trayVm.StateObservable.Subscribe(new DelegateObserver<EngineStateSnapshot>(OnStateSnapshot));
    }

    public LocalizationService L => _trayVm.L;
    public LogBufferAndFilter Logs { get; } = new();

    public ObservableCollection<ContainerListItem> RunningContainers { get; } = [];
    public ObservableCollection<ContainerListItem> StoppedContainers { get; } = [];
    public ObservableCollection<KeyValueRow> EnvItems { get; } = [];
    public ObservableCollection<KeyValueRow> ConfigItems { get; } = [];
    public ObservableCollection<KeyValueRow> LabelItems { get; } = [];
    public ObservableCollection<ContainerPortRow> SelectedPortItems { get; } = [];

    public bool HasSelectedContainer => _selectedContainer is not null;
    public bool NoSelectedContainer => _selectedContainer is null;
    public bool CanStartSelected => !_isBusyAction && _selectedContainer is { IsRunning: false };
    public bool CanStopSelected => !_isBusyAction && _selectedContainer is { IsRunning: true };
    public bool CanRestartSelected => !_isBusyAction && _selectedContainer is not null;
    public bool CanPauseSelected => !_isBusyAction && _selectedContainer is { IsRunning: true };
    public bool CanRemoveSelected => !_isBusyAction && _selectedContainer is not null;
    public bool CanOpenInBrowser => _selectedContainer?.HasSingleBrowserUrl == true;
    public bool CanOpenMultipleInBrowser => _selectedContainer?.HasMultipleBrowserUrls == true;
    public string PauseOrResumeLabel => _selectedContainer is { IsPaused: true } ? L.UnpauseButton : L.PauseButton;

    public bool IsSubTabLogs => _selectedSubTabIndex == 0;
    public bool IsSubTabPorts => _selectedSubTabIndex == 1;
    public bool IsSubTabStats => _selectedSubTabIndex == 2;
    public bool IsSubTabEnv => _selectedSubTabIndex == 3;
    public bool IsSubTabConfig => _selectedSubTabIndex == 4;
    public bool IsSubTabLabels => _selectedSubTabIndex == 5;

    public bool HasRunningContainers => RunningContainers.Count > 0;
    public bool HasStoppedContainers => StoppedContainers.Count > 0;
    public bool HasEnvItems => EnvItems.Count > 0;
    public bool HasConfigItems => ConfigItems.Count > 0;
    public bool HasLabelItems => LabelItems.Count > 0;
    public bool HasPortItems => SelectedPortItems.Count > 0;

    public ContainerListItem? SelectedContainer
    {
        get => _selectedContainer;
        set
        {
            if (Equals(_selectedContainer, value))
            {
                return;
            }

            _selectedContainer = value;
            IsConfirmingRemove = false;
            OnPropertyChanged();
            NotifySelectionDependentProperties();
            StartSelectedContainerStreams(value);
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            string normalized = value ?? string.Empty;
            if (string.Equals(_searchText, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _searchText = normalized;
            OnPropertyChanged();
            ApplyListFilter();
        }
    }

    public int SelectedSubTabIndex
    {
        get => _selectedSubTabIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, 5);
            if (_selectedSubTabIndex == clamped)
            {
                return;
            }

            _selectedSubTabIndex = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSubTabLogs));
            OnPropertyChanged(nameof(IsSubTabPorts));
            OnPropertyChanged(nameof(IsSubTabStats));
            OnPropertyChanged(nameof(IsSubTabEnv));
            OnPropertyChanged(nameof(IsSubTabConfig));
            OnPropertyChanged(nameof(IsSubTabLabels));
        }
    }

    public bool AutoScrollLogs
    {
        get => _autoScrollLogs;
        set
        {
            if (_autoScrollLogs == value) return;
            _autoScrollLogs = value;
            OnPropertyChanged();
        }
    }

    public bool IsLoadingList
    {
        get => _isLoadingList;
        private set
        {
            if (_isLoadingList == value) return;
            _isLoadingList = value;
            OnPropertyChanged();
        }
    }

    public bool IsBusyAction
    {
        get => _isBusyAction;
        private set
        {
            if (_isBusyAction == value) return;
            _isBusyAction = value;
            OnPropertyChanged();
            NotifyActionStates();
        }
    }

    public bool IsConfirmingRemove
    {
        get => _isConfirmingRemove;
        private set
        {
            if (_isConfirmingRemove == value) return;
            _isConfirmingRemove = value;
            OnPropertyChanged();
        }
    }

    public string? StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (_statusMessage == value) return;
            _statusMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasStatusMessage));
        }
    }

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(_statusMessage);

    public string StatsCpuText
    {
        get => _statsCpuText;
        private set { if (_statsCpuText != value) { _statsCpuText = value; OnPropertyChanged(); } }
    }

    public string StatsMemoryText
    {
        get => _statsMemoryText;
        private set { if (_statsMemoryText != value) { _statsMemoryText = value; OnPropertyChanged(); } }
    }

    public string StatsNetworkRxText
    {
        get => _statsNetworkRxText;
        private set { if (_statsNetworkRxText != value) { _statsNetworkRxText = value; OnPropertyChanged(); } }
    }

    public string StatsNetworkTxText
    {
        get => _statsNetworkTxText;
        private set { if (_statsNetworkTxText != value) { _statsNetworkTxText = value; OnPropertyChanged(); } }
    }

    public bool HasStatsSample
    {
        get => _hasStatsSample;
        private set { if (_hasStatsSample != value) { _hasStatsSample = value; OnPropertyChanged(); } }
    }

    public async Task RefreshContainersAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        _uiPost(() => IsLoadingList = true);
        try
        {
            using IDockerApiClient client = _dockerClientFactory(_getConfig());
            IReadOnlyList<DockerContainerSummaryDto> items = await client
                .ListContainersAsync(all: true, cancellationToken)
                .ConfigureAwait(false);

            bool needsFullState = _trayVm.EngineState == TrayEngineState.Stopped ||
                                  string.IsNullOrWhiteSpace(_trayVm.StateStore.Current.DockerVersion);

            _trayVm.StateStore.PublishContainers(items);

            if (needsFullState)
            {
                _ = _trayVm.RefreshStateAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Debug(LogChannel.App, "containers", $"Container list refresh failed: {ex.Message}");
            _trayVm.ReportEngineUnavailable();
        }
        finally
        {
            _uiPost(() => IsLoadingList = false);
        }
    }

    public Task StartSelectedAsync(CancellationToken cancellationToken = default)
        => ExecuteContainerActionAsync(static (c, id, ct) => c.StartContainerAsync(id, ct), cancellationToken, reattachStreams: true);

    public Task StopSelectedAsync(CancellationToken cancellationToken = default)
        => ExecuteContainerActionAsync(static (c, id, ct) => c.StopContainerAsync(id, cancellationToken: ct), cancellationToken);

    public Task RestartSelectedAsync(CancellationToken cancellationToken = default)
        => ExecuteContainerActionAsync(static (c, id, ct) => c.RestartContainerAsync(id, cancellationToken: ct), cancellationToken, reattachStreams: true);

    public Task TogglePauseSelectedAsync(CancellationToken cancellationToken = default)
    {
        if (_selectedContainer is null)
        {
            return Task.CompletedTask;
        }

        bool paused = _selectedContainer.IsPaused;
        return ExecuteContainerActionAsync(
            (c, id, ct) => paused ? c.UnpauseContainerAsync(id, ct) : c.PauseContainerAsync(id, ct),
            cancellationToken);
    }

    public void RequestRemoveSelected()
    {
        if (_selectedContainer is not null && !IsBusyAction)
        {
            IsConfirmingRemove = true;
        }
    }

    public void CancelRemoveSelected() => IsConfirmingRemove = false;

    public async Task ConfirmRemoveSelectedAsync(CancellationToken cancellationToken = default)
    {
        IsConfirmingRemove = false;
        await ExecuteContainerActionAsync(
            static (c, id, ct) => c.RemoveContainerAsync(id, force: true, removeVolumes: false, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public void OpenSelectedInBrowser()
    {
        if (_selectedContainer?.BrowserUrl is { Length: > 0 } url)
        {
            OpenUrlSafely(url);
        }
    }

    public void OpenUrl(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            OpenUrlSafely(url);
        }
    }

    public void OpenPortInBrowser(ContainerPortRow? row)
    {
        if (row?.BrowserUrl is { Length: > 0 } url)
        {
            OpenUrlSafely(url);
        }
    }

    public void CopyPortAddress(ContainerPortRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.LanAddress))
        {
            return;
        }

        _trayVm.CopyText(row.LanAddress);
        StatusMessage = L.StatusCopied(row.LanAddress);
    }

    public void CopyVisibleLogs()
    {
        string text = Logs.ExportFilteredText();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _trayVm.CopyText(text);
        StatusMessage = L.StatusCopied($"{Logs.FilteredCount} lines");
    }

    public void ClearVisibleLogs()
    {
        _logsClearedSinceUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Logs.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stateSubscription.Dispose();
        CancelActiveSelectionStreams();
    }

    private void OnStateSnapshot(EngineStateSnapshot snapshot)
    {
        _uiPost(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (snapshot.EngineState == TrayEngineState.Stopped)
            {
                _lastAppliedContainers = null;
                _lastAppliedLanAddress = null;
                if (_allContainers.Count > 0 || !string.Equals(StatusMessage, L.EngineUnavailableHint, StringComparison.Ordinal))
                {
                    _allContainers.Clear();
                    ApplyListFilter();
                    StatusMessage = L.EngineUnavailableHint;
                }

                return;
            }

            if (snapshot.UpdatedAtUtc == default ||
                snapshot.EngineState is not (TrayEngineState.Running or TrayEngineState.Warning))
            {
                return;
            }

            bool containersSame = ReferenceEquals(_lastAppliedContainers, snapshot.Containers);
            bool lanSame = string.Equals(_lastAppliedLanAddress, snapshot.LanAddress, StringComparison.Ordinal);
            if (containersSame && lanSame)
            {
                return;
            }

            _lastAppliedContainers = snapshot.Containers;
            _lastAppliedLanAddress = snapshot.LanAddress;
            _allContainers.Clear();
            _allContainers.AddRange(snapshot.Containers);
            StatusMessage = null;
            ApplyListFilter();

            if (!lanSame && _selectedInspect is not null)
            {
                lock (_detailSyncGate)
                {
                    if (_selectedInspect is not null)
                    {
                        PopulateInspectDetails(_selectedInspect);
                    }
                }
            }
        });
    }

    private async Task ExecuteContainerActionAsync(
        Func<IDockerApiClient, string, CancellationToken, Task> action,
        CancellationToken cancellationToken,
        bool reattachStreams = false)
    {
        ContainerListItem? target = _selectedContainer;
        if (target is null || _disposed)
        {
            return;
        }

        _uiPost(() =>
        {
            IsBusyAction = true;
            StatusMessage = null;
        });

        try
        {
            using IDockerApiClient client = _dockerClientFactory(_getConfig());
            await action(client, target.Id, cancellationToken).ConfigureAwait(false);
            await _trayVm.RefreshStateAsync(cancellationToken).ConfigureAwait(false);
            if (reattachStreams)
            {
                _uiPost(() =>
                {
                    if (!_disposed && string.Equals(_selectedContainer?.Id, target.Id, StringComparison.Ordinal))
                    {
                        StartSelectedContainerStreams(_selectedContainer);
                    }
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Warning(LogChannel.App, "containers", ex.Message);
            _uiPost(() => StatusMessage = L.StatusOperationFailed(ex.Message));
        }
        finally
        {
            _uiPost(() => IsBusyAction = false);
        }
    }

    private void ApplyListFilter()
    {
        string? previousSelectedId = _selectedContainer?.Id;
        bool previousWasRunning = _selectedContainer?.IsRunning == true;
        string filter = _searchText.Trim();
        string? lanAddress = _trayVm.LanAddress;

        List<ContainerListItem> running = [];
        List<ContainerListItem> stopped = [];

        foreach (DockerContainerSummaryDto dto in _allContainers)
        {
            string name = dto.DisplayName;
            string image = dto.Image ?? string.Empty;
            if (!string.IsNullOrEmpty(filter) &&
                !name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !image.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            List<(DockerPortDto Port, string Protocol, ResolvedPortEndpoint Endpoint)> publishedPorts = [];
            HashSet<(int PublicPort, string Protocol, PortBindScope Scope, string HostPort)> seenPublished = [];

            foreach (DockerPortDto p in (dto.Ports ?? []).OrderBy(static p => p.PublicPort ?? 0))
            {
                if (p.PublicPort is not (>= 1 and <= 65535))
                {
                    continue;
                }

                string proto = string.IsNullOrWhiteSpace(p.Type) ? "tcp" : p.Type.Trim().ToLowerInvariant();
                ResolvedPortEndpoint endpoint = PortEndpointClassifier.ResolveEndpoint(p.Ip, p.PublicPort.Value, lanAddress);
                if (seenPublished.Add((p.PublicPort.Value, proto, endpoint.Scope, endpoint.HostPort)))
                {
                    publishedPorts.Add((p, proto, endpoint));
                }
            }

            publishedPorts.Sort(static (a, b) =>
            {
                int cmp = a.Port.PublicPort!.Value.CompareTo(b.Port.PublicPort!.Value);
                if (cmp != 0) return cmp;
                cmp = string.Compare(a.Protocol, b.Protocol, StringComparison.Ordinal);
                return cmp != 0 ? cmp : a.Endpoint.Scope.CompareTo(b.Endpoint.Scope);
            });

            string portsSummary = string.Join(" · ", publishedPorts
                .DistinctBy(static x => (x.Port.PublicPort, x.Protocol))
                .Select(static x => $"{x.Port.PublicPort}/{x.Protocol}"));

            List<BrowserPortTarget> browserTargets = [];
            if (dto.IsRunning)
            {
                HashSet<string> seenTargetUrls = new(StringComparer.OrdinalIgnoreCase);
                foreach ((DockerPortDto portDto, string proto, ResolvedPortEndpoint endpoint) in publishedPorts)
                {
                    int publicPort = portDto.PublicPort!.Value;
                    if (!PortEndpointClassifier.IsHttpBrowserCandidate(portDto.PrivatePort, publicPort, proto))
                    {
                        continue;
                    }

                    string url = $"http://{endpoint.HostPort}";
                    if (seenTargetUrls.Add(url))
                    {
                        bool isLocal = endpoint.Scope == PortBindScope.Local;
                        browserTargets.Add(new BrowserPortTarget(
                            publicPort,
                            url,
                            L.FormatOpenScopedPortItem(publicPort, isLocal),
                            IsLocal: isLocal));
                    }
                }
            }

            string? browserUrl = browserTargets.Count > 0 ? browserTargets[0].Url : null;

            bool isPaused = string.Equals(dto.State, "paused", StringComparison.OrdinalIgnoreCase);
            ContainerListItem item = new(
                Id: dto.Id,
                Name: name,
                Image: image,
                State: dto.State ?? string.Empty,
                StatusText: dto.Status ?? dto.State ?? string.Empty,
                IsRunning: dto.IsRunning,
                IsPaused: isPaused,
                BrowserUrl: browserUrl,
                PortsSummary: portsSummary,
                BrowserTargets: browserTargets);

            if (dto.IsRunning || isPaused)
            {
                running.Add(item);
            }
            else
            {
                stopped.Add(item);
            }
        }

        running.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        stopped.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        RunningContainers.Clear();
        foreach (ContainerListItem r in running) RunningContainers.Add(r);

        StoppedContainers.Clear();
        foreach (ContainerListItem s in stopped) StoppedContainers.Add(s);

        OnPropertyChanged(nameof(HasRunningContainers));
        OnPropertyChanged(nameof(HasStoppedContainers));

        ContainerListItem? preserved = previousSelectedId is not null
            ? running.FirstOrDefault(c => c.Id == previousSelectedId)
              ?? stopped.FirstOrDefault(c => c.Id == previousSelectedId)
            : null;

        preserved ??= running.FirstOrDefault() ?? stopped.FirstOrDefault();

        if (preserved is not null && preserved.Id == _selectedContainer?.Id)
        {
            bool runningChanged = preserved.IsRunning != previousWasRunning;
            _selectedContainer = preserved;
            OnPropertyChanged(nameof(SelectedContainer));
            NotifySelectionDependentProperties();
            if (runningChanged)
            {
                StartSelectedContainerStreams(preserved);
            }
        }
        else if (!Equals(_selectedContainer, preserved))
        {
            SelectedContainer = preserved;
        }
    }

    private void StartSelectedContainerStreams(ContainerListItem? item)
    {
        CancelActiveSelectionStreams();

        if (!string.Equals(_streamedContainerId, item?.Id, StringComparison.Ordinal))
        {
            _streamedContainerId = item?.Id;
            _logsClearedSinceUnixSeconds = null;
        }

        _uiPost(() =>
        {
            lock (_detailSyncGate)
            {
                _selectedInspect = null;
                Logs.Clear();
                EnvItems.Clear();
                ConfigItems.Clear();
                LabelItems.Clear();
                SelectedPortItems.Clear();
                HasStatsSample = false;
                StatsCpuText = "0.0%";
                StatsMemoryText = "0 MB / 0 MB (0.0%)";
                StatsNetworkRxText = "0 B";
                StatsNetworkTxText = "0 B";
                NotifyDetailCollectionFlags();
            }
        });

        if (item is null || _disposed)
        {
            return;
        }

        CancellationTokenSource cts = new();
        _selectionStreamCts = cts;
        CancellationToken ct = cts.Token;
        string containerId = item.Id;
        bool isRunning = item.IsRunning;
        long? sinceUnixSeconds = _logsClearedSinceUnixSeconds;

        _ = Task.Run(async () =>
        {
            bool? isTty = null;
            try
            {
                using IDockerApiClient inspectClient = _dockerClientFactory(_getConfig());
                DockerContainerInspectDto inspect = await inspectClient
                    .InspectContainerAsync(containerId, ct)
                    .ConfigureAwait(false);
                isTty = inspect.Config?.Tty;

                _uiPost(() =>
                {
                    lock (_detailSyncGate)
                    {
                        if (!ct.IsCancellationRequested &&
                            string.Equals(_selectedContainer?.Id, containerId, StringComparison.Ordinal))
                        {
                            _selectedInspect = inspect;
                            PopulateInspectDetails(inspect);
                        }
                    }
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.Debug(LogChannel.App, "containers", $"Container inspect failed: {ex.Message}");
            }

            Task logsTask = StreamLogsLoopAsync(containerId, isRunning, isTty, sinceUnixSeconds, ct);
            Task statsTask = isRunning ? StreamStatsLoopAsync(containerId, ct) : Task.CompletedTask;
            await Task.WhenAll(logsTask, statsTask).ConfigureAwait(false);
        }, ct);
    }

    private async Task StreamLogsLoopAsync(string containerId, bool follow, bool? isTty, long? sinceUnixSeconds, CancellationToken ct)
    {
        try
        {
            using IDockerApiClient client = _dockerClientFactory(_getConfig());
            DockerLogOptions options = new(Follow: follow, Stdout: true, Stderr: true, Timestamps: true, Tail: 500, SinceUnixSeconds: sinceUnixSeconds);

            Channel<DockerLogEntry> channel = Channel.CreateUnbounded<DockerLogEntry>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true
            });

            Task producerTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (DockerLogEntry entry in client.StreamContainerLogsAsync(containerId, options, isTty, ct).ConfigureAwait(false))
                    {
                        if (ct.IsCancellationRequested)
                        {
                            break;
                        }

                        channel.Writer.TryWrite(entry);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.Debug(LogChannel.App, "containers", $"Log stream ended: {ex.Message}");
                }
                finally
                {
                    channel.Writer.TryComplete();
                }
            }, ct);

            while (await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                if (!channel.Reader.Completion.IsCompleted)
                {
                    await Task.WhenAny(Task.Delay(20, ct), channel.Reader.Completion).ConfigureAwait(false);
                }

                if (ct.IsCancellationRequested)
                {
                    break;
                }

                List<DockerLogEntry> batch = [];
                while (batch.Count < 250 && channel.Reader.TryRead(out DockerLogEntry? entry))
                {
                    batch.Add(entry);
                }

                if (batch.Count > 0)
                {
                    _uiPost(() =>
                    {
                        if (!ct.IsCancellationRequested)
                        {
                            Logs.AppendRange(batch);
                        }
                    });
                }
            }

            await producerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Debug(LogChannel.App, "containers", $"Log stream ended: {ex.Message}");
        }
    }

    private async Task StreamStatsLoopAsync(string containerId, CancellationToken ct)
    {
        try
        {
            using IDockerApiClient client = _dockerClientFactory(_getConfig());
            await foreach (DockerContainerStatsSample sample in client.StreamContainerStatsAsync(containerId, stream: true, ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                _uiPost(() =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    HasStatsSample = true;
                    StatsCpuText = string.Create(CultureInfo.InvariantCulture, $"{sample.CpuPercent:F1}%");
                    StatsMemoryText = $"{FormatBytes(sample.MemoryUsageBytes)} / {FormatBytes(sample.MemoryLimitBytes)} ({sample.MemoryPercent.ToString("F1", CultureInfo.InvariantCulture)}%)";
                    StatsNetworkRxText = FormatBytes(sample.NetworkRxBytes);
                    StatsNetworkTxText = FormatBytes(sample.NetworkTxBytes);
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Debug(LogChannel.App, "containers", $"Stats stream ended: {ex.Message}");
        }
    }

    private void PopulateInspectDetails(DockerContainerInspectDto inspect)
    {
        EnvItems.Clear();
        if (inspect.Config?.Env is { } envList)
        {
            int idx = 0;
            foreach (string entry in envList.OrderBy(static e => e, StringComparer.OrdinalIgnoreCase))
            {
                int eq = entry.IndexOf('=');
                string key = eq >= 0 ? entry[..eq] : entry;
                string val = eq >= 0 ? entry[(eq + 1)..] : string.Empty;
                EnvItems.Add(new KeyValueRow(key, val, (idx++ & 1) == 1));
            }
        }

        ConfigItems.Clear();
        List<(string Key, string Value)> cfgRows =
        [
            ("ID", inspect.Id.Length > 12 ? inspect.Id[..12] : inspect.Id),
            ("Image", inspect.Config?.Image ?? inspect.Image ?? string.Empty),
            ("Platform", inspect.Platform ?? string.Empty),
            ("Hostname", inspect.Config?.Hostname ?? string.Empty),
            ("WorkingDir", inspect.Config?.WorkingDir ?? "/"),
            ("Entrypoint", inspect.Config?.Entrypoint is not null ? string.Join(" ", inspect.Config.Entrypoint) : string.Empty),
            ("Cmd", inspect.Config?.Cmd is not null ? string.Join(" ", inspect.Config.Cmd) : string.Empty),
            ("NetworkMode", inspect.HostConfig?.NetworkMode ?? string.Empty),
            ("RestartPolicy", inspect.HostConfig?.RestartPolicy?.Name ?? string.Empty),
            ("RestartCount", inspect.RestartCount.ToString(CultureInfo.InvariantCulture))
        ];

        int cfgIdx = 0;
        foreach ((string key, string val) in cfgRows)
        {
            if (!string.IsNullOrEmpty(val))
            {
                ConfigItems.Add(new KeyValueRow(key, val, (cfgIdx++ & 1) == 1));
            }
        }

        LabelItems.Clear();
        if (inspect.Config?.Labels is { } labels)
        {
            int lblIdx = 0;
            foreach (KeyValuePair<string, string> kvp in labels.OrderBy(static k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                LabelItems.Add(new KeyValueRow(kvp.Key, kvp.Value, (lblIdx++ & 1) == 1));
            }
        }

        SelectedPortItems.Clear();
        bool isRunning = inspect.State?.Running ?? (_selectedContainer?.IsRunning ?? true);
        IEnumerable<KeyValuePair<string, IReadOnlyList<DockerPortBindingDto>?>>? portSource = null;
        if (inspect.NetworkSettings?.Ports is { Count: > 0 } runtimePorts &&
            (runtimePorts.Values.Any(static v => v is { Count: > 0 }) ||
             inspect.HostConfig?.PortBindings is not { Count: > 0 }))
        {
            portSource = runtimePorts;
        }
        else if (inspect.HostConfig?.PortBindings is { Count: > 0 } configuredPorts)
        {
            portSource = configuredPorts.Select(static kvp =>
                new KeyValuePair<string, IReadOnlyList<DockerPortBindingDto>?>(kvp.Key, kvp.Value));
        }

        if (portSource is not null)
        {
            HashSet<(int PrivatePort, int PublicPort, string Protocol, PortBindScope Scope, string HostPort)> seenBindings = [];
            HashSet<(int PrivatePort, string Protocol)> seenInternal = [];
            foreach (KeyValuePair<string, IReadOnlyList<DockerPortBindingDto>?> kvp in portSource.OrderBy(static k => k.Key, StringComparer.Ordinal))
            {
                string[] parts = kvp.Key.Split('/');
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int privPort))
                {
                    continue;
                }

                string proto = parts.Length > 1 ? parts[1].ToLowerInvariant() : "tcp";
                string protoUpper = proto.ToUpperInvariant();

                if (kvp.Value is null || kvp.Value.Count == 0)
                {
                    if (seenInternal.Add((privPort, protoUpper)))
                    {
                        SelectedPortItems.Add(new ContainerPortRow(
                            privPort,
                            0,
                            protoUpper,
                            L.PortInternalOnlyHint,
                            HasBrowserUrl: false,
                            BrowserUrl: null,
                            L.OpenButton,
                            L.CopyButton,
                            IsLocalScope: false,
                            ScopeLabel: L.PortScopeInternal,
                            IsInternalOnly: true));
                    }

                    continue;
                }

                foreach (DockerPortBindingDto binding in kvp.Value)
                {
                    if (!int.TryParse(binding.HostPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pubPort) ||
                        pubPort is < 1 or > 65535)
                    {
                        continue;
                    }

                    ResolvedPortEndpoint endpoint = PortEndpointClassifier.ResolveEndpoint(binding.HostIp, pubPort, _trayVm.LanAddress);
                    if (!seenBindings.Add((privPort, pubPort, protoUpper, endpoint.Scope, endpoint.HostPort)))
                    {
                        continue;
                    }

                    bool isLocal = endpoint.Scope == PortBindScope.Local;
                    string scopeLabel = isLocal ? L.PortScopeLocal : L.PortScopeLan;
                    bool hasHttp = isRunning && PortEndpointClassifier.IsHttpBrowserCandidate(privPort, pubPort, proto);
                    SelectedPortItems.Add(new ContainerPortRow(
                        privPort,
                        pubPort,
                        protoUpper,
                        endpoint.HostPort,
                        hasHttp,
                        hasHttp ? $"http://{endpoint.HostPort}" : null,
                        L.OpenButton,
                        L.CopyButton,
                        isLocal,
                        scopeLabel));
                }
            }
        }

        NotifyDetailCollectionFlags();
    }

    private void CancelActiveSelectionStreams()
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref _selectionStreamCts, null);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
    }

    private void OpenUrlSafely(string url)
    {
        try
        {
            _deElevatedLauncher.LaunchUrl(url);
        }
        catch (Exception ex)
        {
            _logger.Warning(LogChannel.App, "containers", ex.Message);
            StatusMessage = L.StatusOperationFailed(ex.Message);
        }
    }

    private void OnLocalizationChanged()
    {
        OnPropertyChanged(nameof(L));
        OnPropertyChanged(nameof(PauseOrResumeLabel));

        if (_allContainers.Count > 0)
        {
            ApplyListFilter();
        }

        for (int i = 0; i < SelectedPortItems.Count; i++)
        {
            ContainerPortRow item = SelectedPortItems[i];
            string scopeLabel = item.IsInternalOnly
                ? L.PortScopeInternal
                : item.IsLocalScope ? L.PortScopeLocal : L.PortScopeLan;
            string lanAddress = item.IsInternalOnly ? L.PortInternalOnlyHint : item.LanAddress;
            if (item.OpenLabel != L.OpenButton ||
                item.CopyLabel != L.CopyButton ||
                item.ScopeLabel != scopeLabel ||
                item.LanAddress != lanAddress)
            {
                SelectedPortItems[i] = item with
                {
                    OpenLabel = L.OpenButton,
                    CopyLabel = L.CopyButton,
                    ScopeLabel = scopeLabel,
                    LanAddress = lanAddress
                };
            }
        }
    }

    private void NotifySelectionDependentProperties()
    {
        OnPropertyChanged(nameof(HasSelectedContainer));
        OnPropertyChanged(nameof(NoSelectedContainer));
        OnPropertyChanged(nameof(CanOpenInBrowser));
        OnPropertyChanged(nameof(CanOpenMultipleInBrowser));
        OnPropertyChanged(nameof(PauseOrResumeLabel));
        NotifyActionStates();
    }

    private void NotifyActionStates()
    {
        OnPropertyChanged(nameof(CanStartSelected));
        OnPropertyChanged(nameof(CanStopSelected));
        OnPropertyChanged(nameof(CanRestartSelected));
        OnPropertyChanged(nameof(CanPauseSelected));
        OnPropertyChanged(nameof(CanRemoveSelected));
    }

    private void NotifyDetailCollectionFlags()
    {
        OnPropertyChanged(nameof(HasEnvItems));
        OnPropertyChanged(nameof(HasConfigItems));
        OnPropertyChanged(nameof(HasLabelItems));
        OnPropertyChanged(nameof(HasPortItems));
    }

    private static string FormatBytes(ulong bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int unit = 0;
        while (val >= 1024.0 && unit < units.Length - 1)
        {
            val /= 1024.0;
            unit++;
        }

        return unit == 0
            ? $"{bytes} B"
            : string.Create(CultureInfo.InvariantCulture, $"{val:F1} {units[unit]}");
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
