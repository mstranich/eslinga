using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Eslinga.Gui.Localization;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Security;

namespace Eslinga.Gui.UI.Workbench;

public sealed record LanPortRowItem(
    string ContainerName,
    int PrivatePort,
    int PublicPort,
    string ProtocolText,
    string ListenAddress,
    string FirewallRuleName,
    string StatusText,
    string StatusColor,
    string? BrowserUrl,
    string CopyAddress,
    string OpenLabel,
    string CopyLabel)
{
    private static readonly IBrush ActiveBrush = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#EF4444"));

    public bool HasBrowserUrl => !string.IsNullOrWhiteSpace(BrowserUrl);
    public IBrush StatusBrush => StatusColor switch
    {
        "#22C55E" => ActiveBrush,
        "#F59E0B" => WarningBrush,
        _ => ErrorBrush
    };
}

/// <summary>
/// Live view of published TCP and UDP container ports forwarded to the Windows LAN interface.
/// </summary>
public sealed class LanPortsViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly TrayFlyoutViewModel _trayVm;
    private readonly Func<ConfigLoadResult> _getConfig;
    private readonly Func<ConfigLoadResult, IDockerApiClient> _dockerClientFactory;
    private readonly IDeElevatedProcessLauncher _deElevatedLauncher;
    private readonly IEslingaLogger _logger;
    private readonly Action<Action> _uiPost;
    private readonly IDisposable _stateSubscription;

    private ILanExposureCoordinator? _coordinator;
    private LanExposureSnapshot? _lastSnapshot;
    private string _listenAddressText = "-";
    private string _lastReconciledText = "-";
    private bool _isBusy;
    private string? _statusMessage;
    private bool _disposed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public LanPortsViewModel(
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

        AttachCoordinator(_trayVm.ActiveLanCoordinator);
        _trayVm.PropertyChanged += OnTrayVmPropertyChanged;
        L.PropertyChanged += OnLocalizationPropertyChanged;
        _stateSubscription = _trayVm.StateObservable.Subscribe(new DelegateObserver<EngineStateSnapshot>(OnEngineStateSnapshot));
    }

    public LocalizationService L => _trayVm.L;
    public ObservableCollection<LanPortRowItem> Rows { get; } = [];

    public bool HasRows => Rows.Count > 0;
    public bool NoRows => Rows.Count == 0;
    public bool ShowReadOnlyElevationHint => !_trayVm.ShowAdminBadge && !_trayVm.IsGanchoConnected;
    public bool CanManageRules => !_isBusy;

    public string ListenAddressText
    {
        get => _listenAddressText;
        private set { if (_listenAddressText != value) { _listenAddressText = value; OnPropertyChanged(); } }
    }

    public string LastReconciledText
    {
        get => _lastReconciledText;
        private set { if (_lastReconciledText != value) { _lastReconciledText = value; OnPropertyChanged(); } }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanManageRules));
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

    public void AttachCoordinator(ILanExposureCoordinator? coordinator)
    {
        if (_coordinator is not null)
        {
            _coordinator.SnapshotChanged -= OnCoordinatorSnapshotChanged;
        }

        _coordinator = coordinator;
        if (_coordinator is not null)
        {
            _coordinator.SnapshotChanged += OnCoordinatorSnapshotChanged;
            ApplySnapshot(_coordinator.CurrentSnapshot);
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        if (_coordinator is not null)
        {
            ApplySnapshot(_coordinator.CurrentSnapshot);
            if (_coordinator.CurrentSnapshot.Bindings.Count > 0 || _coordinator.CurrentSnapshot.LastReconciledAt.HasValue)
            {
                return;
            }
        }

        if (_trayVm.GanchoClient is { } gancho && await gancho.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                GanchoResponse resp = await gancho
                    .SendAsync(new GanchoRequest(GanchoCommands.LanSnapshot, ConfigPath: _getConfig().ConfigPath), TimeSpan.FromSeconds(5), cancellationToken)
                    .ConfigureAwait(false);
                if (resp.Ok && resp.LanSnapshot is not null)
                {
                    ApplySnapshot(resp.LanSnapshot.ToSnapshot());
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(LogChannel.Expose, "lan-view", $"Gancho snapshot fetch failed: {ex.Message}");
            }
        }

        // Read-only fallback so standard users or stopped coordinator still see published TCP/UDP ports.
        try
        {
            ConfigLoadResult cfg = _getConfig();
            using IDockerApiClient docker = _dockerClientFactory(cfg);
            IReadOnlyList<DockerContainerSummaryDto> containers = await docker
                .ListContainersAsync(all: true, cancellationToken)
                .ConfigureAwait(false);

            IReadOnlyList<DesiredLanPort> eligible = PublishedPortCalculator.ComputeEligiblePorts(containers);
            string hostIp = _trayVm.LanAddress ?? "127.0.0.1";
            string prefix = cfg.Config.LanExposure.RuleNamePrefix;
            bool hasActiveSync = _trayVm.ShowAdminBadge || _trayVm.IsGanchoConnected;

            _uiPost(() =>
            {
                ListenAddressText = hostIp;
                LastReconciledText = DateTimeOffset.Now.ToString("HH:mm:ss");
                Rows.Clear();

                foreach (DesiredLanPort port in eligible)
                {
                    string proto = port.Key.Protocol == LanProtocol.Udp ? "UDP" : "TCP";
                    string copyAddr = $"{hostIp}:{port.Key.Port}";
                    string? url = PortEndpointClassifier.IsHttpBrowserCandidate(port.PrivatePort, port.Key.Port, proto)
                        ? $"http://{copyAddr}"
                        : null;
                    string statusText = hasActiveSync ? L.LanStatusActive : L.LanStatusPendingElevation;
                    string statusColor = hasActiveSync ? "#22C55E" : "#F59E0B";

                    Rows.Add(new LanPortRowItem(
                        ContainerName: port.ContainerName,
                        PrivatePort: port.PrivatePort,
                        PublicPort: port.Key.Port,
                        ProtocolText: proto,
                        ListenAddress: hostIp,
                        FirewallRuleName: $"{prefix}: {port.ContainerName} ({port.Key.Port}/{proto})",
                        StatusText: statusText,
                        StatusColor: statusColor,
                        BrowserUrl: url,
                        CopyAddress: copyAddr,
                        OpenLabel: L.OpenButton,
                        CopyLabel: L.CopyButton));
                }

                NotifyRowFlags();
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Debug(LogChannel.Expose, "lan-view", $"Could not inspect published ports: {ex.Message}");
        }
    }

    public async Task ResyncAsync(CancellationToken cancellationToken = default)
    {
        if (_trayVm.GanchoClient is { } gancho)
        {
            _uiPost(() => { IsBusy = true; StatusMessage = null; });
            try
            {
                Security.GanchoEnsureResult ensure = await _trayVm.EnsureGanchoAsync(cancellationToken).ConfigureAwait(false);
                if (!ensure.IsReady)
                {
                    _uiPost(() => StatusMessage = ensure.ErrorMessage ?? L.StatusUacFailed);
                    return;
                }

                GanchoResponse resp = await gancho
                    .SendAsync(new GanchoRequest(GanchoCommands.LanResync, ConfigPath: _getConfig().ConfigPath), TimeSpan.FromSeconds(15), cancellationToken)
                    .ConfigureAwait(false);
                if (!resp.Ok)
                {
                    throw new InvalidOperationException(resp.Message ?? "LAN resync failed.");
                }

                if (resp.LanSnapshot is not null)
                {
                    ApplySnapshot(resp.LanSnapshot.ToSnapshot());
                }

                await _trayVm.RefreshStateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning(LogChannel.Expose, "lan-view", ex.Message);
                _uiPost(() => StatusMessage = L.StatusOperationFailed(ex.Message));
            }
            finally
            {
                _uiPost(() => IsBusy = false);
            }

            return;
        }

        if (!_trayVm.ShowAdminBadge)
        {
            _uiPost(() => StatusMessage = L.StatusUacFailed);
            return;
        }

        if (_coordinator is null)
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        _uiPost(() => { IsBusy = true; StatusMessage = null; });
        try
        {
            LanExposureSnapshot snapshot = await _coordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
            ApplySnapshot(snapshot);
        }
        catch (Exception ex)
        {
            _logger.Warning(LogChannel.Expose, "lan-view", ex.Message);
            _uiPost(() => StatusMessage = L.StatusOperationFailed(ex.Message));
        }
        finally
        {
            _uiPost(() => IsBusy = false);
        }
    }

    public async Task ClearRulesAsync(CancellationToken cancellationToken = default)
    {
        if (_trayVm.GanchoClient is { } gancho)
        {
            _uiPost(() => { IsBusy = true; StatusMessage = null; });
            try
            {
                Security.GanchoEnsureResult ensure = await _trayVm.EnsureGanchoAsync(cancellationToken).ConfigureAwait(false);
                if (!ensure.IsReady)
                {
                    _uiPost(() => StatusMessage = ensure.ErrorMessage ?? L.StatusUacFailed);
                    return;
                }

                GanchoResponse resp = await gancho
                    .SendAsync(new GanchoRequest(GanchoCommands.LanClear, ConfigPath: _getConfig().ConfigPath), TimeSpan.FromSeconds(15), cancellationToken)
                    .ConfigureAwait(false);
                if (!resp.Ok)
                {
                    throw new InvalidOperationException(resp.Message ?? "LAN clear failed.");
                }

                if (resp.LanSnapshot is not null)
                {
                    ApplySnapshot(resp.LanSnapshot.ToSnapshot());
                }

                await _trayVm.RefreshStateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning(LogChannel.Expose, "lan-view", ex.Message);
                _uiPost(() => StatusMessage = L.StatusOperationFailed(ex.Message));
            }
            finally
            {
                _uiPost(() => IsBusy = false);
            }

            return;
        }

        if (!_trayVm.ShowAdminBadge)
        {
            _uiPost(() => StatusMessage = L.StatusUacFailed);
            return;
        }

        if (_coordinator is null)
        {
            return;
        }

        _uiPost(() => { IsBusy = true; StatusMessage = null; });
        try
        {
            await _coordinator.ClearAsync(cancellationToken).ConfigureAwait(false);
            ApplySnapshot(_coordinator.CurrentSnapshot);
        }
        catch (Exception ex)
        {
            _logger.Warning(LogChannel.Expose, "lan-view", ex.Message);
            _uiPost(() => StatusMessage = L.StatusOperationFailed(ex.Message));
        }
        finally
        {
            _uiPost(() => IsBusy = false);
        }
    }

    public void OpenInBrowser(LanPortRowItem? row)
    {
        if (row?.BrowserUrl is { Length: > 0 } url)
        {
            try
            {
                _deElevatedLauncher.LaunchUrl(url);
            }
            catch (Exception ex)
            {
                _logger.Warning(LogChannel.Expose, "lan-view", ex.Message);
                StatusMessage = L.StatusOperationFailed(ex.Message);
            }
        }
    }

    public void CopyAddress(LanPortRowItem? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.CopyAddress))
        {
            return;
        }

        _trayVm.CopyText(row.CopyAddress);
        StatusMessage = L.StatusCopied(row.CopyAddress);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _trayVm.PropertyChanged -= OnTrayVmPropertyChanged;
        L.PropertyChanged -= OnLocalizationPropertyChanged;
        _stateSubscription.Dispose();
        if (_coordinator is not null)
        {
            _coordinator.SnapshotChanged -= OnCoordinatorSnapshotChanged;
            _coordinator = null;
        }
    }

    private void OnTrayVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(TrayFlyoutViewModel.IsGanchoConnected) or nameof(TrayFlyoutViewModel.ShowAdminBadge))
        {
            _uiPost(() => OnPropertyChanged(nameof(ShowReadOnlyElevationHint)));
        }
    }

    private void OnLocalizationPropertyChanged(object? sender, PropertyChangedEventArgs e)
        => _uiPost(OnLocalizationChanged);

    private void OnEngineStateSnapshot(EngineStateSnapshot snapshot)
    {
        if (!_disposed && _coordinator is null && snapshot.LanSnapshot is not null)
        {
            ApplySnapshot(snapshot.LanSnapshot);
        }
    }

    private void OnCoordinatorSnapshotChanged(LanExposureSnapshot snapshot) => ApplySnapshot(snapshot);

    private void ApplySnapshot(LanExposureSnapshot snapshot)
    {
        _lastSnapshot = snapshot;
        _uiPost(() =>
        {
            ListenAddressText = string.IsNullOrWhiteSpace(snapshot.ListenAddress) ? "-" : snapshot.ListenAddress;
            LastReconciledText = snapshot.LastReconciledAt.HasValue
                ? snapshot.LastReconciledAt.Value.ToLocalTime().ToString("HH:mm:ss")
                : "-";

            Rows.Clear();
            foreach (LanPortBindingState b in snapshot.Bindings)
            {
                string proto = b.Key.Protocol == LanProtocol.Udp ? "UDP" : "TCP";
                string copyAddr = $"{b.ListenAddress}:{b.Key.Port}";
                string? browserUrl = b.Key.Protocol == LanProtocol.Tcp &&
                                     b.Status == LanPortBindingStatus.Active &&
                                     PortEndpointClassifier.IsHttpBrowserCandidate(b.PrivatePort, b.Key.Port, "tcp")
                    ? $"http://{copyAddr}"
                    : null;

                (string statusText, string statusColor) = b.Status switch
                {
                    LanPortBindingStatus.Active => (L.LanStatusActive, "#22C55E"),
                    LanPortBindingStatus.Conflict => (L.LanStatusConflict, "#F59E0B"),
                    _ => (string.IsNullOrWhiteSpace(b.ErrorMessage) ? L.LanStatusError : $"{L.LanStatusError}: {b.ErrorMessage}", "#EF4444")
                };

                Rows.Add(new LanPortRowItem(
                    ContainerName: b.ContainerName,
                    PrivatePort: b.PrivatePort,
                    PublicPort: b.Key.Port,
                    ProtocolText: proto,
                    ListenAddress: b.ListenAddress,
                    FirewallRuleName: b.FirewallRuleName,
                    StatusText: statusText,
                    StatusColor: statusColor,
                    BrowserUrl: browserUrl,
                    CopyAddress: copyAddr,
                    OpenLabel: L.OpenButton,
                    CopyLabel: L.CopyButton));
            }

            NotifyRowFlags();
        });
    }

    private void OnLocalizationChanged()
    {
        OnPropertyChanged(nameof(L));
        if (_lastSnapshot is not null)
        {
            ApplySnapshot(_lastSnapshot);
        }
        else
        {
            for (int i = 0; i < Rows.Count; i++)
            {
                LanPortRowItem item = Rows[i];
                Rows[i] = item with { OpenLabel = L.OpenButton, CopyLabel = L.CopyButton };
            }
        }
    }

    private void NotifyRowFlags()
    {
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(NoRows));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
