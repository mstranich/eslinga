using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Eslinga.Core.Security;

public sealed record DeElevatedLaunchRequest(
    string FileName,
    string? Arguments = null,
    string? WorkingDirectory = null);

public interface IDeElevatedProcessLauncher
{
    void LaunchUrl(string url);
    void OpenFolder(string folderPath);
    void OpenTerminal(string? workingDirectory = null);
    void LaunchProcess(DeElevatedLaunchRequest request);
}

internal interface IShellTokenProcessStarter
{
    void StartDirect(DeElevatedLaunchRequest request);
    void StartWithShellToken(DeElevatedLaunchRequest request);
}

/// <summary>
/// Launches interactive user resources (URLs, folders, terminals) without elevated administrator privileges
/// by duplicating the desktop shell (<c>explorer.exe</c>) token when running elevated.
/// </summary>
public sealed class DeElevatedProcessLauncher : IDeElevatedProcessLauncher
{
    private readonly IElevationService _elevationService;
    private readonly IShellTokenProcessStarter _starter;

    public DeElevatedProcessLauncher(IElevationService elevationService)
        : this(elevationService, new Win32ShellTokenProcessStarter())
    {
    }

    internal DeElevatedProcessLauncher(IElevationService elevationService, IShellTokenProcessStarter starter)
    {
        _elevationService = elevationService ?? throw new ArgumentNullException(nameof(elevationService));
        _starter = starter ?? throw new ArgumentNullException(nameof(starter));
    }

    public void LaunchUrl(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        string trimmed = url.Trim();
        if (trimmed.Any(static c => char.IsControl(c) || c == '"'))
        {
            throw new ArgumentException("URL contains disallowed control or quote characters.", nameof(url));
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Only absolute http:// or https:// URLs are allowed.", nameof(url));
        }

        string safeUrl = uri.AbsoluteUri;
        if (safeUrl.Any(static c => char.IsControl(c) || c == '"'))
        {
            throw new ArgumentException("URL contains disallowed control or quote characters.", nameof(url));
        }

        string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        LaunchProcess(new DeElevatedLaunchRequest(explorerPath, $"\"{safeUrl}\""));
    }

    public void OpenFolder(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        string fullPath = Path.GetFullPath(folderPath.Trim());

        if (fullPath.Any(static c => char.IsControl(c) || c == '"'))
        {
            throw new ArgumentException("Folder path contains disallowed characters.", nameof(folderPath));
        }

        string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        LaunchProcess(new DeElevatedLaunchRequest(explorerPath, $"\"{fullPath}\""));
    }

    public void OpenTerminal(string? workingDirectory = null)
    {
        string? resolvedDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? null
            : Path.GetFullPath(workingDirectory.Trim());

        string? wtPath = FindExecutableOnPath("wt.exe");
        if (!string.IsNullOrEmpty(wtPath))
        {
            string? args = resolvedDir is not null ? $"-d \"{resolvedDir}\"" : null;
            LaunchProcess(new DeElevatedLaunchRequest(wtPath, args, resolvedDir));
            return;
        }

        string powershellPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");

        LaunchProcess(new DeElevatedLaunchRequest(powershellPath, "-NoExit", resolvedDir));
    }

    public void LaunchProcess(DeElevatedLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FileName);

        if (_elevationService.IsElevated())
        {
            _starter.StartWithShellToken(request);
        }
        else
        {
            _starter.StartDirect(request);
        }
    }

    private static string? FindExecutableOnPath(string fileName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate = Path.Combine(segment, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private sealed class Win32ShellTokenProcessStarter : IShellTokenProcessStarter
    {
        public void StartDirect(DeElevatedLaunchRequest request)
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = request.FileName,
                Arguments = request.Arguments ?? string.Empty,
                UseShellExecute = true
            };

            if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
            {
                startInfo.WorkingDirectory = request.WorkingDirectory;
            }

            using Process? process = Process.Start(startInfo);
        }

        public unsafe void StartWithShellToken(DeElevatedLaunchRequest request)
        {
            EnableIncreaseQuotaPrivilege();

            nint shellHwnd = NativeMethods.GetShellWindow();
            if (shellHwnd == nint.Zero)
            {
                throw new InvalidOperationException("Cannot launch de-elevated process because no desktop shell window (explorer.exe) is active.");
            }

            _ = NativeMethods.GetWindowThreadProcessId(shellHwnd, out uint shellPid);
            if (shellPid == 0)
            {
                throw new InvalidOperationException("Could not resolve desktop shell process ID.");
            }

            nint hShellProcess = nint.Zero;
            nint hShellToken = nint.Zero;
            nint hPrimaryToken = nint.Zero;

            try
            {
                hShellProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, shellPid);
                if (hShellProcess == nint.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to open desktop shell process.");
                }

                if (!NativeMethods.OpenProcessToken(hShellProcess, NativeMethods.TOKEN_DUPLICATE, out hShellToken) || hShellToken == nint.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to open desktop shell process token.");
                }

                uint access = NativeMethods.TOKEN_QUERY | NativeMethods.TOKEN_ASSIGN_PRIMARY | NativeMethods.TOKEN_DUPLICATE;
                if (!NativeMethods.DuplicateTokenEx(
                    hShellToken,
                    access,
                    nint.Zero,
                    NativeMethods.SecurityImpersonation,
                    NativeMethods.TokenPrimary,
                    out hPrimaryToken) || hPrimaryToken == nint.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to duplicate desktop shell primary token.");
                }

                string commandLine = string.IsNullOrWhiteSpace(request.Arguments)
                    ? $"\"{request.FileName}\""
                    : $"\"{request.FileName}\" {request.Arguments}";

                char[] cmdChars = new char[commandLine.Length + 1];
                commandLine.CopyTo(0, cmdChars, 0, commandLine.Length);

                NativeMethods.STARTUPINFOW startupInfo = new()
                {
                    cb = (uint)Marshal.SizeOf<NativeMethods.STARTUPINFOW>()
                };

                fixed (char* pApp = request.FileName)
                fixed (char* pCmd = cmdChars)
                fixed (char* pWorkDir = request.WorkingDirectory)
                {
                    if (!NativeMethods.CreateProcessWithTokenW(
                        hPrimaryToken,
                        dwLogonFlags: 0,
                        pApp,
                        pCmd,
                        dwCreationFlags: 0,
                        nint.Zero,
                        string.IsNullOrWhiteSpace(request.WorkingDirectory) ? null : pWorkDir,
                        in startupInfo,
                        out NativeMethods.PROCESS_INFORMATION processInfo))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (string.Equals(Path.GetFileName(request.FileName), "explorer.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            StartDirect(request);
                            return;
                        }

                        throw new Win32Exception(error, $"CreateProcessWithTokenW failed for '{request.FileName}'.");
                    }

                    if (processInfo.hThread != nint.Zero)
                    {
                        NativeMethods.CloseHandle(processInfo.hThread);
                    }

                    if (processInfo.hProcess != nint.Zero)
                    {
                        NativeMethods.CloseHandle(processInfo.hProcess);
                    }
                }
            }
            finally
            {
                if (hPrimaryToken != nint.Zero)
                {
                    NativeMethods.CloseHandle(hPrimaryToken);
                }

                if (hShellToken != nint.Zero)
                {
                    NativeMethods.CloseHandle(hShellToken);
                }

                if (hShellProcess != nint.Zero)
                {
                    NativeMethods.CloseHandle(hShellProcess);
                }
            }
        }

        private static void EnableIncreaseQuotaPrivilege()
        {
            using System.Security.Principal.WindowsIdentity currentIdentity = System.Security.Principal.WindowsIdentity.GetCurrent();
            nint currentToken = currentIdentity.Token;

            if (!NativeMethods.OpenProcessToken(Process.GetCurrentProcess().Handle, NativeMethods.TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY, out nint hToken))
            {
                return;
            }

            try
            {
                if (!NativeMethods.LookupPrivilegeValueW(null, "SeIncreaseQuotaPrivilege", out NativeMethods.LUID luid))
                {
                    return;
                }

                NativeMethods.TOKEN_PRIVILEGES tp = new()
                {
                    PrivilegeCount = 1,
                    Privileges = new NativeMethods.LUID_AND_ATTRIBUTES
                    {
                        Luid = luid,
                        Attributes = NativeMethods.SE_PRIVILEGE_ENABLED
                    }
                };

                NativeMethods.AdjustTokenPrivileges(hToken, disableAllPrivileges: false, in tp, 0, nint.Zero, nint.Zero);
            }
            finally
            {
                _ = currentToken;
                NativeMethods.CloseHandle(hToken);
            }
        }
    }
}
