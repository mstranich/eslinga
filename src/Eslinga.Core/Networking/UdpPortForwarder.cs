using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Networking;

/// <summary>
/// Asynchronous native UDP port forwarder with per-client endpoint session NAT table,
/// bidirectional datagram forwarding, and periodic idle-session TTL cleanup.
/// </summary>
public sealed class UdpPortForwarder : IPortForwarder
{
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private const int MaxUdpDatagramBytes = 65535;
    private static readonly TimeSpan DefaultSessionTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultMaxCleanupInterval = TimeSpan.FromSeconds(15);
    private const int DefaultMaxSessions = 4096;

    private readonly IEslingaLogger? _logger;
    private readonly TimeSpan _sessionTtl;
    private readonly TimeSpan _cleanupInterval;
    private readonly int _maxSessions;
    private readonly TimeProvider _timeProvider;
    private readonly IPEndPoint _targetEndPoint;
    private readonly ConcurrentDictionary<IPEndPoint, UdpSession> _sessions = new();
    private readonly Lock _stateGate = new();

    private Socket? _listenerSocket;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoopTask;
    private Task? _cleanupLoopTask;
    private bool _running;
    private bool _disposed;

    public UdpPortForwarder(
        IPAddress listenAddress,
        int listenPort,
        IPAddress targetAddress,
        int targetPort,
        IEslingaLogger? logger = null,
        TimeSpan? sessionTtl = null,
        TimeSpan? cleanupInterval = null,
        int maxSessions = DefaultMaxSessions,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(listenAddress);
        ArgumentNullException.ThrowIfNull(targetAddress);
        if (listenAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("Listen address must be an IPv4 address.", nameof(listenAddress));
        }

        if (targetAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("Target address must be an IPv4 address.", nameof(targetAddress));
        }

        if (listenPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(listenPort), "Listen port must be between 1 and 65535.");
        }

        if (targetPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(targetPort), "Target port must be between 1 and 65535.");
        }

        if (maxSessions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSessions), "Max sessions must be positive.");
        }

        _sessionTtl = sessionTtl ?? DefaultSessionTtl;
        if (_sessionTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionTtl), "Session TTL must be positive.");
        }

        if (cleanupInterval.HasValue)
        {
            if (cleanupInterval.Value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(cleanupInterval), "Cleanup interval must be positive.");
            }

            _cleanupInterval = cleanupInterval.Value;
        }
        else
        {
            _cleanupInterval = _sessionTtl < TimeSpan.FromSeconds(30)
                ? TimeSpan.FromMilliseconds(Math.Max(25, _sessionTtl.TotalMilliseconds / 2.0))
                : DefaultMaxCleanupInterval;
        }

        ListenAddress = listenAddress;
        ListenPort = listenPort;
        TargetAddress = targetAddress;
        TargetPort = targetPort;
        _targetEndPoint = new IPEndPoint(targetAddress, targetPort);
        _logger = logger;
        _maxSessions = maxSessions;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public IPAddress ListenAddress { get; }
    public int ListenPort { get; }
    public LanProtocol Protocol => LanProtocol.Udp;
    public IPAddress TargetAddress { get; }
    public int TargetPort { get; }
    public int ActiveSessionCount => _sessions.Count;

    public bool IsRunning
    {
        get
        {
            lock (_stateGate)
            {
                return _running;
            }
        }
    }

    public void Start()
    {
        Socket? listener = null;
        CancellationTokenSource? cts = null;

        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running)
            {
                return;
            }

            try
            {
                listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                {
                    ExclusiveAddressUse = true
                };
                DisableUdpConnReset(listener);
                listener.Bind(new IPEndPoint(ListenAddress, ListenPort));

                cts = new CancellationTokenSource();
                _listenerSocket = listener;
                _cts = cts;
                _running = true;
                _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(listener, cts.Token), CancellationToken.None);
                _cleanupLoopTask = Task.Run(() => CleanupLoopAsync(cts.Token), CancellationToken.None);
            }
            catch
            {
                _running = false;
                _listenerSocket = null;
                _cts = null;
                cts?.Dispose();
                listener?.Dispose();
                throw;
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Socket? listener;
        CancellationTokenSource? cts;
        Task? receiveTask;
        Task? cleanupTask;

        lock (_stateGate)
        {
            if (!_running)
            {
                return;
            }

            _running = false;
            listener = _listenerSocket;
            cts = _cts;
            receiveTask = _receiveLoopTask;
            cleanupTask = _cleanupLoopTask;
            _listenerSocket = null;
            _cts = null;
            _receiveLoopTask = null;
            _cleanupLoopTask = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        SafeDisposeSocket(listener);

        foreach (IPEndPoint key in _sessions.Keys)
        {
            if (_sessions.TryRemove(key, out UdpSession? session))
            {
                session.Dispose();
            }
        }

        Task[] tasks = [.. new[] { receiveTask, cleanupTask }.Where(static t => t is not null).Cast<Task>()];
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Listener and session sockets were already disposed.
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                _logger?.Debug(LogChannel.Expose, "udp-proxy", $"UDP loop ended during stop ({ListenAddress}:{ListenPort}): {ex.Message}");
            }
        }

        cts?.Dispose();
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
    }

    private async Task ReceiveLoopAsync(Socket listener, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxUdpDatagramBytes);
        EndPoint remoteTemplate = new IPEndPoint(IPAddress.Any, 0);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SocketReceiveFromResult result;
                try
                {
                    result = await listener.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, remoteTemplate, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                {
                    continue;
                }
                catch (SocketException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger?.Warning(LogChannel.Expose, "udp-proxy", $"UDP receive error on {ListenAddress}:{ListenPort}: {ex.Message}");
                    break;
                }

                if (result.RemoteEndPoint is not IPEndPoint clientEndPoint)
                {
                    continue;
                }

                IPEndPoint clientKey = new(clientEndPoint.Address, clientEndPoint.Port);
                UdpSession? session = GetOrCreateSession(clientKey, listener, cancellationToken);
                if (session is null)
                {
                    continue;
                }

                session.Touch(_timeProvider.GetTimestamp());
                try
                {
                    await session.UpstreamSocket.SendToAsync(
                        buffer.AsMemory(0, result.ReceivedBytes),
                        SocketFlags.None,
                        _targetEndPoint,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    RemoveSession(clientKey, session);
                }
                catch (SocketException ex)
                {
                    _logger?.Debug(LogChannel.Expose, "udp-proxy", $"UDP upstream send error ({ListenAddress}:{ListenPort}): {ex.SocketErrorCode}");
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private UdpSession? GetOrCreateSession(IPEndPoint clientKey, Socket listener, CancellationToken forwarderToken)
    {
        if (_sessions.TryGetValue(clientKey, out UdpSession? existing))
        {
            return existing;
        }

        if (_sessions.Count >= _maxSessions)
        {
            EvictOldestSession();
        }

        Socket upstream = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            DisableUdpConnReset(upstream);
            IPAddress bindAddr = IPAddress.IsLoopback(TargetAddress) ? IPAddress.Loopback : IPAddress.Any;
            upstream.Bind(new IPEndPoint(bindAddr, 0));

            UdpSession created = new(clientKey, upstream, _timeProvider.GetTimestamp(), forwarderToken);
            if (_sessions.TryAdd(clientKey, created))
            {
                created.StartReplyLoop(listener, () => RemoveSession(clientKey, created), _timeProvider, _logger);
                return created;
            }

            created.Dispose();
            return _sessions.TryGetValue(clientKey, out UdpSession? raceWinner) ? raceWinner : null;
        }
        catch (Exception ex)
        {
            SafeDisposeSocket(upstream);
            _logger?.Debug(LogChannel.Expose, "udp-proxy", $"Failed creating UDP session for {clientKey}: {ex.Message}");
            return null;
        }
    }

    private void EvictOldestSession()
    {
        IPEndPoint? oldestKey = null;
        long oldestTicks = long.MaxValue;

        foreach (KeyValuePair<IPEndPoint, UdpSession> entry in _sessions)
        {
            long ticks = entry.Value.LastActivityTicks;
            if (ticks < oldestTicks)
            {
                oldestTicks = ticks;
                oldestKey = entry.Key;
            }
        }

        if (oldestKey is not null && _sessions.TryRemove(oldestKey, out UdpSession? evicted))
        {
            evicted.Dispose();
        }
    }

    private void RemoveSession(IPEndPoint key, UdpSession expected)
    {
        if (_sessions.TryRemove(new KeyValuePair<IPEndPoint, UdpSession>(key, expected)))
        {
            expected.Dispose();
        }
    }

    private async Task CleanupLoopAsync(CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(_cleanupInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                long now = _timeProvider.GetTimestamp();
                foreach (KeyValuePair<IPEndPoint, UdpSession> entry in _sessions)
                {
                    TimeSpan idle = _timeProvider.GetElapsedTime(entry.Value.LastActivityTicks, now);
                    if (idle >= _sessionTtl && _sessions.TryRemove(new KeyValuePair<IPEndPoint, UdpSession>(entry.Key, entry.Value)))
                    {
                        entry.Value.Dispose();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected on shutdown.
        }
    }

    private static void DisableUdpConnReset(Socket socket)
    {
        try
        {
            socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
        }
        catch (SocketException)
        {
            // Non-Windows or unsupported socket state; safe to ignore.
        }
        catch (PlatformNotSupportedException)
        {
        }
    }

    private static void SafeDisposeSocket(Socket? socket)
    {
        if (socket is null)
        {
            return;
        }

        try
        {
            socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed class UdpSession : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private long _lastActivityTicks;
        private int _disposed;

        public UdpSession(
            IPEndPoint clientEndPoint,
            Socket upstreamSocket,
            long initialTicks,
            CancellationToken parentToken)
        {
            ClientEndPoint = clientEndPoint;
            UpstreamSocket = upstreamSocket;
            _lastActivityTicks = initialTicks;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        }

        public IPEndPoint ClientEndPoint { get; }
        public Socket UpstreamSocket { get; }
        public long LastActivityTicks => Interlocked.Read(ref _lastActivityTicks);

        public void Touch(long timestampTicks)
            => Interlocked.Exchange(ref _lastActivityTicks, timestampTicks);

        public void StartReplyLoop(
            Socket listenerSocket,
            Action onEnded,
            TimeProvider timeProvider,
            IEslingaLogger? logger)
        {
            _ = Task.Run(async () =>
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxUdpDatagramBytes);
                EndPoint anyEndPoint = new IPEndPoint(IPAddress.Any, 0);
                CancellationToken ct = _cts.Token;

                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        SocketReceiveFromResult result = await UpstreamSocket
                            .ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, anyEndPoint, ct)
                            .ConfigureAwait(false);

                        Touch(timeProvider.GetTimestamp());
                        await listenerSocket.SendToAsync(
                            buffer.AsMemory(0, result.ReceivedBytes),
                            SocketFlags.None,
                            ClientEndPoint,
                            ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (SocketException ex)
                {
                    logger?.Debug(LogChannel.Expose, "udp-proxy", $"UDP reply loop ended for {ClientEndPoint}: {ex.SocketErrorCode}");
                }
                catch (Exception ex)
                {
                    logger?.Debug(LogChannel.Expose, "udp-proxy", $"UDP reply loop error for {ClientEndPoint}: {ex.Message}");
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    onEnded();
                }
            }, CancellationToken.None);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            SafeDisposeSocket(UpstreamSocket);
            _cts.Dispose();
        }
    }
}
