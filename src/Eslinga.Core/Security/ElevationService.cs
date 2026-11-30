using System.Security;
using System.Security.Principal;

namespace Eslinga.Core.Security;

public sealed record UserIdentityInfo(
    string AccountName,
    string? Sid,
    bool IsElevated,
    bool IsLocalSystem);

public sealed record DesktopSessionCheckResult(
    bool IsMismatch,
    string? CurrentUser,
    string? DesktopUser,
    string? WarningMessage);

public interface IElevationService
{
    bool IsElevated();
    UserIdentityInfo GetCurrentUser();
    DesktopSessionCheckResult CheckDesktopSessionUserMatch();
}

/// <summary>
/// Inspects Windows UAC elevation state and verifies whether the current process user matches the desktop shell user.
/// </summary>
public sealed class ElevationService : IElevationService
{
    private readonly Func<UserIdentityInfo?> _desktopShellUserProvider;

    public ElevationService()
        : this(GetDesktopShellUserFromExplorer)
    {
    }

    internal ElevationService(Func<UserIdentityInfo?> desktopShellUserProvider)
    {
        _desktopShellUserProvider = desktopShellUserProvider;
    }

    public bool IsElevated()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        WindowsPrincipal principal = new(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public UserIdentityInfo GetCurrentUser()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        WindowsPrincipal principal = new(identity);
        string? sid = identity.User?.Value;
        bool isSystem = string.Equals(sid, "S-1-5-18", StringComparison.OrdinalIgnoreCase);

        return new UserIdentityInfo(
            AccountName: identity.Name,
            Sid: sid,
            IsElevated: principal.IsInRole(WindowsBuiltInRole.Administrator),
            IsLocalSystem: isSystem);
    }

    public DesktopSessionCheckResult CheckDesktopSessionUserMatch()
    {
        UserIdentityInfo current = GetCurrentUser();

        if (current.IsLocalSystem)
        {
            return new DesktopSessionCheckResult(
                IsMismatch: true,
                CurrentUser: current.AccountName,
                DesktopUser: null,
                WarningMessage: "Process is running as LocalSystem. WSL 2 distributions belong to the interactive user profile and will not be accessible.");
        }

        UserIdentityInfo? desktopUser = _desktopShellUserProvider();
        if (desktopUser is null || string.IsNullOrEmpty(desktopUser.Sid) || string.IsNullOrEmpty(current.Sid))
        {
            return new DesktopSessionCheckResult(
                IsMismatch: false,
                CurrentUser: current.AccountName,
                DesktopUser: desktopUser?.AccountName,
                WarningMessage: null);
        }

        if (!string.Equals(current.Sid, desktopUser.Sid, StringComparison.OrdinalIgnoreCase))
        {
            return new DesktopSessionCheckResult(
                IsMismatch: true,
                CurrentUser: current.AccountName,
                DesktopUser: desktopUser.AccountName,
                WarningMessage: $"Elevated process runs as '{current.AccountName}', which differs from desktop session user '{desktopUser.AccountName}'. WSL distributions belong to the profile executing the process.");
        }

        return new DesktopSessionCheckResult(
            IsMismatch: false,
            CurrentUser: current.AccountName,
            DesktopUser: desktopUser.AccountName,
            WarningMessage: null);
    }

    internal static UserIdentityInfo? GetDesktopShellUserFromExplorer()
    {
        nint shellHwnd = NativeMethods.GetShellWindow();
        if (shellHwnd == nint.Zero)
        {
            return null;
        }

        _ = NativeMethods.GetWindowThreadProcessId(shellHwnd, out uint shellPid);
        if (shellPid == 0)
        {
            return null;
        }

        nint hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, shellPid);
        if (hProcess == nint.Zero)
        {
            return null;
        }

        nint hToken = nint.Zero;
        try
        {
            if (!NativeMethods.OpenProcessToken(hProcess, NativeMethods.TOKEN_QUERY, out hToken) || hToken == nint.Zero)
            {
                return null;
            }

            using WindowsIdentity identity = new(hToken);
            string? sid = identity.User?.Value;
            return new UserIdentityInfo(
                AccountName: identity.Name,
                Sid: sid,
                IsElevated: false,
                IsLocalSystem: string.Equals(sid, "S-1-5-18", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (hToken != nint.Zero)
            {
                NativeMethods.CloseHandle(hToken);
            }

            NativeMethods.CloseHandle(hProcess);
        }
    }
}
