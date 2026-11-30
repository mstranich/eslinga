using System.Runtime.InteropServices;

namespace Eslinga.App;

/// <summary>
/// Attaches to the parent console in CLI mode for a WinExe application while preserving redirected streams.
/// </summary>
internal static partial class ConsoleHost
{
    private const uint AttachParentProcess = uint.MaxValue;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(uint dwProcessId);

    public static bool TryAttachParentConsole()
    {
        if (Console.IsOutputRedirected && Console.IsErrorRedirected)
        {
            return false;
        }

        return AttachConsole(AttachParentProcess);
    }
}
