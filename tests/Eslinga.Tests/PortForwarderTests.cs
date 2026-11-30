using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Eslinga.Core.Networking;
using Xunit;

namespace Eslinga.Tests;

public sealed class PortForwarderTests
{
    [Fact]
    public async Task TcpPortForwarder_ForwardsBidirectionalTrafficAndStopsCleanly()
    {
        using CancellationTokenSource testCts = new(TimeSpan.FromSeconds(10));
        using TcpListener backend = new(IPAddress.Loopback, 0);
        backend.Start();
        int backendPort = ((IPEndPoint)backend.LocalEndpoint).Port;

        Task backendTask = Task.Run(async () =>
        {
            while (!testCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await backend.AcceptTcpClientAsync(testCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    using (NetworkStream stream = client.GetStream())
                    {
                        byte[] buffer = new byte[8192];
                        int read;
                        while ((read = await stream.ReadAsync(buffer, testCts.Token)) > 0)
                        {
                            await stream.WriteAsync(buffer.AsMemory(0, read), testCts.Token);
                        }
                    }
                }, testCts.Token);
            }
        }, testCts.Token);

        int listenPort = GetFreeLoopbackPort(ProtocolType.Tcp);
        await using TcpPortForwarder forwarder = new(IPAddress.Loopback, listenPort, IPAddress.Loopback, backendPort);
        forwarder.Start();
        Assert.True(forwarder.IsRunning);

        byte[] payload = new byte[96 * 1024];
        Random.Shared.NextBytes(payload);

        using (TcpClient client1 = new())
        using (TcpClient client2 = new())
        {
            await client1.ConnectAsync(IPAddress.Loopback, listenPort, testCts.Token);
            await client2.ConnectAsync(IPAddress.Loopback, listenPort, testCts.Token);

            // Client 1: large multi-buffer payload with half-close write shutdown.
            NetworkStream stream1 = client1.GetStream();
            await stream1.WriteAsync(payload, testCts.Token);
            client1.Client.Shutdown(SocketShutdown.Send);

            byte[] echoed1 = await ReadExactAsync(stream1, payload.Length, testCts.Token);
            Assert.Equal(payload, echoed1);

            // Client 2: concurrent small message.
            NetworkStream stream2 = client2.GetStream();
            byte[] small = "hello-eslinga-tcp"u8.ToArray();
            await stream2.WriteAsync(small, testCts.Token);
            byte[] echoed2 = await ReadExactAsync(stream2, small.Length, testCts.Token);
            Assert.Equal(small, echoed2);
        }

        Stopwatch stopSw = Stopwatch.StartNew();
        await forwarder.StopAsync(testCts.Token);
        stopSw.Stop();

        Assert.False(forwarder.IsRunning);
        Assert.True(stopSw.Elapsed < TimeSpan.FromSeconds(2), $"StopAsync took {stopSw.Elapsed}");

        // Port must be released immediately after StopAsync.
        using TcpListener rebind = new(IPAddress.Loopback, listenPort);
        rebind.Start();
        rebind.Stop();

        testCts.Cancel();
        backend.Stop();
        try
        {
            await backendTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task TcpPortForwarder_ThrowsAddressAlreadyInUse_WhenPortOccupied()
    {
        using Socket occupier = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ExclusiveAddressUse = true
        };
        occupier.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        occupier.Listen(1);
        int occupiedPort = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        await using TcpPortForwarder forwarder = new(IPAddress.Loopback, occupiedPort, IPAddress.Loopback, occupiedPort + 1);
        SocketException ex = Assert.Throws<SocketException>(() => forwarder.Start());
        Assert.Equal(SocketError.AddressAlreadyInUse, ex.SocketErrorCode);
        Assert.False(forwarder.IsRunning);
    }

    [Fact]
    public async Task UdpPortForwarder_ForwardsConcurrentSessionsAndExpiresIdleSessions()
    {
        using CancellationTokenSource testCts = new(TimeSpan.FromSeconds(10));
        using UdpClient backend = new(new IPEndPoint(IPAddress.Loopback, 0));
        int backendPort = ((IPEndPoint)backend.Client.LocalEndPoint!).Port;

        Task backendTask = Task.Run(async () =>
        {
            while (!testCts.IsCancellationRequested)
            {
                try
                {
                    UdpReceiveResult received = await backend.ReceiveAsync(testCts.Token);
                    string text = Encoding.UTF8.GetString(received.Buffer);
                    byte[] reply = Encoding.UTF8.GetBytes($"echo:{text}");
                    await backend.SendAsync(reply, received.RemoteEndPoint, testCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }, testCts.Token);

        int listenPort = GetFreeLoopbackPort(ProtocolType.Udp);
        await using UdpPortForwarder forwarder = new(
            IPAddress.Loopback,
            listenPort,
            IPAddress.Loopback,
            backendPort,
            sessionTtl: TimeSpan.FromMilliseconds(150),
            cleanupInterval: TimeSpan.FromMilliseconds(30));

        forwarder.Start();
        Assert.True(forwarder.IsRunning);

        using (UdpClient clientA = new(new IPEndPoint(IPAddress.Loopback, 0)))
        using (UdpClient clientB = new(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            IPEndPoint forwarderEp = new(IPAddress.Loopback, listenPort);

            await clientA.SendAsync("alpha-51413"u8.ToArray(), forwarderEp, testCts.Token);
            await clientB.SendAsync("beta-51413"u8.ToArray(), forwarderEp, testCts.Token);

            UdpReceiveResult replyA = await clientA.ReceiveAsync(testCts.Token);
            UdpReceiveResult replyB = await clientB.ReceiveAsync(testCts.Token);

            Assert.Equal("echo:alpha-51413", Encoding.UTF8.GetString(replyA.Buffer));
            Assert.Equal("echo:beta-51413", Encoding.UTF8.GetString(replyB.Buffer));
            Assert.Equal(2, forwarder.ActiveSessionCount);
        }

        // Wait for idle session TTL cleanup.
        Stopwatch ttlWait = Stopwatch.StartNew();
        while (forwarder.ActiveSessionCount > 0 && ttlWait.Elapsed < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(30, testCts.Token);
        }

        Assert.Equal(0, forwarder.ActiveSessionCount);

        Stopwatch stopSw = Stopwatch.StartNew();
        await forwarder.StopAsync(testCts.Token);
        stopSw.Stop();

        Assert.False(forwarder.IsRunning);
        Assert.True(stopSw.Elapsed < TimeSpan.FromSeconds(2), $"StopAsync took {stopSw.Elapsed}");

        using UdpClient rebind = new(new IPEndPoint(IPAddress.Loopback, listenPort));

        testCts.Cancel();
        backend.Dispose();
        try
        {
            await backendTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task UdpPortForwarder_ThrowsAddressAlreadyInUse_WhenPortOccupied()
    {
        using Socket occupier = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            ExclusiveAddressUse = true
        };
        occupier.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int occupiedPort = ((IPEndPoint)occupier.LocalEndPoint!).Port;

        await using UdpPortForwarder forwarder = new(IPAddress.Loopback, occupiedPort, IPAddress.Loopback, occupiedPort + 1);
        SocketException ex = Assert.Throws<SocketException>(() => forwarder.Start());
        Assert.Equal(SocketError.AddressAlreadyInUse, ex.SocketErrorCode);
        Assert.False(forwarder.IsRunning);
    }

    private static int GetFreeLoopbackPort(ProtocolType protocol)
    {
        SocketType socketType = protocol == ProtocolType.Tcp ? SocketType.Stream : SocketType.Dgram;
        using Socket socket = new(AddressFamily.InterNetwork, socketType, protocol);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int count, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken);
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        Assert.Equal(count, offset);
        return buffer;
    }
}
