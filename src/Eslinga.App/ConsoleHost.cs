using System.Runtime.InteropServices;

namespace Eslinga.App;

/// <summary>
/// Detaches the console window when Eslinga enters resident GUI tray mode.
/// </summary>
internal static partial class ConsoleHost
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();

    public static void DetachConsoleForGui()
    {
        _ = FreeConsole();
    }
}
