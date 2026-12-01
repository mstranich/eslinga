using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Networking;

public sealed record ManagedFirewallRule(
    string Name,
    LanPortKey Key,
    int Profiles,
    bool Enabled);

public interface IFirewallManager
{
    string FormatRuleName(string ruleNamePrefix, LanPortKey key);

    Task<IReadOnlyList<ManagedFirewallRule>> GetManagedRulesAsync(
        string ruleNamePrefix,
        CancellationToken cancellationToken = default);

    Task EnsureRuleAsync(
        string ruleNamePrefix,
        LanPortKey key,
        string firewallProfile,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveRuleAsync(
        string ruleNamePrefix,
        LanPortKey key,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LanPortKey>> RemoveAllManagedRulesAsync(
        string ruleNamePrefix,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages Windows Firewall inbound rules via the native trim-safe <c>HNetCfg.FwPolicy2</c> COM API,
/// strictly scoped to rules matching <c>&lt;ruleNamePrefix&gt;: &lt;port&gt;/&lt;tcp|udp&gt;</c>.
/// </summary>
public sealed class FirewallManager : IFirewallManager
{
    public const int ProfileDomain = 1;
    public const int ProfilePrivate = 2;
    public const int ProfilePublic = 4;
    public const int ProfileAll = int.MaxValue;

    private const string RuleDescription = "Managed by Eslinga; removed automatically when the container stops.";
    private readonly IEslingaLogger? _logger;

    public FirewallManager(IEslingaLogger? logger = null)
    {
        _logger = logger;
    }

    public string FormatRuleName(string ruleNamePrefix, LanPortKey key)
        => FormatManagedRuleName(ruleNamePrefix, key);

    public static string FormatManagedRuleName(string ruleNamePrefix, LanPortKey key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleNamePrefix);
        return $"{ruleNamePrefix.Trim()}: {key}";
    }

    public static bool TryParseManagedRuleName(string? ruleName, string ruleNamePrefix, out LanPortKey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(ruleName) || string.IsNullOrWhiteSpace(ruleNamePrefix))
        {
            return false;
        }

        string expectedPrefix = ruleNamePrefix.Trim() + ": ";
        if (!ruleName.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string remainder = ruleName[expectedPrefix.Length..];
        Match match = Regex.Match(remainder, @"^(?<port>\d+)/(?<proto>tcp|udp)$", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535)
        {
            return false;
        }

        if (!LanProtocolExtensions.TryParse(match.Groups["proto"].Value, out LanProtocol protocol))
        {
            return false;
        }

        key = new LanPortKey(port, protocol);
        return true;
    }

    public static int ParseProfileMask(string firewallProfile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(firewallProfile);

        int mask = 0;
        string[] tokens = firewallProfile.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            throw new ArgumentException("Firewall profile cannot be empty.", nameof(firewallProfile));
        }

        foreach (string token in tokens)
        {
            mask |= token.ToLowerInvariant() switch
            {
                "domain" => ProfileDomain,
                "private" => ProfilePrivate,
                "public" => ProfilePublic,
                "any" or "all" => ProfileAll,
                _ => throw new ArgumentException($"Unsupported firewall profile '{token}'.", nameof(firewallProfile))
            };
        }

        return mask == ProfileAll || (mask & ProfileAll) == ProfileAll ? ProfileAll : mask;
    }

    public Task<IReadOnlyList<ManagedFirewallRule>> GetManagedRulesAsync(
        string ruleNamePrefix,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleNamePrefix);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run<IReadOnlyList<ManagedFirewallRule>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FirewallComInterop.ComApartmentScope comScope = FirewallComInterop.EnterComApartment();
            INetFwPolicy2 policy = FirewallComInterop.CreatePolicy2();
            INetFwRules rules = policy.GetRules();
            return EnumerateManagedRules(rules, ruleNamePrefix, cancellationToken);
        }, cancellationToken);
    }

    public Task EnsureRuleAsync(
        string ruleNamePrefix,
        LanPortKey key,
        string firewallProfile,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleNamePrefix);
        int targetProfiles = ParseProfileMask(firewallProfile);
        string ruleName = FormatManagedRuleName(ruleNamePrefix, key);
        string portText = key.Port.ToString(CultureInfo.InvariantCulture);
        int protocolValue = (int)key.Protocol;

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FirewallComInterop.ComApartmentScope comScope = FirewallComInterop.EnterComApartment();
            INetFwPolicy2 policy = FirewallComInterop.CreatePolicy2();
            INetFwRules rules = policy.GetRules();

            int itemHr = rules.Item(ruleName, out INetFwRule? existing);
            if (itemHr == FirewallComInterop.SOk && existing is not null)
            {
                if (IsRuleCompliant(existing, protocolValue, portText, targetProfiles))
                {
                    return;
                }

                RemoveAllByExactName(rules, ruleName);
            }
            else if (itemHr != FirewallComInterop.ErrorFileNotFoundHr)
            {
                Marshal.ThrowExceptionForHR(itemHr);
            }

            INetFwRule rule = FirewallComInterop.CreateRule();
            rule.SetName(ruleName);
            rule.SetDescription(RuleDescription);
            rule.SetDirection(FirewallComInterop.NetFwRuleDirectionIn);
            rule.SetAction(FirewallComInterop.NetFwActionAllow);
            // Protocol MUST be configured before LocalPorts, otherwise Windows Firewall throws E_INVALIDARG.
            rule.SetProtocol(protocolValue);
            rule.SetLocalPorts(portText);
            rule.SetProfiles(targetProfiles);
            rule.SetEnabled(FirewallComInterop.VariantTrue);

            rules.Add(rule);
            _logger?.Info(LogChannel.Expose, "firewall", $"Allowed inbound {key} ({firewallProfile}) via rule '{ruleName}'.");
        }, cancellationToken);
    }

    public Task<bool> RemoveRuleAsync(
        string ruleNamePrefix,
        LanPortKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleNamePrefix);
        string ruleName = FormatManagedRuleName(ruleNamePrefix, key);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FirewallComInterop.ComApartmentScope comScope = FirewallComInterop.EnterComApartment();
            INetFwPolicy2 policy = FirewallComInterop.CreatePolicy2();
            INetFwRules rules = policy.GetRules();

            bool removed = RemoveAllByExactName(rules, ruleName);
            if (removed)
            {
                _logger?.Info(LogChannel.Expose, "firewall", $"Removed managed firewall rule '{ruleName}'.");
            }

            return removed;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<LanPortKey>> RemoveAllManagedRulesAsync(
        string ruleNamePrefix,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleNamePrefix);

        return Task.Run<IReadOnlyList<LanPortKey>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FirewallComInterop.ComApartmentScope comScope = FirewallComInterop.EnterComApartment();
            INetFwPolicy2 policy = FirewallComInterop.CreatePolicy2();
            INetFwRules rules = policy.GetRules();

            IReadOnlyList<ManagedFirewallRule> managed = EnumerateManagedRules(rules, ruleNamePrefix, cancellationToken);
            if (managed.Count == 0)
            {
                return [];
            }

            HashSet<LanPortKey> removedKeys = [];
            HashSet<string> removedNames = new(StringComparer.OrdinalIgnoreCase);

            foreach (ManagedFirewallRule rule in managed)
            {
                if (removedNames.Add(rule.Name))
                {
                    RemoveAllByExactName(rules, rule.Name);
                    _logger?.Info(LogChannel.Expose, "firewall", $"Removed managed firewall rule '{rule.Name}'.");
                }

                removedKeys.Add(rule.Key);
            }

            return [.. removedKeys.Order()];
        }, cancellationToken);
    }

    private static IReadOnlyList<ManagedFirewallRule> EnumerateManagedRules(
        INetFwRules rules,
        string ruleNamePrefix,
        CancellationToken cancellationToken)
    {
        List<ManagedFirewallRule> result = [];
        nint unkPtr = rules.GetNewEnum();
        if (unkPtr == nint.Zero)
        {
            return result;
        }

        IEnumVariant enumerator;
        try
        {
            enumerator = FirewallComInterop.QueryEnumVariant(unkPtr);
        }
        finally
        {
            Marshal.Release(unkPtr);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ComVariant variant = default;
            int hr = enumerator.Next(1, ref variant, out uint fetched);
            try
            {
                if (hr != FirewallComInterop.SOk || fetched == 0)
                {
                    break;
                }

                INetFwRule? rule = FirewallComInterop.TryQueryRuleFromVariant(in variant);
                if (rule is null)
                {
                    continue;
                }

                string name = rule.GetName();
                if (!TryParseManagedRuleName(name, ruleNamePrefix, out LanPortKey key))
                {
                    continue;
                }

                result.Add(new ManagedFirewallRule(
                    Name: name,
                    Key: key,
                    Profiles: rule.GetProfiles(),
                    Enabled: rule.GetEnabled() != FirewallComInterop.VariantFalse));
            }
            finally
            {
                _ = FirewallComInterop.VariantClear(ref variant);
            }
        }

        return [.. result.OrderBy(static r => r.Key)];
    }

    private static bool RemoveAllByExactName(INetFwRules rules, string ruleName)
    {
        bool removedAny = false;
        while (true)
        {
            int hr = rules.Item(ruleName, out INetFwRule? existing);
            if (hr == FirewallComInterop.ErrorFileNotFoundHr || existing is null)
            {
                break;
            }

            if (hr != FirewallComInterop.SOk)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            rules.Remove(ruleName);
            removedAny = true;
        }

        return removedAny;
    }

    private static bool IsRuleCompliant(
        INetFwRule rule,
        int expectedProtocol,
        string expectedLocalPort,
        int expectedProfiles)
    {
        return rule.GetEnabled() != FirewallComInterop.VariantFalse
            && rule.GetDirection() == FirewallComInterop.NetFwRuleDirectionIn
            && rule.GetAction() == FirewallComInterop.NetFwActionAllow
            && rule.GetProtocol() == expectedProtocol
            && string.Equals(rule.GetLocalPorts()?.Trim(), expectedLocalPort, StringComparison.Ordinal)
            && rule.GetProfiles() == expectedProfiles;
    }
}
