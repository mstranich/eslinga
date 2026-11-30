using Eslinga.Core.Configuration;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Security;

namespace Eslinga.App;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0)
        {
            ConsoleHost.TryAttachParentConsole();
            using CancellationTokenSource cliCts = new();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cliCts.Cancel();
            };
            CliDispatcher dispatcher = new();
            return await dispatcher.ExecuteAsync(args, cliCts.Token).ConfigureAwait(false);
        }

        return await RunGuiModeAsync().ConfigureAwait(false);
    }

    private static async Task<int> RunGuiModeAsync()
    {
        using SingleInstanceCoordinator coordinator = new();
        if (!coordinator.IsPrimary)
        {
            try
            {
                IpcResponse response = await coordinator
                    .SendToPrimaryAsync(new IpcMessage("activate"), TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                return response.Ok ? response.ExitCode : 1;
            }
            catch
            {
                return 1;
            }
        }

        ConfigLocations locations = PathResolver.ResolveConfigLocations();
        ConfigStore store = new();
        ConfigLoadResult configResult = store.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);

        using EslingaLogger logger = new([new RotatingFileLogSink(configResult.Paths.Logs)]);
        ElevationService elevationService = new();
        DesktopSessionCheckResult sessionCheck = elevationService.CheckDesktopSessionUserMatch();
        if (sessionCheck.IsMismatch && !string.IsNullOrWhiteSpace(sessionCheck.WarningMessage))
        {
            logger.Warning(LogChannel.App, "security", sessionCheck.WarningMessage);
        }

        using CancellationTokenSource shutdownCts = new();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdownCts.Cancel();
        };

        PlaceholderGuiShellHost shellHost = new(logger);

        coordinator.StartServer((message, _) =>
        {
            if (string.Equals(message.Command, "activate", StringComparison.OrdinalIgnoreCase))
            {
                shellHost.NotifyActivate();
                return Task.FromResult(new IpcResponse(Ok: true, ExitCode: 0, Message: "Activated."));
            }

            if (string.Equals(message.Command, "shutdown", StringComparison.OrdinalIgnoreCase))
            {
                shutdownCts.Cancel();
                return Task.FromResult(new IpcResponse(Ok: true, ExitCode: 0, Message: "Shutting down."));
            }

            return Task.FromResult(new IpcResponse(Ok: false, ExitCode: 1, Message: $"Unknown IPC command '{message.Command}'."));
        });

        int exitCode = await shellHost.RunAsync(configResult, logger, shutdownCts.Token).ConfigureAwait(false);
        await coordinator.StopServerAsync().ConfigureAwait(false);
        return exitCode;
    }
}
