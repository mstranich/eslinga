using System.Text.RegularExpressions;
using Eslinga.Core.Configuration;
using Eslinga.Core.Processes;

namespace Eslinga.Core.Engine;

public interface ILanExposureBridge
{
    Task OnEngineStartedAsync(EslingaConfig config, string windowsHostAddress, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> StopAndClearAsync(EslingaConfig config, CancellationToken cancellationToken = default);
}

/// <summary>
/// Defensive LAN exposure bridge that cleans up legacy PowerShell <c>netsh</c> portproxy rules,
/// managed firewall rules, and legacy watcher tasks until spec 004 provides the native proxy.
/// </summary>
public sealed partial class DefensiveLanExposureBridge : ILanExposureBridge
{
    private readonly IProcessRunner _processRunner;

    public DefensiveLanExposureBridge(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    [GeneratedRegex(@"^\s*(?<listenAddress>[\d.]+)\s+(?<listenPort>\d+)\s+(?<connectAddress>[\d.]+)\s+(?<connectPort>\d+)\s*$")]
    private static partial Regex PortProxyRowRegex();

    [GeneratedRegex(@"^(?:Rule Name|Nombre de regla)\s*:\s*(?<name>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex FirewallRuleNameRegex();

    public Task OnEngineStartedAsync(EslingaConfig config, string windowsHostAddress, CancellationToken cancellationToken = default)
    {
        // Native TCP/UDP LAN port proxy is scheduled for spec 004.
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<string>> StopAndClearAsync(EslingaConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!string.IsNullOrWhiteSpace(config.LanExposure.TaskName))
        {
            await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "schtasks.exe",
                Arguments = ["/End", "/TN", config.LanExposure.TaskName]
            }, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<(int Port, string Protocol)> managedRules = await GetManagedFirewallPortsAsync(
            config.LanExposure.RuleNamePrefix,
            cancellationToken).ConfigureAwait(false);

        if (managedRules.Count == 0)
        {
            return [];
        }

        List<(string ListenAddress, int ListenPort, string ConnectAddress, int ConnectPort)> portProxies =
            await GetPortProxyEntriesAsync(cancellationToken).ConfigureAwait(false);

        List<string> removed = [];
        foreach ((int port, string protocol) in managedRules)
        {
            if (string.Equals(protocol, "tcp", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var entry in portProxies.Where(e =>
                             e.ListenPort == port &&
                             string.Equals(e.ConnectAddress, "127.0.0.1", StringComparison.Ordinal) &&
                             e.ConnectPort == port))
                {
                    await _processRunner.RunAsync(new ProcessRunRequest
                    {
                        FileName = "netsh.exe",
                        Arguments =
                        [
                            "interface", "portproxy", "delete", "v4tov4",
                            $"listenaddress={entry.ListenAddress}",
                            $"listenport={port}"
                        ]
                    }, cancellationToken).ConfigureAwait(false);
                }
            }

            string ruleName = $"{config.LanExposure.RuleNamePrefix}: {port}/{protocol}";
            await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "netsh.exe",
                Arguments = ["advfirewall", "firewall", "delete", "rule", $"name={ruleName}"]
            }, cancellationToken).ConfigureAwait(false);

            removed.Add($"{port}/{protocol}");
        }

        return removed;
    }

    private async Task<IReadOnlyList<(int Port, string Protocol)>> GetManagedFirewallPortsAsync(
        string ruleNamePrefix,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ruleNamePrefix))
        {
            return [];
        }

        ProcessRunResult result = await _processRunner.RunAsync(new ProcessRunRequest
        {
            FileName = "netsh.exe",
            Arguments = ["advfirewall", "firewall", "show", "rule", "name=all"]
        }, cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return [];
        }

        Regex rulePattern = new(
            "^" + Regex.Escape($"{ruleNamePrefix}: ") + @"(?<port>\d+)/(?<proto>tcp|udp)$",
            RegexOptions.IgnoreCase);

        HashSet<(int Port, string Protocol)> ports = [];
        foreach (string line in result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            Match lineMatch = FirewallRuleNameRegex().Match(line);
            if (!lineMatch.Success)
            {
                continue;
            }

            string name = lineMatch.Groups["name"].Value.Trim();
            Match ruleMatch = rulePattern.Match(name);
            if (ruleMatch.Success && int.TryParse(ruleMatch.Groups["port"].Value, out int port))
            {
                ports.Add((port, ruleMatch.Groups["proto"].Value.ToLowerInvariant()));
            }
        }

        return ports.OrderBy(p => p.Port).ThenBy(p => p.Protocol, StringComparer.Ordinal).ToArray();
    }

    private async Task<List<(string ListenAddress, int ListenPort, string ConnectAddress, int ConnectPort)>> GetPortProxyEntriesAsync(
        CancellationToken cancellationToken)
    {
        ProcessRunResult result = await _processRunner.RunAsync(new ProcessRunRequest
        {
            FileName = "netsh.exe",
            Arguments = ["interface", "portproxy", "show", "v4tov4"]
        }, cancellationToken).ConfigureAwait(false);

        List<(string, int, string, int)> entries = [];
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return entries;
        }

        foreach (string line in result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            Match match = PortProxyRowRegex().Match(line);
            if (match.Success &&
                int.TryParse(match.Groups["listenPort"].Value, out int listenPort) &&
                int.TryParse(match.Groups["connectPort"].Value, out int connectPort))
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
