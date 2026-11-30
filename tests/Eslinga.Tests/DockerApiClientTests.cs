using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Tests.TestHelpers;
using Xunit;

namespace Eslinga.Tests;

public sealed class DockerApiClientTests : IDisposable
{
    private readonly string _tempDir;

    public DockerApiClientTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"eslinga-docker-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void DockerJsonContext_DeserializesCoreEndpointsWithoutReflection()
    {
        string containersJson = """
            [
              {
                "Id": "abcdef1234567890",
                "Names": ["/jellyfin"],
                "Image": "jellyfin/jellyfin:latest",
                "ImageID": "sha256:111",
                "Command": "/jellyfin/jellyfin",
                "Created": 1732800000,
                "State": "running",
                "Status": "Up 2 hours (healthy)",
                "Ports": [
                  { "IP": "0.0.0.0", "PrivatePort": 8096, "PublicPort": 8096, "Type": "tcp" },
                  { "IP": "127.0.0.1", "PrivatePort": 7359, "PublicPort": 7359, "Type": "udp" }
                ],
                "Labels": {
                  "com.docker.compose.project": "media",
                  "com.docker.compose.service": "jellyfin"
                },
                "Mounts": [
                  { "Type": "bind", "Source": "/mnt/c/media", "Destination": "/media", "Mode": "rw", "RW": true }
                ]
              }
            ]
            """;

        List<DockerContainerSummaryDto>? containers = JsonSerializer.Deserialize(
            containersJson,
            DockerJsonContext.Default.ListDockerContainerSummaryDto);

        Assert.NotNull(containers);
        DockerContainerSummaryDto container = Assert.Single(containers);
        Assert.Equal("jellyfin", container.DisplayName);
        Assert.Equal("media", container.ComposeProject);
        Assert.Equal("jellyfin", container.ComposeService);
        Assert.True(container.IsRunning);
        Assert.Equal(2, container.Ports!.Count);
        Assert.Equal(8096, container.Ports[0].PublicPort);
        Assert.Equal("udp", container.Ports[1].Type);
    }

    [Fact]
    public void DockerStatsCalculator_ComputesCpuMemoryAndNetworkMetrics()
    {
        string statsJson = """
            {
              "read": "2026-11-29T18:00:01Z",
              "preread": "2026-11-29T18:00:00Z",
              "cpu_stats": {
                "cpu_usage": { "total_usage": 2000000000, "percpu_usage": [1000000000, 1000000000] },
                "system_cpu_usage": 20000000000,
                "online_cpus": 4
              },
              "precpu_stats": {
                "cpu_usage": { "total_usage": 1000000000 },
                "system_cpu_usage": 10000000000,
                "online_cpus": 4
              },
              "memory_stats": {
                "usage": 524288000,
                "limit": 1048576000,
                "stats": { "inactive_file": 24288000, "cache": 50000000 }
              },
              "networks": {
                "eth0": { "rx_bytes": 1024, "tx_bytes": 2048 },
                "eth1": { "rx_bytes": 512, "tx_bytes": 256 }
              }
            }
            """;

        DockerStatsDto? dto = JsonSerializer.Deserialize(statsJson, DockerJsonContext.Default.DockerStatsDto);
        Assert.NotNull(dto);

        DockerContainerStatsSample sample = DockerStatsCalculator.Calculate(dto);
        // cpuDelta = 1e9, systemDelta = 10e9, online_cpus = 4 => 40.0%
        Assert.Equal(40.0, sample.CpuPercent);
        // memory = 524288000 - 24288000 = 500000000
        Assert.Equal(500000000UL, sample.MemoryUsageBytes);
        Assert.Equal(1048576000UL, sample.MemoryLimitBytes);
        Assert.Equal(47.68, sample.MemoryPercent);
        Assert.Equal(1536UL, sample.NetworkRxBytes);
        Assert.Equal(2304UL, sample.NetworkTxBytes);
    }

    [Fact]
    public async Task DockerApiClient_GetEngineStatusAndLifecycleActions_WorkAsExpected()
    {
        List<(HttpMethod Method, string PathAndQuery)> requests = [];
        using StubHttpMessageHandler handler = new(request =>
        {
            string pathAndQuery = request.RequestUri!.PathAndQuery;
            requests.Add((request.Method, pathAndQuery));

            return (request.Method.Method, pathAndQuery) switch
            {
                ("GET", "/_ping") => TextResponse(HttpStatusCode.OK, "OK"),
                ("GET", "/version") => JsonResponse(HttpStatusCode.OK, """
                    { "Version": "27.3.1", "ApiVersion": "1.47", "Os": "linux", "Arch": "amd64", "KernelVersion": "6.6.36-microsoft-standard-WSL2" }
                    """),
                ("GET", "/info") => JsonResponse(HttpStatusCode.OK, """
                    { "Containers": 5, "ContainersRunning": 3, "ContainersPaused": 1, "ContainersStopped": 1, "Images": 8, "NCPU": 8, "MemTotal": 17179869184, "DockerRootDir": "/mnt/docker-data/docker" }
                    """),
                ("GET", "/containers/c1/json") => JsonResponse(HttpStatusCode.OK, """
                    { "Id": "c1", "Name": "/web", "State": { "Status": "running", "Running": true, "Health": { "Status": "healthy", "FailingStreak": 0 } } }
                    """),
                ("POST", "/containers/c1/start") => new HttpResponseMessage(HttpStatusCode.NotModified),
                ("POST", "/containers/c1/stop?t=10") => new HttpResponseMessage(HttpStatusCode.NoContent),
                ("POST", "/containers/c1/restart") => new HttpResponseMessage(HttpStatusCode.NoContent),
                ("POST", "/containers/c1/pause") => new HttpResponseMessage(HttpStatusCode.NoContent),
                ("POST", "/containers/c1/unpause") => new HttpResponseMessage(HttpStatusCode.NoContent),
                ("DELETE", "/containers/c1?force=1&v=0") => new HttpResponseMessage(HttpStatusCode.NoContent),
                ("GET", "/containers/missing/json") => JsonResponse(HttpStatusCode.NotFound, """{ "message": "No such container: missing" }"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using DockerApiClient client = new(handler, new Uri("https://127.0.0.1:2376/"));

        DockerEngineStatus status = await client.GetEngineStatusAsync();
        Assert.True(status.IsAvailable);
        Assert.Equal("27.3.1", status.DockerVersion);
        Assert.Equal("1.47", status.ApiVersion);
        Assert.Equal(5, status.ContainersTotal);
        Assert.Equal(3, status.ContainersRunning);
        Assert.Equal(1, status.ContainersPaused);
        Assert.Equal(1, status.ContainersStopped);
        Assert.Equal(8, status.CpuCount);

        DockerContainerInspectDto inspect = await client.InspectContainerAsync("c1");
        Assert.Equal("healthy", inspect.State?.Health?.Status);

        await client.StartContainerAsync("c1"); // 304 NotModified treated as success
        await client.StopContainerAsync("c1", timeoutSeconds: 10);
        await client.RestartContainerAsync("c1");
        await client.PauseContainerAsync("c1");
        await client.UnpauseContainerAsync("c1");
        await client.RemoveContainerAsync("c1", force: true);

        DockerApiException ex = await Assert.ThrowsAsync<DockerApiException>(() => client.InspectContainerAsync("missing"));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Equal("No such container: missing", ex.DockerMessage);
    }

    [Fact]
    public async Task DockerApiClient_GetEngineStatusAsync_WhenDaemonUnreachable_ReturnsUnavailableStatus()
    {
        using StubHttpMessageHandler handler = new(_ => throw new HttpRequestException("Connection refused"));
        using DockerApiClient client = new(handler, new Uri("https://127.0.0.1:2376/"));

        DockerEngineStatus status = await client.GetEngineStatusAsync();

        Assert.False(status.IsAvailable);
        Assert.Contains("Connection refused", status.ErrorMessage);
    }

    [Fact]
    public async Task DockerApiClient_StreamsLogsAndStats()
    {
        byte[] logFrame = BuildLogFrame(DockerLogStreamType.Stdout, "boot ok\n");
        string statsLines = """
            {"read":"2026-11-29T18:00:01Z","preread":"2026-11-29T18:00:00Z","cpu_stats":{"cpu_usage":{"total_usage":200},"system_cpu_usage":1000,"online_cpus":2},"precpu_stats":{"cpu_usage":{"total_usage":100},"system_cpu_usage":500,"online_cpus":2},"memory_stats":{"usage":1000,"limit":2000},"networks":{"eth0":{"rx_bytes":50,"tx_bytes":80}}}
            """;

        using StubHttpMessageHandler handler = new(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/containers/c1/logs")
            {
                HttpResponseMessage response = new(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(logFrame)
                };
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/vnd.docker.multiplexed-stream");
                return response;
            }

            if (request.RequestUri.AbsolutePath == "/containers/c1/stats")
            {
                return TextResponse(HttpStatusCode.OK, statsLines + "\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using DockerApiClient client = new(handler, new Uri("https://127.0.0.1:2376/"));

        List<DockerLogEntry> logs = [];
        await foreach (DockerLogEntry entry in client.StreamContainerLogsAsync("c1", new DockerLogOptions(Follow: false, Tail: 50)))
        {
            logs.Add(entry);
        }

        DockerLogEntry log = Assert.Single(logs);
        Assert.Equal("boot ok", log.Text);

        List<DockerContainerStatsSample> stats = [];
        await foreach (DockerContainerStatsSample sample in client.StreamContainerStatsAsync("c1", stream: false))
        {
            stats.Add(sample);
        }

        DockerContainerStatsSample stat = Assert.Single(stats);
        Assert.Equal(40.0, stat.CpuPercent);
        Assert.Equal(50UL, stat.NetworkRxBytes);
    }

    [Fact]
    public async Task DockerEventStream_ReconnectsWithExponentialBackoffAndCancelsCleanly()
    {
        int pingCalls = 0;
        int streamCalls = 0;
        List<TimeSpan> recordedDelays = [];
        List<DockerConnectionState> states = [];

        using StubHttpMessageHandler handler = new(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/_ping")
            {
                pingCalls++;
                if (pingCalls == 2)
                {
                    throw new HttpRequestException("daemon restarting");
                }

                return TextResponse(HttpStatusCode.OK, "OK");
            }

            if (request.RequestUri.AbsolutePath == "/events")
            {
                streamCalls++;
                if (streamCalls == 1)
                {
                    return TextResponse(HttpStatusCode.OK, """
                        {"Type":"container","Action":"start","time":100,"Actor":{"ID":"abc"}}
                        """);
                }

                return TextResponse(HttpStatusCode.OK, """
                    {"Type":"container","Action":"die","time":200,"Actor":{"ID":"abc"}}
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using DockerApiClient client = new(handler, new Uri("https://127.0.0.1:2376/"));
        DockerEventStream eventStream = new(
            client,
            initialBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromMilliseconds(400),
            delayAsync: (delay, ct) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            });

        eventStream.ConnectionStateChanged += state => states.Add(state);

        using CancellationTokenSource cts = new();
        List<DockerEventDto> received = [];
        await foreach (DockerEventDto evt in eventStream.WatchAsync(cancellationToken: cts.Token))
        {
            received.Add(evt);
            if (received.Count == 2)
            {
                cts.Cancel();
            }
        }

        Assert.Equal(2, received.Count);
        Assert.Equal("start", received[0].Action);
        Assert.Equal("die", received[1].Action);
        Assert.Equal([TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)], recordedDelays);
        Assert.Contains(DockerConnectionState.Connecting, states);
        Assert.Contains(DockerConnectionState.Connected, states);
        Assert.Contains(DockerConnectionState.Reconnecting, states);
        Assert.Equal(DockerConnectionState.Disconnected, eventStream.State);
    }

    [Fact]
    public async Task DockerApiClient_MtlsHandshake_SucceedsWithMatchingCaAndRejectsWrongCa()
    {
        CertificateService certService = new(new WslManager(new MockProcessRunner()), new MockProcessRunner());
        MtlsCertificateBundle validBundle = certService.GenerateBundle(validityDays: 30, keySizeBits: 2048);
        MtlsCertificateBundle wrongBundle = certService.GenerateBundle(validityDays: 30, keySizeBits: 2048);

        string validDir = Path.Combine(_tempDir, "valid-certs");
        Directory.CreateDirectory(validDir);
        await File.WriteAllTextAsync(Path.Combine(validDir, "ca.pem"), validBundle.CaCertPem);
        await File.WriteAllTextAsync(Path.Combine(validDir, "cert.pem"), validBundle.ClientCertPem);
        await File.WriteAllTextAsync(Path.Combine(validDir, "key.pem"), validBundle.ClientKeyPem);

        string wrongCaDir = Path.Combine(_tempDir, "wrong-ca-certs");
        Directory.CreateDirectory(wrongCaDir);
        await File.WriteAllTextAsync(Path.Combine(wrongCaDir, "ca.pem"), wrongBundle.CaCertPem);
        await File.WriteAllTextAsync(Path.Combine(wrongCaDir, "cert.pem"), validBundle.ClientCertPem);
        await File.WriteAllTextAsync(Path.Combine(wrongCaDir, "key.pem"), validBundle.ClientKeyPem);

        using X509Certificate2 serverCa = X509Certificate2.CreateFromPem(validBundle.CaCertPem);
        using X509Certificate2 serverEphemeral = X509Certificate2.CreateFromPem(validBundle.ServerCertPem, validBundle.ServerKeyPem);
        using X509Certificate2 serverCert = X509CertificateLoader.LoadPkcs12(
            serverEphemeral.Export(X509ContentType.Pkcs12),
            password: null,
            keyStorageFlags: X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using CancellationTokenSource serverCts = new(TimeSpan.FromSeconds(15));
        Task serverTask = RunMtlsPingServerAsync(listener, serverCert, serverCa, serverCts.Token);

        DockerClientOptions validOptions = new(
            BaseAddress: new Uri($"https://localhost:{port}/"),
            ClientCertificatesDirectory: validDir,
            RequestTimeout: TimeSpan.FromSeconds(5),
            StreamConnectTimeout: TimeSpan.FromSeconds(5),
            PooledConnectionLifetime: TimeSpan.FromMinutes(1));

        using (DockerApiClient validClient = new(validOptions))
        {
            bool pingOk = await validClient.PingAsync(serverCts.Token);
            Assert.True(pingOk);
        }

        DockerClientOptions wrongCaOptions = validOptions with { ClientCertificatesDirectory = wrongCaDir };
        using (DockerApiClient wrongClient = new(wrongCaOptions))
        {
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => wrongClient.PingAsync(serverCts.Token));
        }

        serverCts.Cancel();
        listener.Stop();
        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private static async Task RunMtlsPingServerAsync(
        TcpListener listener,
        X509Certificate2 serverCert,
        X509Certificate2 expectedCa,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient tcp = await listener.AcceptTcpClientAsync(cancellationToken);
            _ = Task.Run(async () =>
            {
                using TcpClient client = tcp;
                await using SslStream ssl = new(
                    client.GetStream(),
                    leaveInnerStreamOpen: false,
                    userCertificateValidationCallback: (_, cert, _, errors) =>
                        DockerMtlsHandlerFactory.ValidateServerCertificate(expectedCa, cert, errors));

                try
                {
                    await ssl.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = serverCert,
                            ClientCertificateRequired = true,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                        },
                        cancellationToken);

                    byte[] buffer = new byte[1024];
                    _ = await ssl.ReadAsync(buffer, cancellationToken);
                    byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                    await ssl.WriteAsync(response, cancellationToken);
                    await ssl.FlushAsync(cancellationToken);
                }
                catch
                {
                    // Expected on negative mTLS handshake tests.
                }
            }, cancellationToken);
        }
    }

    private static byte[] BuildLogFrame(DockerLogStreamType stream, string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        byte[] frame = new byte[8 + data.Length];
        frame[0] = (byte)stream;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), (uint)data.Length);
        data.CopyTo(frame, 8);
        return frame;
    }

    private static HttpResponseMessage TextResponse(HttpStatusCode statusCode, string text)
        => new(statusCode)
        {
            Content = new StringContent(text, Encoding.UTF8, "text/plain")
        };

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
        => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(handler(request));
        }
    }
}
