using Moor.Core.Configuration;
using Moor.Core.Logging;

namespace Moor.App;

/// <summary>
/// Abstraction for the resident desktop shell host (replaced by Avalonia TrayIcon shell in spec 005).
/// </summary>
public interface IGuiShellHost
{
    Task<int> RunAsync(ConfigLoadResult config, IMoorLogger logger, CancellationToken cancellationToken);
    void NotifyActivate();
}

internal sealed class PlaceholderGuiShellHost : IGuiShellHost
{
    private readonly IMoorLogger? _fallbackLogger;

    public PlaceholderGuiShellHost(IMoorLogger? fallbackLogger = null)
    {
        _fallbackLogger = fallbackLogger;
    }

    public async Task<int> RunAsync(ConfigLoadResult config, IMoorLogger logger, CancellationToken cancellationToken)
    {
        logger.Info(LogChannel.App, "shell", $"moor resident host initialized for distribution '{config.Config.DistributionName}'. Waiting for Avalonia tray shell (spec 005).");

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.Info(LogChannel.App, "shell", "moor resident host shutting down.");
        }

        return 0;
    }

    public void NotifyActivate()
    {
        _fallbackLogger?.Info(LogChannel.App, "shell", "Activation signal received from secondary instance.");
    }
}
