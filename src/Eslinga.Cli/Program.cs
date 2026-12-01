using System.Diagnostics;
using Eslinga.Core.Ipc;

namespace Eslinga.Cli;

internal static class Program
{
    public static int Main(string[] args)
    {
        CliParseResult parsed = CliParser.Parse(args);
        if (parsed.Mode == CliMode.Gui)
        {
            return LaunchGuiProcess(parsed.Options);
        }

        using CancellationTokenSource cliCts = new();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cliCts.Cancel();
        };

        CliDispatcher dispatcher = new(ganchoClient: new GanchoIpcClient());
        return dispatcher.ExecuteAsync(args, cliCts.Token).GetAwaiter().GetResult();
    }

    internal static int LaunchGuiProcess(CliOptions options)
    {
        string guiExePath = ResolveGuiExecutablePath();
        if (!File.Exists(guiExePath))
        {
            Console.Error.WriteLine($"ERROR: Could not find GUI executable '{guiExePath}'.");
            return 1;
        }

        List<string> guiArgs = BuildGuiForwardArguments(options);
        ProcessStartInfo startInfo = new()
        {
            FileName = guiExePath,
            WorkingDirectory = Path.GetDirectoryName(guiExePath) ?? AppContext.BaseDirectory,
            UseShellExecute = true
        };

        foreach (string arg in guiArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using Process? started = Process.Start(startInfo);
        if (started is null)
        {
            Console.Error.WriteLine("ERROR: Failed to launch eslinga-gui.exe.");
            return 1;
        }

        return 0;
    }

    internal static List<string> BuildGuiForwardArguments(CliOptions options)
    {
        List<string> args = [];
        if (options.Tray)
        {
            args.Add("--tray");
        }

        if (!string.IsNullOrWhiteSpace(options.ConfigPath))
        {
            args.Add("--config");
            args.Add(options.ConfigPath);
        }

        return args;
    }

    internal static string ResolveGuiExecutablePath()
    {
        string? processDir = !string.IsNullOrWhiteSpace(Environment.ProcessPath)
            ? Path.GetDirectoryName(Environment.ProcessPath)
            : null;
        string baseDir = !string.IsNullOrWhiteSpace(processDir) ? processDir : AppContext.BaseDirectory;
        return Path.GetFullPath(Path.Combine(baseDir, "eslinga-gui.exe"));
    }
}
