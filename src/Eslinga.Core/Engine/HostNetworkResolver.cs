using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Eslinga.Core.Engine;

public interface IHostNetworkResolver
{
    Task<string> ResolveWindowsHostAddressAsync(string distributionName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves the active Windows IPv4 address reachable from containers (<c>host-gateway-ips</c>).
/// </summary>
public sealed class HostNetworkResolver : IHostNetworkResolver
{
    private readonly IWslManager _wsl;
    private readonly Func<string?> _localIpv4Provider;

    public HostNetworkResolver(IWslManager wsl)
        : this(wsl, GetPrimaryWindowsIpv4Address)
    {
    }

    internal HostNetworkResolver(IWslManager wsl, Func<string?> localIpv4Provider)
    {
        _wsl = wsl ?? throw new ArgumentNullException(nameof(wsl));
        _localIpv4Provider = localIpv4Provider ?? throw new ArgumentNullException(nameof(localIpv4Provider));
    }

    public async Task<string> ResolveWindowsHostAddressAsync(string distributionName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);

        string? localAddress = _localIpv4Provider();
        if (IsValidIpv4(localAddress))
        {
            return localAddress!;
        }

        string gateway = await _wsl.RunCommandOutputAsync(
            distributionName,
            "ip -4 route show default | awk 'NR == 1 { print $3 }'",
            allowFailure: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (IsValidIpv4(gateway))
        {
            return gateway.Trim();
        }

        throw new InvalidOperationException("Could not determine an IPv4 address for Windows reachable from the containers.");
    }

    public static bool IsValidIpv4(string? address)
    {
        return !string.IsNullOrWhiteSpace(address)
            && IPAddress.TryParse(address.Trim(), out IPAddress? parsed)
            && parsed.AddressFamily == AddressFamily.InterNetwork;
    }

    internal static string? GetPrimaryWindowsIpv4Address()
    {
        var candidates = new List<(int Score, IPAddress Address)>();

        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties props = nic.GetIPProperties();
            if (props.GatewayAddresses.All(g => g.Address.AddressFamily != AddressFamily.InterNetwork))
            {
                continue;
            }

            IPv4InterfaceProperties? ipv4Props = null;
            try
            {
                ipv4Props = props.GetIPv4Properties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            int indexScore = ipv4Props?.Index ?? int.MaxValue;
            foreach (UnicastIPAddressInformation unicast in props.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                if (unicast.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred)
                {
                    continue;
                }

                byte[] bytes = unicast.Address.GetAddressBytes();
                if (bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254))
                {
                    continue;
                }

                candidates.Add((indexScore, unicast.Address));
            }
        }

        return candidates.OrderBy(c => c.Score).Select(c => c.Address.ToString()).FirstOrDefault();
    }
}
