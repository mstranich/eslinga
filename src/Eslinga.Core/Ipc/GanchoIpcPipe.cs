using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Eslinga.Core.Configuration;

namespace Eslinga.Core.Ipc;

public interface IGanchoIpcClient
{
    string PipeName { get; }
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);
    Task<GanchoResponse> SendAsync(
        GanchoRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Client for communicating with the elevated <c>eslinga-gancho.exe</c> daemon over a user-ACL Named Pipe.
/// </summary>
public sealed class GanchoIpcClient : IGanchoIpcClient
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string PipeName { get; }

    public GanchoIpcClient(string? pipeName = null)
    {
        PipeName = string.IsNullOrWhiteSpace(pipeName)
            ? GetDefaultPipeName()
            : pipeName.Trim();
    }

    public static string GetDefaultPipeName(string? instanceId = null)
    {
        string id = string.IsNullOrWhiteSpace(instanceId)
            ? UserPipeSecurity.GetDefaultUserInstanceId()
            : instanceId.Trim();
        return $"eslinga-gancho-{id}";
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            GanchoResponse response = await SendAsync(
                new GanchoRequest(GanchoCommands.Status),
                timeout: TimeSpan.FromMilliseconds(600),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return response.Ok;
        }
        catch
        {
            return false;
        }
    }

    public async Task<GanchoResponse> SendAsync(
        GanchoRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        int connectTimeoutMs = (int)Math.Clamp((timeout ?? TimeSpan.FromSeconds(5)).TotalMilliseconds, 100, int.MaxValue);

        await using NamedPipeClientStream client = new(
            ".",
            PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        await client.ConnectAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);

        using StreamReader reader = new(client, Utf8NoBom, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        await using StreamWriter writer = new(client, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

        string payload = JsonSerializer.Serialize(request, CompactEslingaJsonContext.Default.GanchoRequest);
        await writer.WriteLineAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

        string? responseLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(responseLine))
        {
            return new GanchoResponse(Ok: false, ExitCode: 1, Message: "Gancho closed the IPC connection without responding.");
        }

        return JsonSerializer.Deserialize(responseLine, CompactEslingaJsonContext.Default.GanchoResponse)
            ?? new GanchoResponse(Ok: false, ExitCode: 1, Message: "Failed to parse Gancho IPC response.");
    }
}

/// <summary>
/// Named Pipe server hosted by <c>eslinga-gancho.exe</c> enforcing user-SID ACLs and a strict typed command allowlist.
/// </summary>
public sealed class GanchoIpcServer : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly CancellationTokenSource _cts = new();
    private Task? _listenTask;
    private bool _disposed;

    public string PipeName { get; }

    public GanchoIpcServer(string? pipeName = null)
    {
        PipeName = string.IsNullOrWhiteSpace(pipeName)
            ? GanchoIpcClient.GetDefaultPipeName()
            : pipeName.Trim();
    }

    public void Start(Func<GanchoRequest, CancellationToken, Task<GanchoResponse>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_listenTask is not null)
        {
            throw new InvalidOperationException("Gancho IPC server is already running.");
        }

        _listenTask = Task.Run(() => ListenLoopAsync(handler, _cts.Token));
    }

    public async Task StopAsync()
    {
        if (_listenTask is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _listenTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            _listenTask = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        try
        {
            _listenTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown races.
        }

        _cts.Dispose();
    }

    private async Task ListenLoopAsync(
        Func<GanchoRequest, CancellationToken, Task<GanchoResponse>> handler,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = UserPipeSecurity.CreateSecuredPipeServer(PipeName);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                NamedPipeServerStream connectedPipe = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(connectedPipe, handler, cancellationToken), CancellationToken.None);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (server is not null)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task HandleClientAsync(
        NamedPipeServerStream server,
        Func<GanchoRequest, CancellationToken, Task<GanchoResponse>> handler,
        CancellationToken cancellationToken)
    {
        await using (server)
        {
            try
            {
                using StreamReader reader = new(server, Utf8NoBom, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                await using StreamWriter writer = new(server, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                GanchoResponse response;

                if (string.IsNullOrWhiteSpace(line))
                {
                    response = new GanchoResponse(Ok: false, ExitCode: 400, Message: "Empty Gancho IPC request.");
                }
                else
                {
                    GanchoRequest? request = null;
                    try
                    {
                        request = JsonSerializer.Deserialize(line, CompactEslingaJsonContext.Default.GanchoRequest);
                    }
                    catch (JsonException)
                    {
                        request = null;
                    }

                    if (request is null)
                    {
                        response = new GanchoResponse(Ok: false, ExitCode: 400, Message: "Invalid Gancho IPC JSON.");
                    }
                    else if (!GanchoCommands.IsAllowed(request.Command))
                    {
                        response = new GanchoResponse(Ok: false, ExitCode: 403, Message: $"Command '{request.Command}' is not allowed.");
                    }
                    else
                    {
                        response = await handler(request, cancellationToken).ConfigureAwait(false);
                    }
                }

                string serialized = JsonSerializer.Serialize(response, CompactEslingaJsonContext.Default.GanchoResponse);
                await writer.WriteLineAsync(serialized.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Server shutting down.
            }
            catch
            {
                // Client disconnected prematurely.
            }
        }
    }
}
