using System.Collections.Frozen;
using System.Net;

namespace Eslinga.Core.Networking;

public enum PortBindScope
{
    Lan,
    Local
}

public readonly record struct ResolvedPortEndpoint(
    PortBindScope Scope,
    string Host,
    string HostPort);

/// <summary>
/// Resolves container port bind scope (Local loopback vs LAN) and filters TCP ports
/// that represent non-HTTP or browser-blocked protocols so the UI does not launch broken links.
/// </summary>
public static class PortEndpointClassifier
{
    private static readonly FrozenSet<int> BrowserUnsafePublicPorts = FrozenSet.ToFrozenSet(
    [
        1, 7, 9, 11, 13, 15, 17, 19, 20, 21, 22, 23, 25, 37, 42, 43, 53, 69,
        77, 79, 87, 95, 101, 102, 103, 104, 109, 110, 111, 113, 115, 117, 119,
        123, 135, 137, 139, 143, 161, 179, 389, 427, 465, 512, 513, 514, 515,
        526, 530, 531, 532, 540, 548, 554, 556, 563, 587, 601, 636, 989, 990,
        993, 995, 1719, 1720, 1723, 2049, 3659, 4045, 5060, 5061, 6000, 6566,
        6665, 6666, 6667, 6668, 6669, 6697, 10080
    ]);

    private static readonly FrozenSet<int> KnownNonHttpServicePorts = FrozenSet.ToFrozenSet(
    [
        // Infrastructure, remote access, mail, directory, and file transfer
        20, 21, 22, 23, 25, 43, 53, 67, 68, 69, 110, 111, 119, 123, 135, 137,
        138, 139, 143, 161, 162, 179, 389, 445, 465, 514, 515, 587, 636, 873,
        990, 993, 995, 1080, 1194, 1812, 1813, 2049,
        // Databases, caches, message brokers, and remote desktop
        1433, 1434, 1521, 1883, 2181, 3306, 33060, 3389, 3690, 4369, 5222,
        5269, 5432, 5671, 5672, 6379, 8883, 9042, 9092, 9100, 11211, 27017,
        27018, 27019,
        // Docker daemon
        2375, 2376, 2377,
        // P2P, BitTorrent, and binary protocols
        22000, 25565, 51413, 51820
    ]);

    public static ResolvedPortEndpoint ResolveEndpoint(string? rawHostIp, int publicPort, string? lanAddress)
    {
        string trimmed = rawHostIp?.Trim() ?? string.Empty;
        string unbracketed = trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 2
            ? trimmed[1..^1]
            : trimmed;

        PortBindScope scope;
        string host;

        if (string.IsNullOrEmpty(unbracketed) || unbracketed is "0.0.0.0" or "::")
        {
            scope = PortBindScope.Lan;
            host = !string.IsNullOrWhiteSpace(lanAddress) ? lanAddress.Trim() : "127.0.0.1";
        }
        else if (string.Equals(unbracketed, "localhost", StringComparison.OrdinalIgnoreCase) ||
                 unbracketed is "127.0.0.1" or "::1" ||
                 (IPAddress.TryParse(unbracketed, out IPAddress? ip) && IPAddress.IsLoopback(ip)))
        {
            scope = PortBindScope.Local;
            host = "127.0.0.1";
        }
        else
        {
            scope = PortBindScope.Lan;
            host = unbracketed.Contains(':') ? $"[{unbracketed}]" : unbracketed;
        }

        return new ResolvedPortEndpoint(scope, host, $"{host}:{publicPort}");
    }

    public static bool IsHttpBrowserCandidate(int privatePort, int publicPort, string? protocol)
    {
        if (publicPort is < 1 or > 65535)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(protocol) &&
            !string.Equals(protocol.Trim(), "tcp", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (BrowserUnsafePublicPorts.Contains(publicPort))
        {
            return false;
        }

        if (IsKnownNonHttpServicePort(privatePort) || IsKnownNonHttpServicePort(publicPort))
        {
            return false;
        }

        return true;
    }

    private static bool IsKnownNonHttpServicePort(int port)
        => port is (>= 5900 and <= 5909) or (>= 6881 and <= 6889) || KnownNonHttpServicePorts.Contains(port);
}
