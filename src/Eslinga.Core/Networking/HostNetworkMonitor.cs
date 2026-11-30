using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Eslinga.Core.Engine;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Networking;

public sealed record HostAddressChangedEventArgs(
    IPAddress? PreviousAddress,
    IPAddress? CurrentAddress);

public interface INetworkAddressChangeSource : IDisposable
{
    event EventHandler? NetworkAddressChanged;
}

public sealed class SystemNetworkAddressChangeSource : INetworkAddressChangeSource
{
    private readonly NetworkAddressChangedEventHandler _handler;
    private int _disposed;

    public SystemNetworkAddressChangeSource()
    {
        _handler = OnNetworkAddressChanged;
        NetworkChange.NetworkAddressChanged += _handler;
    }

    public event EventHandler? NetworkAddressChanged;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            NetworkChange.NetworkAddressChanged -= _handler;
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
        => NetworkAddressChanged?.Invoke(this, e);
}

public interface IHostNetworkMonitor : IDisposable
{
    IPAddress? CurrentAddress { get; }
    event Action<HostAddressChangedEventArgs>? AddressChanged;

    void Start();
    IPAddress? Refresh();
}

/// <summary>
/// Monitors the host's preferred LAN IPv4 address and raises debounced change notifications
/// when Windows network adapters change address.
/// </summary>
public sealed class HostNetworkMonitor : IHostNetworkMonitor
{
    private static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromMilliseconds(500);

    private readonly Func<IPAddress?> _addressProvider;
    private readonly INetworkAddressChangeSource _changeSource;
    private readonly TimeSpan _debounceInterval;
    private readonly IEslingaLogger? _logger;
    private readonly Lock _gate = new();

    private Timer? _debounceTimer;
    private IPAddress? _currentAddress;
    private bool _started;
    private bool _disposed;

    public HostNetworkMonitor(IEslingaLogger? logger = null)
        : this(
            ResolveDefaultIpv4,
            new SystemNetworkAddressChangeSource(),
            DefaultDebounceInterval,
            logger)
    {
    }

    internal HostNetworkMonitor(
        Func<IPAddress?> addressProvider,
        INetworkAddressChangeSource changeSource,
        TimeSpan? debounceInterval = null,
        IEslingaLogger? logger = null)
    {
        _addressProvider = addressProvider ?? throw new ArgumentNullException(nameof(addressProvider));
        _changeSource = changeSource ?? throw new ArgumentNullException(nameof(changeSource));
        _debounceInterval = debounceInterval ?? DefaultDebounceInterval;
        if (_debounceInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceInterval), "Debounce interval cannot be negative.");
        }

        _logger = logger;
    }

    public IPAddress? CurrentAddress
    {
        get
        {
            lock (_gate)
            {
                return _currentAddress;
            }
        }
    }

    public event Action<HostAddressChangedEventArgs>? AddressChanged;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            _currentAddress = SafeResolveAddress();
            _debounceTimer = new Timer(OnDebounceElapsed, state: null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _changeSource.NetworkAddressChanged += OnSourceNetworkAddressChanged;
            _started = true;
        }
    }

    public IPAddress? Refresh()
    {
        HostAddressChangedEventArgs? change = null;
        IPAddress? resolved;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            resolved = SafeResolveAddress();
            if (!Equals(_currentAddress, resolved))
            {
                IPAddress? previous = _currentAddress;
                _currentAddress = resolved;
                change = new HostAddressChangedEventArgs(previous, resolved);
            }
        }

        if (change is not null)
        {
            NotifyAddressChanged(change);
        }

        return resolved;
    }

    public void Dispose()
    {
        Timer? timerToDispose;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _changeSource.NetworkAddressChanged -= OnSourceNetworkAddressChanged;
            timerToDispose = _debounceTimer;
            _debounceTimer = null;
        }

        timerToDispose?.Dispose();
        _changeSource.Dispose();
    }

    private void OnSourceNetworkAddressChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || !_started || _debounceTimer is null)
            {
                return;
            }

            _debounceTimer.Change(_debounceInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        HostAddressChangedEventArgs? change = null;

        lock (_gate)
        {
            if (_disposed || !_started)
            {
                return;
            }

            IPAddress? next = SafeResolveAddress();
            if (!Equals(_currentAddress, next))
            {
                IPAddress? previous = _currentAddress;
                _currentAddress = next;
                change = new HostAddressChangedEventArgs(previous, next);
            }
        }

        if (change is not null)
        {
            NotifyAddressChanged(change);
        }
    }

    private void NotifyAddressChanged(HostAddressChangedEventArgs change)
    {
        _logger?.Info(
            LogChannel.Expose,
            "network",
            $"Host LAN IPv4 address changed: {change.PreviousAddress?.ToString() ?? "<none>"} -> {change.CurrentAddress?.ToString() ?? "<none>"}.");

        AddressChanged?.Invoke(change);
    }

    private IPAddress? SafeResolveAddress()
    {
        IPAddress? address = _addressProvider();
        return address is not null && address.AddressFamily == AddressFamily.InterNetwork
            ? address
            : null;
    }

    private static IPAddress? ResolveDefaultIpv4()
    {
        string? raw = HostNetworkResolver.GetPrimaryWindowsIpv4Address();
        return IPAddress.TryParse(raw, out IPAddress? parsed) && parsed.AddressFamily == AddressFamily.InterNetwork
            ? parsed
            : null;
    }
}
