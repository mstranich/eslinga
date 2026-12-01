using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Eslinga.Core.Ipc;

/// <summary>
/// Shared helper creating local Windows Named Pipes restricted strictly to the current user SID and Administrators.
/// </summary>
public static class UserPipeSecurity
{
    public static PipeSecurity BuildCurrentUserPipeSecurity()
    {
        PipeSecurity security = new();
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (identity.User is not null)
        {
            security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        SecurityIdentifier adminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.AddAccessRule(new PipeAccessRule(adminsSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    public static NamedPipeServerStream CreateSecuredPipeServer(string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        PipeSecurity security = BuildCurrentUserPipeSecurity();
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

    public static string GetDefaultUserInstanceId()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        string raw = identity.User?.Value ?? identity.Name;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }

    public static (Mutex Mutex, string Name, bool Owns) AcquireUserMutex(string mutexPrefix, string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mutexPrefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);

        string globalName = $@"Global\{mutexPrefix}.{instanceId}";
        try
        {
            Mutex globalMutex = new(initiallyOwned: false, globalName);
            bool owns = TryAcquireMutex(globalMutex);
            return (globalMutex, globalName, owns);
        }
        catch (UnauthorizedAccessException)
        {
            string localName = $@"Local\{mutexPrefix}.{instanceId}";
            Mutex localMutex = new(initiallyOwned: false, localName);
            bool owns = TryAcquireMutex(localMutex);
            return (localMutex, localName, owns);
        }
    }

    private static bool TryAcquireMutex(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }
}
