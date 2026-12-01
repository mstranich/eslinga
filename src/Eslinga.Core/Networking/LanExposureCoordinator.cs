using System.Net;
using System.Net.Sockets;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Networking;

public interface ILanExposureCoordinator : IAsyncDisposable
{
    LanExposureSnapshot CurrentSnapshot { get; }
    event Action<LanExposureSnapshot>? SnapshotChanged;

    Task StartAsync(CancellationToken cancellationToken = default);
    Task<LanExposureSnapshot> ReconcileOnceAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ClearAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}

public sealed class DefaultPortForwarderFactory : IPortForwarderFactory
{
    private readonly IEslingaLogger? _logger;

    public DefaultPortForwarderFactory(IEslingaLogger? logger = null)
    {
        _logger = logger;
    }

    public IPortForwarder Create(
        IPAddress listenAddress,
        int listenPort,
        LanProtocol protocol,
        IPAddress targetAddress,
        int targetPort)
    {
        return protocol switch
        {
            LanProtocol.Tcp => new TcpPortForwarder(listenAddress, listenPort, targetAddress, targetPort, _logger),
            LanProtocol.Udp => new UdpPortForwarder(listenAddress, listenPort, targetAddress, targetPort, _logger),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "Unsupported LAN protocol.")
        };
    }
}

/// <summary>
/// Coordinates native TCP and UDP port forwarders and Windows Firewall rules in real time
/// in response to Docker container lifecycle events and host IPv4 address changes.
/// </summary>
public sealed class LanExposureCoordinator : ILanExposureCoordinator
{
    private static readonly string[] WatchedContainerActions = ["start", "die", "stop", "destroy"];

    private readonly LanExposureConfig _config;
    private readonly IDockerApiClient _dockerClient;
    private readonly IFirewallManager _firewallManager;
    private readonly IHostNetworkMonitor _networkMonitor;
    private readonly ILegacyLanCleanup _legacyCleanup;
    private readonly IPortForwarderFactory _forwarderFactory;
    private readonly IEslingaLogger? _logger;
    private readonly TimeSpan? _eventReconnectInitialBackoff;
    private readonly TimeSpan? _eventReconnectMaxBackoff;
    private readonly Func<CancellationToken, Task<IPAddress?>>? _udpTargetAddressResolver;
    private readonly SemaphoreSlim _reconcileLock = new(1, 1);
    private readonly Dictionary<LanPortKey, IPortForwarder> _activeForwarders = [];
    private readonly Dictionary<LanPortKey, IPortForwarder> _activeLoopbackUdpForwarders = [];
    private readonly Lock _stateGate = new();

    private CancellationTokenSource? _runCts;
    private DockerEventStream? _eventStream;
    private Task? _eventLoopTask;
    private LanExposureSnapshot _snapshot;
    private bool _running;
    private bool _disposed;

    public LanExposureCoordinator(
        LanExposureConfig config,
        IDockerApiClient dockerClient,
        IFirewallManager firewallManager,
        IHostNetworkMonitor networkMonitor,
        ILegacyLanCleanup legacyCleanup,
        IPortForwarderFactory? forwarderFactory = null,
        IEslingaLogger? logger = null,
        TimeSpan? eventReconnectInitialBackoff = null,
        TimeSpan? eventReconnectMaxBackoff = null,
        Func<CancellationToken, Task<IPAddress?>>? udpTargetAddressResolver = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _dockerClient = dockerClient ?? throw new ArgumentNullException(nameof(dockerClient));
        _firewallManager = firewallManager ?? throw new ArgumentNullException(nameof(firewallManager));
        _networkMonitor = networkMonitor ?? throw new ArgumentNullException(nameof(networkMonitor));
        _legacyCleanup = legacyCleanup ?? throw new ArgumentNullException(nameof(legacyCleanup));
        _forwarderFactory = forwarderFactory ?? new DefaultPortForwarderFactory(logger);
        _logger = logger;
        _eventReconnectInitialBackoff = eventReconnectInitialBackoff;
        _eventReconnectMaxBackoff = eventReconnectMaxBackoff;
        _udpTargetAddressResolver = udpTargetAddressResolver;
        _snapshot = new LanExposureSnapshot(
            IsRunning: false,
            IsEnabled: config.Enabled,
            ListenAddress: null,
            LastReconciledAt: null,
            Bindings: []);
    }

    public LanExposureSnapshot CurrentSnapshot
    {
        get
        {
            lock (_stateGate)
            {
                return _snapshot;
            }
        }
    }

    public event Action<LanExposureSnapshot>? SnapshotChanged;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_stateGate)
        {
            if (_running)
            {
                return;
            }

            _running = true;
        }

        try
        {
            await _legacyCleanup.CleanupAsync(_config, includeAlternateKnownPrefixes: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_stateGate)
            {
                _running = false;
            }

            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warning(LogChannel.Expose, "startup-cleanup", $"Non-fatal legacy cleanup error: {ex.Message}");
        }

        if (!_config.Enabled)
        {
            PublishSnapshot(new LanExposureSnapshot(
                IsRunning: false,
                IsEnabled: false,
                ListenAddress: null,
                LastReconciledAt: DateTimeOffset.UtcNow,
                Bindings: []));

            lock (_stateGate)
            {
                _running = false;
            }

            return;
        }

        CancellationTokenSource runCts = new();
        DockerEventStream eventStream = new(
            _dockerClient,
            _logger,
            _eventReconnectInitialBackoff,
            _eventReconnectMaxBackoff);

        lock (_stateGate)
        {
            if (_disposed)
            {
                runCts.Dispose();
                _running = false;
                throw new ObjectDisposedException(nameof(LanExposureCoordinator));
            }

            _runCts = runCts;
            _eventStream = eventStream;
        }

        _networkMonitor.Start();
        _networkMonitor.AddressChanged += OnHostAddressChanged;
        eventStream.ConnectionStateChanged += OnDockerConnectionStateChanged;

        try
        {
            await ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warning(LogChannel.Expose, "reconcile", $"Initial LAN exposure reconciliation deferred: {ex.Message}");
        }

        lock (_stateGate)
        {
            if (_running && !_disposed)
            {
                _eventLoopTask = Task.Run(() => WatchEventsLoopAsync(eventStream, runCts.Token), CancellationToken.None);
            }
        }
    }

    public async Task<LanExposureSnapshot> ReconcileOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _reconcileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReconcileCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    public async Task<IReadOnlyList<string>> ClearAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _reconcileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopAllForwardersAsync().ConfigureAwait(false);
            IReadOnlyList<string> removed = await _legacyCleanup
                .CleanupAsync(_config, includeAlternateKnownPrefixes: true, cancellationToken)
                .ConfigureAwait(false);

            PublishSnapshot(new LanExposureSnapshot(
                IsRunning: IsCurrentlyRunning(),
                IsEnabled: _config.Enabled,
                ListenAddress: _networkMonitor.CurrentAddress?.ToString(),
                LastReconciledAt: DateTimeOffset.UtcNow,
                Bindings: []));

            return removed;
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? runCts;
        DockerEventStream? eventStream;
        Task? eventLoopTask;

        lock (_stateGate)
        {
            _running = false;
            runCts = _runCts;
            eventStream = _eventStream;
            eventLoopTask = _eventLoopTask;
            _runCts = null;
            _eventStream = null;
            _eventLoopTask = null;
        }

        _networkMonitor.AddressChanged -= OnHostAddressChanged;
        if (eventStream is not null)
        {
            eventStream.ConnectionStateChanged -= OnDockerConnectionStateChanged;
        }

        if (runCts is not null)
        {
            try
            {
                await runCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (eventLoopTask is not null)
        {
            try
            {
                await eventLoopTask.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        runCts?.Dispose();

        await _reconcileLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await TeardownActiveExposureCoreAsync(CancellationToken.None).ConfigureAwait(false);
            PublishSnapshot(new LanExposureSnapshot(
                IsRunning: false,
                IsEnabled: _config.Enabled,
                ListenAddress: _networkMonitor.CurrentAddress?.ToString(),
                LastReconciledAt: DateTimeOffset.UtcNow,
                Bindings: []));
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _networkMonitor.Dispose();
        _reconcileLock.Dispose();
    }

    private async Task<LanExposureSnapshot> ReconcileCoreAsync(CancellationToken cancellationToken)
    {
        if (!_config.Enabled)
        {
            await TeardownActiveExposureCoreAsync(cancellationToken).ConfigureAwait(false);
            LanExposureSnapshot disabledSnapshot = new(
                IsRunning: false,
                IsEnabled: false,
                ListenAddress: null,
                LastReconciledAt: DateTimeOffset.UtcNow,
                Bindings: []);
            PublishSnapshot(disabledSnapshot);
            return disabledSnapshot;
        }

        IPAddress? listenAddress = _networkMonitor.CurrentAddress ?? _networkMonitor.Refresh();
        if (listenAddress is null)
        {
            _logger?.Warning(LogChannel.Expose, "reconcile", "No active Windows LAN IPv4 address detected; suspending LAN exposure.");
            await TeardownActiveExposureCoreAsync(cancellationToken).ConfigureAwait(false);
            LanExposureSnapshot noIpSnapshot = new(
                IsRunning: IsCurrentlyRunning(),
                IsEnabled: true,
                ListenAddress: null,
                LastReconciledAt: DateTimeOffset.UtcNow,
                Bindings: []);
            PublishSnapshot(noIpSnapshot);
            return noIpSnapshot;
        }

        IReadOnlyList<DockerContainerSummaryDto> containers;
        try
        {
            containers = await _dockerClient.ListContainersAsync(all: false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or DockerApiException or OperationCanceledException)
        {
            _logger?.Warning(LogChannel.Expose, "reconcile", $"Docker Engine unavailable during LAN reconciliation ({ex.Message}); clearing active exposure.");
            await TeardownActiveExposureCoreAsync(CancellationToken.None).ConfigureAwait(false);
            LanExposureSnapshot unavailableSnapshot = new(
                IsRunning: IsCurrentlyRunning(),
                IsEnabled: true,
                ListenAddress: listenAddress.ToString(),
                LastReconciledAt: DateTimeOffset.UtcNow,
                Bindings: []);
            PublishSnapshot(unavailableSnapshot);
            return unavailableSnapshot;
        }

        IReadOnlyList<DesiredLanPort> desiredPorts = PublishedPortCalculator.ComputeEligiblePorts(containers);
        HashSet<LanPortKey> desiredKeys = [.. desiredPorts.Select(static p => p.Key)];

        IPAddress? resolvedUdpTarget = await ResolveUdpTargetAsync(desiredPorts, cancellationToken).ConfigureAwait(false);

        List<LanPortKey> staleForwarderKeys = [.. _activeForwarders.Keys.Where(k => !desiredKeys.Contains(k))];
        foreach (LanPortKey staleKey in staleForwarderKeys)
        {
            if (_activeForwarders.Remove(staleKey, out IPortForwarder? staleForwarder))
            {
                await StopAndDisposeForwarderAsync(staleForwarder).ConfigureAwait(false);
                await SafeRemoveRuleAsync(staleKey, cancellationToken).ConfigureAwait(false);
                _logger?.Info(LogChannel.Expose, "proxy", $"Stopped LAN forwarder for {staleKey} (no longer published).");
            }
        }

        List<LanPortKey> staleLoopbackUdpKeys = [.. _activeLoopbackUdpForwarders.Keys
            .Where(k => !desiredKeys.Contains(k) || resolvedUdpTarget is null || IPAddress.IsLoopback(resolvedUdpTarget))];
        foreach (LanPortKey staleKey in staleLoopbackUdpKeys)
        {
            if (_activeLoopbackUdpForwarders.Remove(staleKey, out IPortForwarder? staleLoopback))
            {
                await StopAndDisposeForwarderAsync(staleLoopback).ConfigureAwait(false);
            }
        }

        try
        {
            IReadOnlyList<ManagedFirewallRule> existingRules = await _firewallManager
                .GetManagedRulesAsync(_config.RuleNamePrefix, cancellationToken)
                .ConfigureAwait(false);

            foreach (ManagedFirewallRule rule in existingRules)
            {
                if (!desiredKeys.Contains(rule.Key))
                {
                    await SafeRemoveRuleAsync(rule.Key, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warning(LogChannel.Expose, "firewall", $"Could not enumerate existing managed firewall rules: {ex.Message}");
        }

        List<LanPortBindingState> bindings = new(desiredPorts.Count);
        foreach (DesiredLanPort desired in desiredPorts)
        {
            LanPortBindingState bindingState = await ReconcileSinglePortAsync(desired, listenAddress, resolvedUdpTarget, cancellationToken)
                .ConfigureAwait(false);
            bindings.Add(bindingState);

            if (desired.Key.Protocol == LanProtocol.Udp &&
                bindingState.Status == LanPortBindingStatus.Active &&
                resolvedUdpTarget is not null &&
                !IPAddress.IsLoopback(resolvedUdpTarget))
            {
                await EnsureLoopbackUdpForwarderAsync(desired.Key, resolvedUdpTarget, desired.ContainerName)
                    .ConfigureAwait(false);
            }
        }

        LanExposureSnapshot snapshot = new(
            IsRunning: IsCurrentlyRunning(),
            IsEnabled: true,
            ListenAddress: listenAddress.ToString(),
            LastReconciledAt: DateTimeOffset.UtcNow,
            Bindings: bindings);

        PublishSnapshot(snapshot);
        return snapshot;
    }

    private async Task<IPAddress?> ResolveUdpTargetAsync(
        IReadOnlyList<DesiredLanPort> desiredPorts,
        CancellationToken cancellationToken)
    {
        if (_udpTargetAddressResolver is null || !desiredPorts.Any(static p => p.Key.Protocol == LanProtocol.Udp))
        {
            return null;
        }

        try
        {
            IPAddress? resolved = await _udpTargetAddressResolver(cancellationToken).ConfigureAwait(false);
            if (resolved is { AddressFamily: AddressFamily.InterNetwork } && !IPAddress.IsLoopback(resolved))
            {
                return resolved;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warning(LogChannel.Expose, "proxy", $"Could not resolve WSL2 IPv4 target for UDP forwarding: {ex.Message}");
        }

        return null;
    }

    private async Task EnsureLoopbackUdpForwarderAsync(
        LanPortKey key,
        IPAddress targetAddress,
        string containerName)
    {
        if (_activeLoopbackUdpForwarders.TryGetValue(key, out IPortForwarder? existing))
        {
            if (existing.IsRunning && Equals(existing.TargetAddress, targetAddress))
            {
                return;
            }

            _activeLoopbackUdpForwarders.Remove(key);
            await StopAndDisposeForwarderAsync(existing).ConfigureAwait(false);
        }

        IPortForwarder loopbackForwarder = _forwarderFactory.Create(
            IPAddress.Loopback,
            key.Port,
            LanProtocol.Udp,
            targetAddress,
            key.Port);

        try
        {
            loopbackForwarder.Start();
            _activeLoopbackUdpForwarders[key] = loopbackForwarder;
            _logger?.Debug(LogChannel.Expose, "proxy", $"Local UDP relay 127.0.0.1:{key.Port} -> {targetAddress}:{key.Port} ({containerName}).");
        }
        catch (SocketException ex)
        {
            await StopAndDisposeForwarderAsync(loopbackForwarder).ConfigureAwait(false);
            _logger?.Debug(LogChannel.Expose, "proxy", $"Skipped local UDP relay 127.0.0.1:{key.Port} ({ex.SocketErrorCode}).");
        }
        catch (Exception ex)
        {
            await StopAndDisposeForwarderAsync(loopbackForwarder).ConfigureAwait(false);
            _logger?.Debug(LogChannel.Expose, "proxy", $"Skipped local UDP relay 127.0.0.1:{key.Port}: {ex.Message}");
        }
    }

    private async Task<LanPortBindingState> ReconcileSinglePortAsync(
        DesiredLanPort desired,
        IPAddress listenAddress,
        IPAddress? resolvedUdpTarget,
        CancellationToken cancellationToken)
    {
        LanPortKey key = desired.Key;
        string ruleName = _firewallManager.FormatRuleName(_config.RuleNamePrefix, key);
        string listenText = listenAddress.ToString();
        IPAddress targetAddress = key.Protocol == LanProtocol.Udp && resolvedUdpTarget is not null
            ? resolvedUdpTarget
            : IPAddress.Loopback;
        string targetText = targetAddress.ToString();

        if (_activeForwarders.TryGetValue(key, out IPortForwarder? existing))
        {
            if (existing.IsRunning &&
                Equals(existing.ListenAddress, listenAddress) &&
                Equals(existing.TargetAddress, targetAddress))
            {
                try
                {
                    await _firewallManager
                        .EnsureRuleAsync(_config.RuleNamePrefix, key, _config.FirewallProfile, cancellationToken)
                        .ConfigureAwait(false);

                    return new LanPortBindingState(
                        Key: key,
                        ContainerId: desired.ContainerId,
                        ContainerName: desired.ContainerName,
                        PrivatePort: desired.PrivatePort,
                        ListenAddress: listenText,
                        TargetAddress: targetText,
                        FirewallRuleName: ruleName,
                        Status: LanPortBindingStatus.Active);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _activeForwarders.Remove(key);
                    await StopAndDisposeForwarderAsync(existing).ConfigureAwait(false);
                    _logger?.Error(LogChannel.Expose, "firewall", $"Failed ensuring firewall rule for {key}: {ex.Message}");

                    return new LanPortBindingState(
                        Key: key,
                        ContainerId: desired.ContainerId,
                        ContainerName: desired.ContainerName,
                        PrivatePort: desired.PrivatePort,
                        ListenAddress: listenText,
                        TargetAddress: targetText,
                        FirewallRuleName: ruleName,
                        Status: LanPortBindingStatus.Error,
                        ErrorMessage: ex.Message);
                }
            }

            _activeForwarders.Remove(key);
            await StopAndDisposeForwarderAsync(existing).ConfigureAwait(false);
            _logger?.Info(LogChannel.Expose, "proxy", $"Re-binding {key} ({existing.ListenAddress} -> {existing.TargetAddress}) to ({listenText} -> {targetText}).");
        }

        IPortForwarder forwarder = _forwarderFactory.Create(
            listenAddress,
            key.Port,
            key.Protocol,
            targetAddress,
            key.Port);

        try
        {
            forwarder.Start();
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            await StopAndDisposeForwarderAsync(forwarder).ConfigureAwait(false);
            await SafeRemoveRuleAsync(key, cancellationToken).ConfigureAwait(false);
            string conflictMessage = $"Port {listenText}:{key} is already in use by another process.";
            _logger?.Warning(LogChannel.Expose, "proxy", conflictMessage);

            return new LanPortBindingState(
                Key: key,
                ContainerId: desired.ContainerId,
                ContainerName: desired.ContainerName,
                PrivatePort: desired.PrivatePort,
                ListenAddress: listenText,
                TargetAddress: targetText,
                FirewallRuleName: ruleName,
                Status: LanPortBindingStatus.Conflict,
                ErrorMessage: conflictMessage);
        }
        catch (Exception ex)
        {
            await StopAndDisposeForwarderAsync(forwarder).ConfigureAwait(false);
            await SafeRemoveRuleAsync(key, cancellationToken).ConfigureAwait(false);
            _logger?.Error(LogChannel.Expose, "proxy", $"Failed binding {listenText}:{key}: {ex.Message}");

            return new LanPortBindingState(
                Key: key,
                ContainerId: desired.ContainerId,
                ContainerName: desired.ContainerName,
                PrivatePort: desired.PrivatePort,
                ListenAddress: listenText,
                TargetAddress: targetText,
                FirewallRuleName: ruleName,
                Status: LanPortBindingStatus.Error,
                ErrorMessage: ex.Message);
        }

        try
        {
            await _firewallManager
                .EnsureRuleAsync(_config.RuleNamePrefix, key, _config.FirewallProfile, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await StopAndDisposeForwarderAsync(forwarder).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await StopAndDisposeForwarderAsync(forwarder).ConfigureAwait(false);
            _logger?.Error(LogChannel.Expose, "firewall", $"Failed creating firewall rule '{ruleName}': {ex.Message}");

            return new LanPortBindingState(
                Key: key,
                ContainerId: desired.ContainerId,
                ContainerName: desired.ContainerName,
                PrivatePort: desired.PrivatePort,
                ListenAddress: listenText,
                TargetAddress: targetText,
                FirewallRuleName: ruleName,
                Status: LanPortBindingStatus.Error,
                ErrorMessage: ex.Message);
        }

        _activeForwarders[key] = forwarder;
        _logger?.Info(LogChannel.Expose, "proxy", $"Forwarding {listenText}:{key} -> {targetText}:{key.Port} ({desired.ContainerName}).");

        return new LanPortBindingState(
            Key: key,
            ContainerId: desired.ContainerId,
            ContainerName: desired.ContainerName,
            PrivatePort: desired.PrivatePort,
            ListenAddress: listenText,
            TargetAddress: targetText,
            FirewallRuleName: ruleName,
            Status: LanPortBindingStatus.Active);
    }

    private async Task WatchEventsLoopAsync(DockerEventStream eventStream, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (DockerEventDto evt in eventStream.WatchAsync(WatchedContainerActions, cancellationToken).ConfigureAwait(false))
            {
                string actorName = evt.Actor?.Attributes is not null &&
                                   evt.Actor.Attributes.TryGetValue("name", out string? name)
                    ? name
                    : evt.Actor?.Id ?? "unknown";

                _logger?.Info(LogChannel.Expose, "docker-event", $"event: {evt.Action} {actorName}");
                await SafeBackgroundReconcileAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.Error(LogChannel.Expose, "docker-event", $"Docker event loop terminated unexpectedly: {ex.Message}");
        }
    }

    private void OnHostAddressChanged(HostAddressChangedEventArgs args)
    {
        CancellationToken token = GetRunTokenOrCancelled();
        if (token.IsCancellationRequested)
        {
            return;
        }

        _ = SafeBackgroundReconcileAsync(token);
    }

    private void OnDockerConnectionStateChanged(DockerConnectionState state)
    {
        CancellationToken token = GetRunTokenOrCancelled();
        if (token.IsCancellationRequested)
        {
            return;
        }

        if (state == DockerConnectionState.Connected)
        {
            _ = SafeBackgroundReconcileAsync(token);
        }
        else if (state is DockerConnectionState.Reconnecting or DockerConnectionState.Disconnected)
        {
            _ = SafeBackgroundTeardownAsync(token);
        }
    }

    private async Task SafeBackgroundReconcileAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _reconcileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!IsCurrentlyRunning() || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                await ReconcileCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _reconcileLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _logger?.Error(LogChannel.Expose, "reconcile", $"Background reconciliation failed: {ex.Message}");
        }
    }

    private async Task SafeBackgroundTeardownAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _reconcileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!IsCurrentlyRunning() || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                await TeardownActiveExposureCoreAsync(CancellationToken.None).ConfigureAwait(false);
                PublishSnapshot(new LanExposureSnapshot(
                    IsRunning: true,
                    IsEnabled: _config.Enabled,
                    ListenAddress: _networkMonitor.CurrentAddress?.ToString(),
                    LastReconciledAt: DateTimeOffset.UtcNow,
                    Bindings: []));
            }
            finally
            {
                _reconcileLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _logger?.Warning(LogChannel.Expose, "reconcile", $"Teardown on disconnect encountered an error: {ex.Message}");
        }
    }

    private async Task TeardownActiveExposureCoreAsync(CancellationToken cancellationToken)
    {
        await StopAllForwardersAsync().ConfigureAwait(false);

        try
        {
            await _firewallManager
                .RemoveAllManagedRulesAsync(_config.RuleNamePrefix, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warning(LogChannel.Expose, "firewall", $"Failed removing managed firewall rules during teardown: {ex.Message}");
        }
    }

    private async Task StopAllForwardersAsync()
    {
        if (_activeForwarders.Count == 0 && _activeLoopbackUdpForwarders.Count == 0)
        {
            return;
        }

        List<IPortForwarder> forwarders = [.. _activeForwarders.Values, .. _activeLoopbackUdpForwarders.Values];
        _activeForwarders.Clear();
        _activeLoopbackUdpForwarders.Clear();
        await Task.WhenAll(forwarders.Select(StopAndDisposeForwarderAsync)).ConfigureAwait(false);
    }

    private static async Task StopAndDisposeForwarderAsync(IPortForwarder forwarder)
    {
        try
        {
            await forwarder.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await forwarder.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task SafeRemoveRuleAsync(LanPortKey key, CancellationToken cancellationToken)
    {
        try
        {
            await _firewallManager.RemoveRuleAsync(_config.RuleNamePrefix, key, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warning(LogChannel.Expose, "firewall", $"Failed removing firewall rule for {key}: {ex.Message}");
        }
    }

    private bool IsCurrentlyRunning()
    {
        lock (_stateGate)
        {
            return _running && !_disposed;
        }
    }

    private CancellationToken GetRunTokenOrCancelled()
    {
        lock (_stateGate)
        {
            if (!_running || _disposed || _runCts is null)
            {
                return new CancellationToken(canceled: true);
            }

            try
            {
                return _runCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return new CancellationToken(canceled: true);
            }
        }
    }

    private void PublishSnapshot(LanExposureSnapshot snapshot)
    {
        lock (_stateGate)
        {
            _snapshot = snapshot;
        }

        SnapshotChanged?.Invoke(snapshot);
    }
}
