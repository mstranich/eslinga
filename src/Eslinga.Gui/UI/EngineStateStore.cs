using Eslinga.Core.Docker;
using Eslinga.Core.Networking;

namespace Eslinga.Gui.UI;

/// <summary>
/// Immutable snapshot of the Docker engine, running containers, and LAN port bindings shared across UI views.
/// </summary>
public sealed record EngineStateSnapshot(
    TrayEngineState EngineState,
    string? DockerVersion,
    string? LanAddress,
    IReadOnlyList<DockerContainerSummaryDto> Containers,
    LanExposureSnapshot? LanSnapshot,
    int RunningContainers,
    int TotalContainers,
    int TcpCount,
    int UdpCount,
    DateTimeOffset UpdatedAtUtc)
{
    public static EngineStateSnapshot Empty { get; } = new(
        TrayEngineState.Stopped,
        DockerVersion: null,
        LanAddress: null,
        Containers: [],
        LanSnapshot: null,
        RunningContainers: 0,
        TotalContainers: 0,
        TcpCount: 0,
        UdpCount: 0,
        UpdatedAtUtc: default);
}

/// <summary>
/// Lightweight BCL <see cref="IObservable{T}"/> state store serving as the single source of truth
/// for the tray flyout, workbench header, and tabs.
/// </summary>
public sealed class EngineStateStore : IObservable<EngineStateSnapshot>
{
    private readonly object _gate = new();
    private readonly List<IObserver<EngineStateSnapshot>> _observers = [];
    private EngineStateSnapshot _current = EngineStateSnapshot.Empty;

    public EngineStateSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public IDisposable Subscribe(IObserver<EngineStateSnapshot> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);

        EngineStateSnapshot initial;
        lock (_gate)
        {
            if (!_observers.Contains(observer))
            {
                _observers.Add(observer);
            }

            initial = _current;
        }

        observer.OnNext(initial);
        return new Subscription(this, observer);
    }

    public void Publish(EngineStateSnapshot next)
    {
        ArgumentNullException.ThrowIfNull(next);

        IObserver<EngineStateSnapshot>[] snapshotObservers;
        lock (_gate)
        {
            _current = next;
            snapshotObservers = [.. _observers];
        }

        foreach (IObserver<EngineStateSnapshot> observer in snapshotObservers)
        {
            observer.OnNext(next);
        }
    }

    public void PublishTransitioning()
        => Publish(Current with
        {
            EngineState = TrayEngineState.Transitioning,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });

    public void PublishWarning()
        => Publish(Current with
        {
            EngineState = TrayEngineState.Warning,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });

    public void PublishUnavailable()
        => Publish(EngineStateSnapshot.Empty with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });

    public void PublishContainers(IReadOnlyList<DockerContainerSummaryDto> containers)
    {
        ArgumentNullException.ThrowIfNull(containers);

        IReadOnlyList<DockerContainerSummaryDto> copy = containers as DockerContainerSummaryDto[] ?? containers.ToArray();
        int running = copy.Count(static c => c.IsRunning);
        EngineStateSnapshot current = Current;

        TrayEngineState nextState = current.EngineState == TrayEngineState.Warning
            ? TrayEngineState.Warning
            : TrayEngineState.Running;

        int tcpCount = current.LanSnapshot is not null
            ? current.LanSnapshot.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Tcp && b.Status == LanPortBindingStatus.Active)
            : CountDeclaredLanPorts(copy, "tcp");

        int udpCount = current.LanSnapshot is not null
            ? current.LanSnapshot.Bindings.Count(static b => b.Key.Protocol == LanProtocol.Udp && b.Status == LanPortBindingStatus.Active)
            : CountDeclaredLanPorts(copy, "udp");

        Publish(current with
        {
            EngineState = nextState,
            Containers = copy,
            RunningContainers = running,
            TotalContainers = copy.Count,
            TcpCount = tcpCount,
            UdpCount = udpCount,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
    }

    public void PublishLanSnapshot(LanExposureSnapshot? lanSnapshot, int tcpCount, int udpCount, bool hasPortIssues)
    {
        EngineStateSnapshot current = Current;
        TrayEngineState nextState = current.EngineState is TrayEngineState.Running or TrayEngineState.Warning
            ? (hasPortIssues ? TrayEngineState.Warning : TrayEngineState.Running)
            : current.EngineState;

        Publish(current with
        {
            EngineState = nextState,
            LanSnapshot = lanSnapshot,
            LanAddress = lanSnapshot?.ListenAddress ?? current.LanAddress,
            TcpCount = tcpCount,
            UdpCount = udpCount,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
    }

    internal static int CountDeclaredLanPorts(IReadOnlyList<DockerContainerSummaryDto> containers, string protocol)
    {
        return containers
            .Where(static c => c.IsRunning)
            .SelectMany(static c => c.Ports ?? [])
            .Count(p => p.PublicPort is > 0 &&
                        (string.IsNullOrWhiteSpace(p.Ip) || p.Ip is "0.0.0.0" or "::") &&
                        string.Equals(string.IsNullOrWhiteSpace(p.Type) ? "tcp" : p.Type, protocol, StringComparison.OrdinalIgnoreCase));
    }

    private void Unsubscribe(IObserver<EngineStateSnapshot> observer)
    {
        lock (_gate)
        {
            _observers.Remove(observer);
        }
    }

    private sealed class Subscription(EngineStateStore store, IObserver<EngineStateSnapshot> observer) : IDisposable
    {
        private IObserver<EngineStateSnapshot>? _observer = observer;

        public void Dispose()
        {
            IObserver<EngineStateSnapshot>? target = Interlocked.Exchange(ref _observer, null);
            if (target is not null)
            {
                store.Unsubscribe(target);
            }
        }
    }
}

/// <summary>
/// Minimal adapter bridging delegate callbacks to <see cref="IObserver{T}"/>.
/// </summary>
internal sealed class DelegateObserver<T>(Action<T> onNext) : IObserver<T>
{
    private readonly Action<T> _onNext = onNext ?? throw new ArgumentNullException(nameof(onNext));

    public void OnNext(T value) => _onNext(value);
    public void OnError(Exception error) { }
    public void OnCompleted() { }
}
