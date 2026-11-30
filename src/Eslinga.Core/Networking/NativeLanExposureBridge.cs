using Eslinga.Core.Configuration;
using Eslinga.Core.Engine;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Networking;

/// <summary>
/// Engine lifecycle bridge backed by <see cref="ILegacyLanCleanup"/> and an optional resident <see cref="ILanExposureCoordinator"/>.
/// Ensures legacy <c>netsh</c> portproxies are cleared on startup and all active proxies/rules are removed on stop/uninstall.
/// </summary>
public sealed class NativeLanExposureBridge : ILanExposureBridge
{
    private readonly ILegacyLanCleanup _legacyCleanup;
    private readonly ILanExposureCoordinator? _coordinator;
    private readonly IEslingaLogger? _logger;

    public NativeLanExposureBridge(
        ILegacyLanCleanup legacyCleanup,
        ILanExposureCoordinator? coordinator = null,
        IEslingaLogger? logger = null)
    {
        _legacyCleanup = legacyCleanup ?? throw new ArgumentNullException(nameof(legacyCleanup));
        _coordinator = coordinator;
        _logger = logger;
    }

    public async Task OnEngineStartedAsync(
        EslingaConfig config,
        string windowsHostAddress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        await _legacyCleanup
            .CleanupAsync(config.LanExposure, includeAlternateKnownPrefixes: true, cancellationToken)
            .ConfigureAwait(false);

        if (_coordinator is not null && config.LanExposure.Enabled)
        {
            await _coordinator.ReconcileOnceAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (config.LanExposure.Enabled)
        {
            _logger?.Info(
                LogChannel.Expose,
                "lifecycle",
                $"Engine ready on {windowsHostAddress}; run 'eslinga expose' or the tray app to publish TCP/UDP ports on the LAN.");
        }
    }

    public async Task<IReadOnlyList<string>> StopAndClearAsync(
        EslingaConfig config,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        List<string> removed = [];
        if (_coordinator is not null)
        {
            IReadOnlyList<string> coordinatorCleared = await _coordinator
                .ClearAsync(cancellationToken)
                .ConfigureAwait(false);
            removed.AddRange(coordinatorCleared);
        }

        IReadOnlyList<string> legacyCleared = await _legacyCleanup
            .CleanupAsync(config.LanExposure, includeAlternateKnownPrefixes: true, cancellationToken)
            .ConfigureAwait(false);

        foreach (string item in legacyCleared)
        {
            if (!removed.Contains(item, StringComparer.OrdinalIgnoreCase))
            {
                removed.Add(item);
            }
        }

        return removed;
    }
}
