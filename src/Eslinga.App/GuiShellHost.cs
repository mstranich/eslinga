using Eslinga.Core.Configuration;
using Eslinga.Core.Logging;

namespace Eslinga.App;

/// <summary>
/// Abstraction for the resident desktop shell host (replaced by Avalonia TrayIcon shell in spec 005).
/// </summary>
public interface IGuiShellHost
{
    Task<int> RunAsync(ConfigLoadResult config, IEslingaLogger logger, CancellationToken cancellationToken);
    void NotifyActivate();
}

internal sealed class PlaceholderGuiShellHost : IGuiShellHost
{
    private readonly IEslingaLogger? _fallbackLogger;

    public PlaceholderGuiShellHost(IEslingaLogger? fallbackLogger = null)
    {
        _fallbackLogger = fallbackLogger;
    }

    public async Task<int> RunAsync(ConfigLoadResult config, IEslingaLogger logger, CancellationToken cancellationToken)
    {
        logger.Info(LogChannel.App, "shell", $"eslinga resident host initialized for distribution '{config.Config.DistributionName}'. Waiting for Avalonia tray shell (spec 005).");

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.Info(LogChannel.App, "shell", "eslinga resident host shutting down.");
        }

        return 0;
    }

    public void NotifyActivate()
    {
        _fallbackLogger?.Info(LogChannel.App, "shell", "Activation signal received from secondary instance.");
    }
}
