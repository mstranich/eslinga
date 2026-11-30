using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Eslinga.Core.Configuration;

namespace Eslinga.Core.Ipc;

/// <summary>
/// Coordinates per-user single-instance enforcement via a named <see cref="Mutex"/> and
/// a user-ACL protected local named pipe for forwarding activation or CLI requests.
/// </summary>
public sealed class SingleInstanceCoordinator : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Mutex _mutex;
    private readonly bool _ownsMutex;
    private readonly CancellationTokenSource _serverCts = new();
    private Task? _serverTask;
    private bool _disposed;

    public string InstanceId { get; }
    public string MutexName { get; }
    public string PipeName { get; }
    public bool IsPrimary => _ownsMutex;

    public SingleInstanceCoordinator(string? instanceId = null)
    {
        InstanceId = string.IsNullOrWhiteSpace(instanceId) ? GetDefaultUserInstanceId() : instanceId.Trim();
        PipeName = $"eslinga-ipc-{InstanceId}";

        (Mutex mutex, string mutexName, bool owns) = AcquireMutex(InstanceId);
        _mutex = mutex;
        MutexName = mutexName;
        _ownsMutex = owns;
    }

    public void StartServer(Func<IpcMessage, CancellationToken, Task<IpcResponse>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!IsPrimary)
        {
            throw new InvalidOperationException("Only the primary instance can start the IPC server.");
        }

        if (_serverTask is not null)
        {
            throw new InvalidOperationException("IPC server has already been started.");
        }

        _serverTask = Task.Run(() => RunServerLoopAsync(handler, _serverCts.Token));
    }

    public async Task<IpcResponse> SendToPrimaryAsync(
        IpcMessage message,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(_disposed, this);

        int timeoutMs = (int)Math.Clamp((timeout ?? TimeSpan.FromSeconds(5)).TotalMilliseconds, 100, int.MaxValue);

        await using NamedPipeClientStream client = new(
            ".",
            PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        await client.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);

        using StreamReader reader = new(client, Utf8NoBom, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        await using StreamWriter writer = new(client, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

        string payload = JsonSerializer.Serialize(message, CompactEslingaJsonContext.Default.IpcMessage);
        await writer.WriteLineAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

        string? responseLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(responseLine))
        {
            return new IpcResponse(Ok: false, ExitCode: 1, Message: "Primary instance closed IPC connection without a response.");
        }

        return JsonSerializer.Deserialize(responseLine, CompactEslingaJsonContext.Default.IpcResponse)
            ?? new IpcResponse(Ok: false, ExitCode: 1, Message: "Failed to parse IPC response.");
    }

    public async Task StopServerAsync()
    {
        if (_serverTask is null)
        {
            return;
        }

        await _serverCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _serverTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        finally
        {
            _serverTask = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _serverCts.Cancel();

        try
        {
            _serverTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown races.
        }

        _serverCts.Dispose();

        if (_ownsMutex)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released.
            }
        }

        _mutex.Dispose();
    }

    private async Task RunServerLoopAsync(
        Func<IpcMessage, CancellationToken, Task<IpcResponse>> handler,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateSecuredPipeServer(PipeName);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                await HandleClientAsync(server, handler, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Brief pause before recreating listener on transient pipe error.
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
        Func<IpcMessage, CancellationToken, Task<IpcResponse>> handler,
        CancellationToken cancellationToken)
    {
        using StreamReader reader = new(server, Utf8NoBom, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        await using StreamWriter writer = new(server, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

        string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        IpcResponse response;
        if (string.IsNullOrWhiteSpace(line))
        {
            response = new IpcResponse(Ok: false, ExitCode: 1, Message: "Empty IPC payload.");
        }
        else
        {
            IpcMessage? message = JsonSerializer.Deserialize(line, CompactEslingaJsonContext.Default.IpcMessage);
            if (message is null)
            {
                response = new IpcResponse(Ok: false, ExitCode: 1, Message: "Invalid IPC message JSON.");
            }
            else
            {
                response = await handler(message, cancellationToken).ConfigureAwait(false);
            }
        }

        string serialized = JsonSerializer.Serialize(response, CompactEslingaJsonContext.Default.IpcResponse);
        await writer.WriteLineAsync(serialized.AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static NamedPipeServerStream CreateSecuredPipeServer(string pipeName)
    {
        PipeSecurity security = new();
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (identity.User is not null)
        {
            security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        SecurityIdentifier adminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.AddAccessRule(new PipeAccessRule(adminsSid, PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            security);
    }

    private static (Mutex Mutex, string Name, bool Owns) AcquireMutex(string instanceId)
    {
        string globalName = $@"Global\Eslinga.SingleInstance.{instanceId}";
        try
        {
            Mutex globalMutex = new(initiallyOwned: false, globalName);
            bool owns = TryAcquire(globalMutex);
            return (globalMutex, globalName, owns);
        }
        catch (UnauthorizedAccessException)
        {
            string localName = $@"Local\Eslinga.SingleInstance.{instanceId}";
            Mutex localMutex = new(initiallyOwned: false, localName);
            bool owns = TryAcquire(localMutex);
            return (localMutex, localName, owns);
        }
    }

    private static bool TryAcquire(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // Previous primary exited abnormally; ownership is now transferred to us.
            return true;
        }
    }

    private static string GetDefaultUserInstanceId()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        string raw = identity.User?.Value ?? identity.Name;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }
}
