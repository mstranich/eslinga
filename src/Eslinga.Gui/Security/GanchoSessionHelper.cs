using Eslinga.Core.Ipc;

namespace Eslinga.Gui.Security;

public sealed record GanchoEnsureResult(
    bool IsReady,
    string? ErrorMessage = null,
    bool WasCancelled = false);

/// <summary>
/// Shared helper ensuring <c>eslinga-gancho.exe</c> is running with UAC elevation before executing privileged commands.
/// </summary>
public static class GanchoSessionHelper
{
    public static async Task<GanchoEnsureResult> EnsureGanchoAvailableAsync(
        IGanchoIpcClient? ganchoClient,
        IElevationRelauncher? elevationRelauncher,
        string? configPath,
        string cancelledMessage,
        string failedMessage,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (ganchoClient is null)
        {
            return new GanchoEnsureResult(false, failedMessage);
        }

        if (await ganchoClient.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            return new GanchoEnsureResult(true);
        }

        if (elevationRelauncher is null)
        {
            return new GanchoEnsureResult(false, failedMessage);
        }

        ElevationRelaunchResult launch = elevationRelauncher.TryLaunchGanchoElevated(configPath);
        if (launch.Status == ElevationRelaunchStatus.Cancelled)
        {
            return new GanchoEnsureResult(false, cancelledMessage, WasCancelled: true);
        }

        if (launch.Status != ElevationRelaunchStatus.Launched)
        {
            string message = string.IsNullOrWhiteSpace(launch.ErrorMessage) ? failedMessage : launch.ErrorMessage;
            return new GanchoEnsureResult(false, message);
        }

        TimeSpan maxWait = timeout ?? TimeSpan.FromSeconds(15);
        DateTimeOffset deadline = DateTimeOffset.UtcNow + maxWait;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            if (await ganchoClient.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            {
                return new GanchoEnsureResult(true);
            }
        }

        return new GanchoEnsureResult(false, failedMessage);
    }
}
