using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Networking;
using Eslinga.Tests.TestHelpers;
using Xunit;

namespace Eslinga.Tests;

public sealed class LanExposureCoordinatorTests
{
    [Fact]
    public async Task StartAsync_ExposesZeroZeroZeroZeroTcpAndUdp_AndNeverExposesLoopback()
    {
        FakeDockerClient docker = new();
        docker.SetContainers(
        [
            Container("c1", "transmission", "running",
                new DockerPortDto("0.0.0.0", 51413, 51413, "udp"),
                new DockerPortDto("0.0.0.0", 80, 8080, "tcp"),
                new DockerPortDto("127.0.0.1", 5055, 5055, "tcp"))
        ]);

        InMemoryFirewallManager firewall = new();
        FakeNetworkMonitor network = new(IPAddress.Parse("192.168.1.50"));
        RecordingLegacyCleanup cleanup = new();
        FakeForwarderFactory forwarderFactory = new();
        LanExposureConfig config = new() { Enabled = true, RuleNamePrefix = "Eslinga LAN", FirewallProfile = "Private" };

        await using LanExposureCoordinator coordinator = new(
            config,
            docker,
            firewall,
            network,
            cleanup,
            forwarderFactory);

        await coordinator.StartAsync();

        Assert.Equal(1, cleanup.CallCount);
        LanExposureSnapshot snapshot = coordinator.CurrentSnapshot;
        Assert.True(snapshot.IsRunning);
        Assert.Equal("192.168.1.50", snapshot.ListenAddress);
        Assert.Equal(2, snapshot.Bindings.Count);
        Assert.All(snapshot.Bindings, b => Assert.Equal(LanPortBindingStatus.Active, b.Status));

        Assert.Contains(forwarderFactory.Created, f => f.ListenPort == 8080 && f.Protocol == LanProtocol.Tcp && f.IsRunning);
        Assert.Contains(forwarderFactory.Created, f => f.ListenPort == 51413 && f.Protocol == LanProtocol.Udp && f.IsRunning);
        Assert.DoesNotContain(forwarderFactory.Created, f => f.ListenPort == 5055);

        Assert.True(firewall.ActiveRules.ContainsKey(new LanPortKey(8080, LanProtocol.Tcp)));
        Assert.True(firewall.ActiveRules.ContainsKey(new LanPortKey(51413, LanProtocol.Udp)));
        Assert.False(firewall.ActiveRules.ContainsKey(new LanPortKey(5055, LanProtocol.Tcp)));
        Assert.Equal("Eslinga LAN: 51413/udp", firewall.ActiveRules[new LanPortKey(51413, LanProtocol.Udp)].Name);

        await coordinator.StopAsync();
        Assert.Empty(firewall.ActiveRules);
        Assert.All(forwarderFactory.Created, f => Assert.False(f.IsRunning));
    }

    [Fact]
    public async Task WatchEvents_StartAndDieEvents_ReconcileListenersAndFirewallInRealTime()
    {
        FakeDockerClient docker = new();
        docker.SetContainers([]);

        InMemoryFirewallManager firewall = new();
        FakeNetworkMonitor network = new(IPAddress.Parse("192.168.1.50"));
        RecordingLegacyCleanup cleanup = new();
        FakeForwarderFactory forwarderFactory = new();
        LanExposureConfig config = new() { Enabled = true, RuleNamePrefix = "bwd LAN", FirewallProfile = "Private" };

        await using LanExposureCoordinator coordinator = new(
            config,
            docker,
            firewall,
            network,
            cleanup,
            forwarderFactory,
            eventReconnectInitialBackoff: TimeSpan.FromMilliseconds(20),
            eventReconnectMaxBackoff: TimeSpan.FromMilliseconds(50));

        await coordinator.StartAsync();
        Assert.Empty(coordinator.CurrentSnapshot.Bindings);

        TaskCompletionSource<LanExposureSnapshot> addedTcs = WaitForSnapshot(
            coordinator,
            s => s.Bindings.Any(b => b.Key == new LanPortKey(8080, LanProtocol.Tcp) && b.Status == LanPortBindingStatus.Active));

        docker.SetContainers(
        [
            Container("c1", "web", "running", new DockerPortDto("0.0.0.0", 80, 8080, "tcp"))
        ]);
        docker.PushEvent("start", "web");

        LanExposureSnapshot afterStart = await addedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(afterStart.Bindings);
        Assert.True(firewall.ActiveRules.ContainsKey(new LanPortKey(8080, LanProtocol.Tcp)));

        TaskCompletionSource<LanExposureSnapshot> removedTcs = WaitForSnapshot(
            coordinator,
            s => s.Bindings.Count == 0);

        docker.SetContainers([]);
        docker.PushEvent("die", "web");

        LanExposureSnapshot afterDie = await removedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(afterDie.Bindings);
        Assert.Empty(firewall.ActiveRules);
        Assert.All(forwarderFactory.Created, f => Assert.False(f.IsRunning));
    }

    [Fact]
    public async Task EngineDisconnectAndHostIpChange_TeardownAndRebindAutomatically()
    {
        FakeDockerClient docker = new();
        docker.SetContainers(
        [
            Container("c1", "web", "running", new DockerPortDto("0.0.0.0", 80, 8080, "tcp"))
        ]);

        InMemoryFirewallManager firewall = new();
        FakeNetworkMonitor network = new(IPAddress.Parse("192.168.1.50"));
        RecordingLegacyCleanup cleanup = new();
        FakeForwarderFactory forwarderFactory = new();
        LanExposureConfig config = new() { Enabled = true, RuleNamePrefix = "bwd LAN", FirewallProfile = "Private" };

        await using LanExposureCoordinator coordinator = new(
            config,
            docker,
            firewall,
            network,
            cleanup,
            forwarderFactory,
            eventReconnectInitialBackoff: TimeSpan.FromMilliseconds(25),
            eventReconnectMaxBackoff: TimeSpan.FromMilliseconds(50));

        await coordinator.StartAsync();
        Assert.Single(coordinator.CurrentSnapshot.Bindings);

        // Simulate host IPv4 change -> existing forwarder stopped and replaced on new IP.
        TaskCompletionSource<LanExposureSnapshot> ipChangedTcs = WaitForSnapshot(
            coordinator,
            s => s.ListenAddress == "10.0.0.77" &&
                 s.Bindings.Any(b => b.Key == new LanPortKey(8080, LanProtocol.Tcp) && b.ListenAddress == "10.0.0.77"));

        network.RaiseChange(IPAddress.Parse("10.0.0.77"));
        LanExposureSnapshot afterIpChange = await ipChangedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("10.0.0.77", afterIpChange.ListenAddress);
        Assert.Equal(2, forwarderFactory.Created.Count);
        Assert.False(forwarderFactory.Created[0].IsRunning);
        Assert.True(forwarderFactory.Created[1].IsRunning);
        Assert.Equal(IPAddress.Parse("10.0.0.77"), forwarderFactory.Created[1].ListenAddress);

        // Simulate Docker Engine stopping -> stream closes & ping fails -> listeners and firewall cleared.
        TaskCompletionSource<LanExposureSnapshot> disconnectedTcs = WaitForSnapshot(
            coordinator,
            s => s.Bindings.Count == 0);

        docker.SetEngineAvailable(false);
        docker.CloseCurrentEventStream();

        await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(firewall.ActiveRules);
        Assert.All(forwarderFactory.Created, f => Assert.False(f.IsRunning));

        // Simulate Docker Engine restarting -> reconnect reconciles active bindings again.
        TaskCompletionSource<LanExposureSnapshot> reconnectedTcs = WaitForSnapshot(
            coordinator,
            s => s.Bindings.Any(b => b.Key == new LanPortKey(8080, LanProtocol.Tcp) && b.Status == LanPortBindingStatus.Active));

        docker.SetEngineAvailable(true);
        await reconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(firewall.ActiveRules.ContainsKey(new LanPortKey(8080, LanProtocol.Tcp)));
    }

    [Fact]
    public async Task PortConflict_ReportsConflictWithoutAbortingOtherPorts()
    {
        FakeDockerClient docker = new();
        docker.SetContainers(
        [
            Container("c1", "svc", "running",
                new DockerPortDto("0.0.0.0", 80, 8080, "tcp"),
                new DockerPortDto("0.0.0.0", 51413, 51413, "udp"))
        ]);

        InMemoryFirewallManager firewall = new();
        FakeNetworkMonitor network = new(IPAddress.Parse("192.168.1.50"));
        RecordingLegacyCleanup cleanup = new();
        FakeForwarderFactory forwarderFactory = new(conflictingKeys: [new LanPortKey(8080, LanProtocol.Tcp)]);
        LanExposureConfig config = new() { Enabled = true, RuleNamePrefix = "Eslinga LAN", FirewallProfile = "Private" };

        await using LanExposureCoordinator coordinator = new(
            config,
            docker,
            firewall,
            network,
            cleanup,
            forwarderFactory);

        LanExposureSnapshot snapshot = await coordinator.ReconcileOnceAsync();

        Assert.Equal(2, snapshot.Bindings.Count);
        LanPortBindingState conflict = Assert.Single(snapshot.Bindings, b => b.Key == new LanPortKey(8080, LanProtocol.Tcp));
        LanPortBindingState active = Assert.Single(snapshot.Bindings, b => b.Key == new LanPortKey(51413, LanProtocol.Udp));

        Assert.Equal(LanPortBindingStatus.Conflict, conflict.Status);
        Assert.Contains("already in use", conflict.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(LanPortBindingStatus.Active, active.Status);

        Assert.False(firewall.ActiveRules.ContainsKey(new LanPortKey(8080, LanProtocol.Tcp)));
        Assert.True(firewall.ActiveRules.ContainsKey(new LanPortKey(51413, LanProtocol.Udp)));
    }

    [Fact]
    public async Task DisabledConfig_CleansLegacyArtifactsAndOpensNoListeners()
    {
        FakeDockerClient docker = new();
        docker.SetContainers(
        [
            Container("c1", "web", "running", new DockerPortDto("0.0.0.0", 80, 8080, "tcp"))
        ]);

        InMemoryFirewallManager firewall = new();
        FakeNetworkMonitor network = new(IPAddress.Parse("192.168.1.50"));
        RecordingLegacyCleanup cleanup = new();
        FakeForwarderFactory forwarderFactory = new();
        LanExposureConfig config = new() { Enabled = false, RuleNamePrefix = "Eslinga LAN", FirewallProfile = "Private" };

        await using LanExposureCoordinator coordinator = new(
            config,
            docker,
            firewall,
            network,
            cleanup,
            forwarderFactory);

        await coordinator.StartAsync();

        Assert.Equal(1, cleanup.CallCount);
        Assert.Empty(forwarderFactory.Created);
        Assert.Empty(firewall.ActiveRules);
        Assert.False(coordinator.CurrentSnapshot.IsEnabled);
        Assert.False(coordinator.CurrentSnapshot.IsRunning);
    }

    [Fact]
    public async Task LegacyLanCleanup_RemovesLegacyPortProxyAndBothKnownFirewallPrefixes()
    {
        MockProcessRunner runner = new();
        runner.When(i => i.FileName == "netsh.exe" && i.JoinedArguments == "interface portproxy show v4tov4",
            0,
            stdout: """
                Listen on ipv4:             Connect to ipv4:

                Address         Port        Address         Port
                --------------- ----------  --------------- ----------
                192.168.1.50    8080        127.0.0.1       8080
                192.168.1.50    9999        10.0.0.5        9999
                """);

        InMemoryFirewallManager firewall = new();
        await firewall.EnsureRuleAsync("bwd LAN", new LanPortKey(8080, LanProtocol.Tcp), "Private");
        await firewall.EnsureRuleAsync("Eslinga LAN", new LanPortKey(51413, LanProtocol.Udp), "Private");

        LegacyLanCleanup cleanup = new(runner, firewall);
        IReadOnlyList<string> removed = await cleanup.CleanupAsync(
            new LanExposureConfig { TaskName = "Docker Engine for WSL - LAN exposure", RuleNamePrefix = "Eslinga LAN" },
            includeAlternateKnownPrefixes: true);

        Assert.Equal(["8080/tcp", "51413/udp"], removed);
        Assert.Empty(firewall.ActiveRules);
        Assert.Contains(runner.Invocations, i => i.FileName == "schtasks.exe" && i.JoinedArguments.Contains("/End", StringComparison.Ordinal));
        Assert.Contains(runner.Invocations, i => i.FileName == "netsh.exe" && i.JoinedArguments.Contains("delete v4tov4 listenaddress=192.168.1.50 listenport=8080", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.Invocations, i => i.JoinedArguments.Contains("listenport=9999", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartAsync_WithUdpTargetResolver_ForwardsUdpToWslIpAndOpensLoopbackUdpRelay()
    {
        FakeDockerClient docker = new();
        docker.SetContainers(
        [
            Container("c-udp", "udp-listener", "running",
                new DockerPortDto("0.0.0.0", 4444, 4444, "tcp"),
                new DockerPortDto("0.0.0.0", 4444, 4444, "udp"))
        ]);

        InMemoryFirewallManager firewall = new();
        FakeNetworkMonitor network = new(IPAddress.Parse("192.168.1.50"));
        RecordingLegacyCleanup cleanup = new();
        FakeForwarderFactory forwarderFactory = new();
        IPAddress currentWslIp = IPAddress.Parse("172.25.94.81");
        LanExposureConfig config = new() { Enabled = true, RuleNamePrefix = "bwd LAN", FirewallProfile = "Private" };

        await using LanExposureCoordinator coordinator = new(
            config,
            docker,
            firewall,
            network,
            cleanup,
            forwarderFactory,
            udpTargetAddressResolver: _ => Task.FromResult<IPAddress?>(currentWslIp));

        await coordinator.StartAsync();

        LanExposureSnapshot initial = coordinator.CurrentSnapshot;
        Assert.Equal(2, initial.Bindings.Count);
        LanPortBindingState tcpBinding = Assert.Single(initial.Bindings, b => b.Key.Protocol == LanProtocol.Tcp);
        LanPortBindingState udpBinding = Assert.Single(initial.Bindings, b => b.Key.Protocol == LanProtocol.Udp);
        Assert.Equal("127.0.0.1", tcpBinding.TargetAddress);
        Assert.Equal("172.25.94.81", udpBinding.TargetAddress);

        Assert.Contains(forwarderFactory.Created, f =>
            f.Protocol == LanProtocol.Tcp &&
            Equals(f.ListenAddress, IPAddress.Parse("192.168.1.50")) &&
            Equals(f.TargetAddress, IPAddress.Loopback) &&
            f.IsRunning);

        Assert.Contains(forwarderFactory.Created, f =>
            f.Protocol == LanProtocol.Udp &&
            Equals(f.ListenAddress, IPAddress.Parse("192.168.1.50")) &&
            Equals(f.TargetAddress, IPAddress.Parse("172.25.94.81")) &&
            f.IsRunning);

        Assert.Contains(forwarderFactory.Created, f =>
            f.Protocol == LanProtocol.Udp &&
            Equals(f.ListenAddress, IPAddress.Loopback) &&
            Equals(f.TargetAddress, IPAddress.Parse("172.25.94.81")) &&
            f.IsRunning);

        Assert.Equal(2, firewall.ActiveRules.Count);

        // Simulate WSL2 restart assigning a new IPv4 address on eth0
        currentWslIp = IPAddress.Parse("172.26.10.5");
        LanExposureSnapshot rebound = await coordinator.ReconcileOnceAsync();

        LanPortBindingState reboundUdp = Assert.Single(rebound.Bindings, b => b.Key.Protocol == LanProtocol.Udp);
        Assert.Equal("172.26.10.5", reboundUdp.TargetAddress);
        Assert.Contains(forwarderFactory.Created, f =>
            f.Protocol == LanProtocol.Udp &&
            Equals(f.ListenAddress, IPAddress.Parse("192.168.1.50")) &&
            Equals(f.TargetAddress, IPAddress.Parse("172.26.10.5")) &&
            f.IsRunning);
        Assert.Contains(forwarderFactory.Created, f =>
            f.Protocol == LanProtocol.Udp &&
            Equals(f.ListenAddress, IPAddress.Loopback) &&
            Equals(f.TargetAddress, IPAddress.Parse("172.26.10.5")) &&
            f.IsRunning);

        await coordinator.StopAsync();
        Assert.All(forwarderFactory.Created, f => Assert.False(f.IsRunning));
    }

    private static DockerContainerSummaryDto Container(string id, string name, string state, params DockerPortDto[] ports)
        => new(
            Id: id,
            Names: ["/" + name],
            Image: "img",
            ImageId: "sha256:1",
            Command: "cmd",
            Created: 1,
            State: state,
            Status: state,
            Ports: ports,
            Labels: null,
            Mounts: null);

    private static TaskCompletionSource<LanExposureSnapshot> WaitForSnapshot(
        LanExposureCoordinator coordinator,
        Func<LanExposureSnapshot, bool> predicate)
    {
        TaskCompletionSource<LanExposureSnapshot> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(LanExposureSnapshot snapshot)
        {
            if (predicate(snapshot))
            {
                tcs.TrySetResult(snapshot);
            }
        }

        coordinator.SnapshotChanged += Handler;
        if (predicate(coordinator.CurrentSnapshot))
        {
            tcs.TrySetResult(coordinator.CurrentSnapshot);
        }

        return tcs;
    }

    private sealed class FakeDockerClient : IDockerApiClient
    {
        private readonly Lock _gate = new();
        private IReadOnlyList<DockerContainerSummaryDto> _containers = [];
        private bool _engineAvailable = true;
        private ConcurrentQueue<DockerEventDto> _pendingEvents = new();
        private SemaphoreSlim _eventSignal = new(0);
        private CancellationTokenSource? _streamCts;

        public void SetContainers(IReadOnlyList<DockerContainerSummaryDto> containers)
        {
            lock (_gate)
            {
                _containers = containers;
            }
        }

        public void SetEngineAvailable(bool available)
        {
            lock (_gate)
            {
                _engineAvailable = available;
            }
        }

        public void PushEvent(string action, string containerName)
        {
            _pendingEvents.Enqueue(new DockerEventDto(
                Type: "container",
                Action: action,
                Scope: "local",
                Time: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                TimeNano: 0,
                Actor: new DockerEventActorDto(containerName, new Dictionary<string, string> { ["name"] = containerName })));
            _eventSignal.Release();
        }

        public void CloseCurrentEventStream()
        {
            lock (_gate)
            {
                _streamCts?.Cancel();
            }
        }

        public Task<bool> PingAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                return Task.FromResult(_engineAvailable);
            }
        }

        public Task<IReadOnlyList<DockerContainerSummaryDto>> ListContainersAsync(bool all = true, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (!_engineAvailable)
                {
                    throw new HttpRequestException("Engine offline");
                }

                return Task.FromResult(_containers);
            }
        }

        public async IAsyncEnumerable<DockerEventDto> StreamEventsOnceAsync(
            IReadOnlyCollection<string>? containerActions = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CancellationTokenSource streamCts;
            lock (_gate)
            {
                if (!_engineAvailable)
                {
                    throw new HttpRequestException("Engine offline");
                }

                _streamCts?.Dispose();
                _streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                streamCts = _streamCts;
            }

            while (!streamCts.IsCancellationRequested)
            {
                try
                {
                    await _eventSignal.WaitAsync(streamCts.Token);
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }

                while (_pendingEvents.TryDequeue(out DockerEventDto? evt))
                {
                    yield return evt;
                }
            }
        }

        public Task<DockerVersionDto> GetVersionAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DockerInfoDto> GetInfoAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DockerEngineStatus> GetEngineStatusAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DockerContainerInspectDto> InspectContainerAsync(string containerId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task StartContainerAsync(string containerId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task StopContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RestartContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task PauseContainerAsync(string containerId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UnpauseContainerAsync(string containerId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveContainerAsync(string containerId, bool force = false, bool removeVolumes = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IAsyncEnumerable<DockerLogEntry> StreamContainerLogsAsync(string containerId, DockerLogOptions? options = null, bool? isTty = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IAsyncEnumerable<DockerContainerStatsSample> StreamContainerStatsAsync(string containerId, bool stream = true, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Dispose() => _streamCts?.Dispose();
    }

    private sealed class InMemoryFirewallManager : IFirewallManager
    {
        public ConcurrentDictionary<LanPortKey, ManagedFirewallRule> ActiveRules { get; } = new();

        public string FormatRuleName(string ruleNamePrefix, LanPortKey key)
            => FirewallManager.FormatManagedRuleName(ruleNamePrefix, key);

        public Task<IReadOnlyList<ManagedFirewallRule>> GetManagedRulesAsync(string ruleNamePrefix, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<ManagedFirewallRule> matching =
            [
                .. ActiveRules.Values
                    .Where(r => FirewallManager.TryParseManagedRuleName(r.Name, ruleNamePrefix, out _))
                    .OrderBy(r => r.Key)
            ];
            return Task.FromResult(matching);
        }

        public Task EnsureRuleAsync(string ruleNamePrefix, LanPortKey key, string firewallProfile, CancellationToken cancellationToken = default)
        {
            int mask = FirewallManager.ParseProfileMask(firewallProfile);
            string name = FormatRuleName(ruleNamePrefix, key);
            ActiveRules[key] = new ManagedFirewallRule(name, key, mask, Enabled: true);
            return Task.CompletedTask;
        }

        public Task<bool> RemoveRuleAsync(string ruleNamePrefix, LanPortKey key, CancellationToken cancellationToken = default)
        {
            if (ActiveRules.TryGetValue(key, out ManagedFirewallRule? rule) &&
                FirewallManager.TryParseManagedRuleName(rule.Name, ruleNamePrefix, out _))
            {
                return Task.FromResult(ActiveRules.TryRemove(key, out _));
            }

            return Task.FromResult(false);
        }

        public Task<IReadOnlyList<LanPortKey>> RemoveAllManagedRulesAsync(string ruleNamePrefix, CancellationToken cancellationToken = default)
        {
            List<LanPortKey> removed = [];
            foreach (KeyValuePair<LanPortKey, ManagedFirewallRule> kvp in ActiveRules.ToArray())
            {
                if (FirewallManager.TryParseManagedRuleName(kvp.Value.Name, ruleNamePrefix, out _))
                {
                    if (ActiveRules.TryRemove(kvp.Key, out _))
                    {
                        removed.Add(kvp.Key);
                    }
                }
            }

            removed.Sort();
            return Task.FromResult<IReadOnlyList<LanPortKey>>(removed);
        }
    }

    private sealed class FakeNetworkMonitor(IPAddress? initialAddress) : IHostNetworkMonitor
    {
        private IPAddress? _current = initialAddress;

        public IPAddress? CurrentAddress => _current;
        public event Action<HostAddressChangedEventArgs>? AddressChanged;

        public void Start() { }
        public IPAddress? Refresh() => _current;

        public void RaiseChange(IPAddress? nextAddress)
        {
            IPAddress? prev = _current;
            _current = nextAddress;
            AddressChanged?.Invoke(new HostAddressChangedEventArgs(prev, nextAddress));
        }

        public void Dispose() { }
    }

    private sealed class RecordingLegacyCleanup : ILegacyLanCleanup
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<string>> CleanupAsync(
            LanExposureConfig config,
            bool includeAlternateKnownPrefixes = true,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult<IReadOnlyList<string>>([]);
        }
    }

    private sealed class FakeForwarderFactory(HashSet<LanPortKey>? conflictingKeys = null) : IPortForwarderFactory
    {
        public List<FakePortForwarder> Created { get; } = [];

        public IPortForwarder Create(
            IPAddress listenAddress,
            int listenPort,
            LanProtocol protocol,
            IPAddress targetAddress,
            int targetPort)
        {
            bool conflict = conflictingKeys?.Contains(new LanPortKey(listenPort, protocol)) == true;
            FakePortForwarder forwarder = new(listenAddress, listenPort, protocol, targetAddress, targetPort, conflict);
            Created.Add(forwarder);
            return forwarder;
        }
    }

    private sealed class FakePortForwarder(
        IPAddress listenAddress,
        int listenPort,
        LanProtocol protocol,
        IPAddress targetAddress,
        int targetPort,
        bool throwConflict) : IPortForwarder
    {
        public IPAddress ListenAddress { get; } = listenAddress;
        public int ListenPort { get; } = listenPort;
        public LanProtocol Protocol { get; } = protocol;
        public IPAddress TargetAddress { get; } = targetAddress;
        public int TargetPort { get; } = targetPort;
        public bool IsRunning { get; private set; }

        public void Start()
        {
            if (throwConflict)
            {
                throw new SocketException((int)SocketError.AddressAlreadyInUse);
            }

            IsRunning = true;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsRunning = false;
            return ValueTask.CompletedTask;
        }
    }
}
