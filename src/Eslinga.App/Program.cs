using Eslinga.Core.Configuration;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Security;

namespace Eslinga.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (TryExtractGuiStartupArgs(args, out string? elevatedAction, out string? guiConfigPath, out bool startInTray))
        {
            ConsoleHost.DetachConsoleForGui();
            return RunGuiMode(elevatedAction, guiConfigPath, startInTray);
        }

        using CancellationTokenSource cliCts = new();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cliCts.Cancel();
        };

        CliDispatcher dispatcher = new();
        return dispatcher.ExecuteAsync(args, cliCts.Token).GetAwaiter().GetResult();
    }

    internal static bool TryExtractGuiStartupArgs(
        string[] args,
        out string? elevatedAction,
        out string? configPath,
        out bool startInTray)
    {
        elevatedAction = null;
        configPath = null;
        startInTray = false;

        if (args.Length == 0)
        {
            return true;
        }

        bool sawGuiCommand = false;
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (string.Equals(token, "gui", StringComparison.OrdinalIgnoreCase))
            {
                sawGuiCommand = true;
                continue;
            }

            if (string.Equals(token, "--tray", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "-Tray", StringComparison.OrdinalIgnoreCase))
            {
                startInTray = true;
                continue;
            }

            if (string.Equals(token, "--elevated-action", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                elevatedAction = args[++i];
                continue;
            }

            if ((string.Equals(token, "--config", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(token, "-Config", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
            {
                configPath = args[++i];
                continue;
            }

            return false;
        }

        return sawGuiCommand || startInTray || !string.IsNullOrWhiteSpace(elevatedAction);
    }

    private static int RunGuiMode(string? elevatedAction, string? explicitConfigPath, bool startInTray)
    {
        SingleInstanceCoordinator coordinator = AcquirePrimaryCoordinatorOrHandOff(elevatedAction);
        if (!coordinator.IsPrimary)
        {
            try
            {
                IpcResponse response = coordinator
                    .SendToPrimaryAsync(new IpcMessage("activate"), TimeSpan.FromSeconds(5))
                    .GetAwaiter()
                    .GetResult();
                coordinator.Dispose();
                return response.Ok ? response.ExitCode : 1;
            }
            catch
            {
                coordinator.Dispose();
                return 1;
            }
        }

        using (coordinator)
        {
            ConfigLocations locations = PathResolver.ResolveConfigLocations(explicitConfigPath);
            ConfigStore store = new();
            ConfigLoadResult configResult = store.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);

            using EslingaLogger logger = new([new RotatingFileLogSink(configResult.Paths.Logs)]);
            ElevationService elevationService = new();
            DesktopSessionCheckResult sessionCheck = elevationService.CheckDesktopSessionUserMatch();
            if (sessionCheck.IsMismatch && !string.IsNullOrWhiteSpace(sessionCheck.WarningMessage))
            {
                logger.Warning(LogChannel.App, "security", sessionCheck.WarningMessage);
            }

            AvaloniaGuiShellHost shellHost = new(configResult, logger, elevationService, elevatedAction, startInTray);

            coordinator.StartServer((message, _) =>
            {
                if (string.Equals(message.Command, "activate", StringComparison.OrdinalIgnoreCase))
                {
                    shellHost.NotifyActivate();
                    return Task.FromResult(new IpcResponse(Ok: true, ExitCode: 0, Message: "Activated."));
                }

                if (string.Equals(message.Command, "shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    shellHost.RequestShutdown();
                    return Task.FromResult(new IpcResponse(Ok: true, ExitCode: 0, Message: "Shutting down."));
                }

                return Task.FromResult(new IpcResponse(Ok: false, ExitCode: 1, Message: $"Unknown IPC command '{message.Command}'."));
            });

            int exitCode = shellHost.Run();
            coordinator.StopServerAsync().GetAwaiter().GetResult();
            return exitCode;
        }
    }

    private static SingleInstanceCoordinator AcquirePrimaryCoordinatorOrHandOff(string? elevatedAction)
    {
        SingleInstanceCoordinator coordinator = new();
        if (coordinator.IsPrimary || string.IsNullOrWhiteSpace(elevatedAction))
        {
            return coordinator;
        }

        try
        {
            coordinator.SendToPrimaryAsync(new IpcMessage("shutdown"), TimeSpan.FromSeconds(3))
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Previous instance may already be closing.
        }

        coordinator.Dispose();

        for (int attempt = 0; attempt < 20; attempt++)
        {
            Thread.Sleep(150);
            SingleInstanceCoordinator next = new();
            if (next.IsPrimary)
            {
                return next;
            }

            next.Dispose();
        }

        return new SingleInstanceCoordinator();
    }
}
