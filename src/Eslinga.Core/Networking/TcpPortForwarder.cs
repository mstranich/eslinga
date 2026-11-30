using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Networking;

/// <summary>
/// Asynchronous native TCP port forwarder listening on the Windows LAN IPv4 address
/// and relaying bidirectional traffic to a loopback target port inside WSL.
/// </summary>
public sealed class TcpPortForwarder : IPortForwarder
{
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);
    private const int DefaultBufferSize = 32 * 1024;

    private readonly IEslingaLogger? _logger;
    private readonly TimeSpan _connectTimeout;
    private readonly int _bufferSize;
    private readonly ConcurrentDictionary<long, (Socket Client, Socket Upstream)> _activeConnections = new();
    private readonly Lock _stateGate = new();

    private Socket? _listenerSocket;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;
    private long _nextConnectionId;
    private bool _running;
    private bool _disposed;

    public TcpPortForwarder(
        IPAddress listenAddress,
        int listenPort,
        IPAddress targetAddress,
        int targetPort,
        IEslingaLogger? logger = null,
        TimeSpan? connectTimeout = null,
        int bufferSize = DefaultBufferSize)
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

        if (bufferSize < 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferSize), "Buffer size must be at least 1024 bytes.");
        }

        ListenAddress = listenAddress;
        ListenPort = listenPort;
        TargetAddress = targetAddress;
        TargetPort = targetPort;
        _logger = logger;
        _connectTimeout = connectTimeout ?? DefaultConnectTimeout;
        _bufferSize = bufferSize;
    }

    public IPAddress ListenAddress { get; }
    public int ListenPort { get; }
    public LanProtocol Protocol => LanProtocol.Tcp;
    public IPAddress TargetAddress { get; }
    public int TargetPort { get; }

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
                listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    ExclusiveAddressUse = true
                };
                listener.Bind(new IPEndPoint(ListenAddress, ListenPort));
                listener.Listen(backlog: 128);

                cts = new CancellationTokenSource();
                _listenerSocket = listener;
                _cts = cts;
                _running = true;
                _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);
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
        Task? acceptTask;

        lock (_stateGate)
        {
            if (!_running)
            {
                return;
            }

            _running = false;
            listener = _listenerSocket;
            cts = _cts;
            acceptTask = _acceptLoopTask;
            _listenerSocket = null;
            _cts = null;
            _acceptLoopTask = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        SafeCloseSocket(listener);

        foreach (long id in _activeConnections.Keys)
        {
            if (_activeConnections.TryRemove(id, out (Socket Client, Socket Upstream) pair))
            {
                SafeCloseSocket(pair.Client);
                SafeCloseSocket(pair.Upstream);
            }
        }

        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Listener socket was already closed; don't block shutdown indefinitely.
            }
            catch (OperationCanceledException)
            {
                // Expected during cancellation.
            }
            catch (Exception ex)
            {
                _logger?.Debug(LogChannel.Expose, "tcp-proxy", $"TCP accept loop ended during stop ({ListenAddress}:{ListenPort}): {ex.Message}");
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

    private async Task AcceptLoopAsync(Socket listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket clientSocket;
            try
            {
                clientSocket = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.Warning(LogChannel.Expose, "tcp-proxy", $"TCP accept error on {ListenAddress}:{ListenPort}: {ex.Message}");
                break;
            }

            _ = HandleClientAsync(clientSocket, cancellationToken);
        }
    }

    private async Task HandleClientAsync(Socket clientSocket, CancellationToken cancellationToken)
    {
        Socket? upstreamSocket = null;
        long connectionId = Interlocked.Increment(ref _nextConnectionId);

        try
        {
            clientSocket.NoDelay = true;

            upstreamSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            if (!_activeConnections.TryAdd(connectionId, (clientSocket, upstreamSocket)))
            {
                SafeCloseSocket(upstreamSocket);
                SafeCloseSocket(clientSocket);
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_connectTimeout > TimeSpan.Zero && _connectTimeout != Timeout.InfiniteTimeSpan)
            {
                connectCts.CancelAfter(_connectTimeout);
            }

            await upstreamSocket.ConnectAsync(new IPEndPoint(TargetAddress, TargetPort), connectCts.Token)
                .ConfigureAwait(false);

            Task c2u = PumpAsync(clientSocket, upstreamSocket, cancellationToken);
            Task u2c = PumpAsync(upstreamSocket, clientSocket, cancellationToken);
            await Task.WhenAll(c2u, u2c).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown or connect timeout.
        }
        catch (ObjectDisposedException)
        {
            // Socket closed during shutdown.
        }
        catch (SocketException ex)
        {
            _logger?.Debug(LogChannel.Expose, "tcp-proxy", $"TCP relay socket closed ({ListenAddress}:{ListenPort} -> {TargetAddress}:{TargetPort}): {ex.SocketErrorCode}");
        }
        catch (Exception ex)
        {
            _logger?.Debug(LogChannel.Expose, "tcp-proxy", $"TCP relay error ({ListenAddress}:{ListenPort}): {ex.Message}");
        }
        finally
        {
            _activeConnections.TryRemove(connectionId, out _);
            SafeCloseSocket(clientSocket);
            SafeCloseSocket(upstreamSocket);
        }
    }

    private async Task PumpAsync(Socket source, Socket destination, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(_bufferSize);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int bytesRead = await source.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    try
                    {
                        destination.Shutdown(SocketShutdown.Send);
                    }
                    catch (SocketException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    break;
                }

                ReadOnlyMemory<byte> payload = buffer.AsMemory(0, bytesRead);
                while (!payload.IsEmpty)
                {
                    int sent = await destination.SendAsync(payload, SocketFlags.None, cancellationToken)
                        .ConfigureAwait(false);
                    if (sent <= 0)
                    {
                        return;
                    }

                    payload = payload[sent..];
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void SafeCloseSocket(Socket? socket)
    {
        if (socket is null)
        {
            return;
        }

        try
        {
            socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
