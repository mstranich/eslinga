using System.Globalization;
using System.Text.RegularExpressions;
using Eslinga.Core.Configuration;
using Eslinga.Core.Logging;
using Eslinga.Core.Processes;

namespace Eslinga.Core.Networking;

public interface ILegacyLanCleanup
{
    Task<IReadOnlyList<string>> CleanupAsync(
        LanExposureConfig config,
        bool includeAlternateKnownPrefixes = true,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Defensively removes residual PowerShell <c>expose.ps1</c> artifacts:
/// legacy scheduled watcher task, <c>netsh interface portproxy</c> entries targeting <c>127.0.0.1</c>,
/// and managed Windows Firewall rules under known prefixes.
/// </summary>
public sealed partial class LegacyLanCleanup : ILegacyLanCleanup
{
    private const string LegacyPrefix = "bwd LAN";
    private const string LegacyEslingaPrefix = "Eslinga LAN";
    private const string EslingaExposurePrefix = "Eslinga - LAN exposure";

    private readonly IProcessRunner _processRunner;
    private readonly IFirewallManager _firewallManager;
    private readonly IEslingaLogger? _logger;

    public LegacyLanCleanup(
        IProcessRunner processRunner,
        IFirewallManager firewallManager,
        IEslingaLogger? logger = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _firewallManager = firewallManager ?? throw new ArgumentNullException(nameof(firewallManager));
        _logger = logger;
    }

    [GeneratedRegex(@"^\s*(?<listenAddress>[\d.]+)\s+(?<listenPort>\d+)\s+(?<connectAddress>[\d.]+)\s+(?<connectPort>\d+)\s*$")]
    private static partial Regex PortProxyRowRegex();

    public async Task<IReadOnlyList<string>> CleanupAsync(
        LanExposureConfig config,
        bool includeAlternateKnownPrefixes = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!string.IsNullOrWhiteSpace(config.TaskName))
        {
            await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "schtasks.exe",
                Arguments = ["/End", "/TN", config.TaskName]
            }, cancellationToken).ConfigureAwait(false);
        }

        List<string> prefixes = GetPrefixesToClean(config.RuleNamePrefix, includeAlternateKnownPrefixes);
        HashSet<LanPortKey> removedKeys = [];
        HashSet<int> managedTcpPorts = [];

        foreach (string prefix in prefixes)
        {
            IReadOnlyList<ManagedFirewallRule> rules = await _firewallManager
                .GetManagedRulesAsync(prefix, cancellationToken)
                .ConfigureAwait(false);

            foreach (ManagedFirewallRule rule in rules)
            {
                if (rule.Key.Protocol == LanProtocol.Tcp)
                {
                    managedTcpPorts.Add(rule.Key.Port);
                }
            }
        }

        IReadOnlyList<(string ListenAddress, int ListenPort, string ConnectAddress, int ConnectPort)> portProxies =
            await GetPortProxyEntriesAsync(cancellationToken).ConfigureAwait(false);

        foreach (var entry in portProxies)
        {
            bool isWslLoopbackRelay =
                string.Equals(entry.ConnectAddress, "127.0.0.1", StringComparison.Ordinal) &&
                entry.ListenPort == entry.ConnectPort &&
                managedTcpPorts.Contains(entry.ListenPort);

            if (!isWslLoopbackRelay)
            {
                continue;
            }

            await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "netsh.exe",
                Arguments =
                [
                    "interface", "portproxy", "delete", "v4tov4",
                    $"listenaddress={entry.ListenAddress}",
                    $"listenport={entry.ListenPort.ToString(CultureInfo.InvariantCulture)}"
                ]
            }, cancellationToken).ConfigureAwait(false);

            _logger?.Info(
                LogChannel.Expose,
                "legacy-cleanup",
                $"Removed legacy netsh portproxy {entry.ListenAddress}:{entry.ListenPort} -> 127.0.0.1:{entry.ConnectPort}.");

            removedKeys.Add(new LanPortKey(entry.ListenPort, LanProtocol.Tcp));
        }

        foreach (string prefix in prefixes)
        {
            IReadOnlyList<LanPortKey> removedFirewallKeys = await _firewallManager
                .RemoveAllManagedRulesAsync(prefix, cancellationToken)
                .ConfigureAwait(false);

            foreach (LanPortKey key in removedFirewallKeys)
            {
                removedKeys.Add(key);
            }
        }

        return [.. removedKeys.Order().Select(static k => k.ToString())];
    }

    internal static List<string> GetPrefixesToClean(string? configuredPrefix, bool includeAlternateKnownPrefixes)
    {
        List<string> prefixes = [];
        if (!string.IsNullOrWhiteSpace(configuredPrefix))
        {
            prefixes.Add(configuredPrefix.Trim());
        }

        if (includeAlternateKnownPrefixes)
        {
            foreach (string knownPrefix in new[] { LegacyPrefix, LegacyEslingaPrefix, EslingaExposurePrefix })
            {
                if (!prefixes.Contains(knownPrefix, StringComparer.OrdinalIgnoreCase))
                {
                    prefixes.Add(knownPrefix);
                }
            }
        }

        return prefixes;
    }

    private async Task<IReadOnlyList<(string ListenAddress, int ListenPort, string ConnectAddress, int ConnectPort)>> GetPortProxyEntriesAsync(
        CancellationToken cancellationToken)
    {
        ProcessRunResult result = await _processRunner.RunAsync(new ProcessRunRequest
        {
            FileName = "netsh.exe",
            Arguments = ["interface", "portproxy", "show", "v4tov4"]
        }, cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return [];
        }

        List<(string, int, string, int)> entries = [];
        foreach (string line in result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            Match match = PortProxyRowRegex().Match(line);
            if (match.Success &&
                int.TryParse(match.Groups["listenPort"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int listenPort) &&
                int.TryParse(match.Groups["connectPort"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int connectPort))
            {
                entries.Add((
                    match.Groups["listenAddress"].Value,
                    listenPort,
                    match.Groups["connectAddress"].Value,
                    connectPort));
            }
        }

        return entries;
    }
}
