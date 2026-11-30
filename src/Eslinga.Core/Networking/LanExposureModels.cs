using System.Net;
using Eslinga.Core.Docker;

namespace Eslinga.Core.Networking;

public enum LanProtocol
{
    Tcp = 6,
    Udp = 17
}

public static class LanProtocolExtensions
{
    public static string ToProtocolString(this LanProtocol protocol) => protocol switch
    {
        LanProtocol.Tcp => "tcp",
        LanProtocol.Udp => "udp",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "Unsupported LAN protocol.")
    };

    public static bool TryParse(string? value, out LanProtocol protocol)
    {
        if (string.Equals(value?.Trim(), "tcp", StringComparison.OrdinalIgnoreCase))
        {
            protocol = LanProtocol.Tcp;
            return true;
        }

        if (string.Equals(value?.Trim(), "udp", StringComparison.OrdinalIgnoreCase))
        {
            protocol = LanProtocol.Udp;
            return true;
        }

        protocol = default;
        return false;
    }
}

public readonly record struct LanPortKey(int Port, LanProtocol Protocol) : IComparable<LanPortKey>
{
    public int CompareTo(LanPortKey other)
    {
        int portCompare = Port.CompareTo(other.Port);
        return portCompare != 0 ? portCompare : Protocol.CompareTo(other.Protocol);
    }

    public override string ToString() => $"{Port}/{Protocol.ToProtocolString()}";
}

public sealed record DesiredLanPort(
    LanPortKey Key,
    string ContainerId,
    string ContainerName,
    int PrivatePort);

public enum LanPortBindingStatus
{
    Active,
    Conflict,
    Error
}

public sealed record LanPortBindingState(
    LanPortKey Key,
    string ContainerId,
    string ContainerName,
    int PrivatePort,
    string ListenAddress,
    string TargetAddress,
    string FirewallRuleName,
    LanPortBindingStatus Status,
    string? ErrorMessage = null);

public sealed record LanExposureSnapshot(
    bool IsRunning,
    bool IsEnabled,
    string? ListenAddress,
    DateTimeOffset? LastReconciledAt,
    IReadOnlyList<LanPortBindingState> Bindings);

public interface IPortForwarder : IAsyncDisposable
{
    IPAddress ListenAddress { get; }
    int ListenPort { get; }
    LanProtocol Protocol { get; }
    IPAddress TargetAddress { get; }
    int TargetPort { get; }
    bool IsRunning { get; }

    void Start();
    Task StopAsync(CancellationToken cancellationToken = default);
}

public interface IPortForwarderFactory
{
    IPortForwarder Create(
        IPAddress listenAddress,
        int listenPort,
        LanProtocol protocol,
        IPAddress targetAddress,
        int targetPort);
}

/// <summary>
/// Computes LAN-eligible published TCP and UDP container ports following Compose semantics
/// (only ports published on <c>0.0.0.0</c> or without explicit IP are exposed; <c>127.0.0.1</c> stays private).
/// </summary>
public static class PublishedPortCalculator
{
    public static IReadOnlyList<DesiredLanPort> ComputeEligiblePorts(IEnumerable<DockerContainerSummaryDto> containers)
    {
        ArgumentNullException.ThrowIfNull(containers);

        Dictionary<LanPortKey, DesiredLanPort> eligible = [];

        foreach (DockerContainerSummaryDto container in containers)
        {
            if (container is null || !container.IsRunning || container.Ports is null)
            {
                continue;
            }

            foreach (DockerPortDto port in container.Ports)
            {
                if (port.PublicPort is not (>= 1 and <= 65535))
                {
                    continue;
                }

                if (!IsAllInterfacesBind(port.Ip))
                {
                    continue;
                }

                if (!LanProtocolExtensions.TryParse(port.Type, out LanProtocol protocol))
                {
                    continue;
                }

                LanPortKey key = new(port.PublicPort.Value, protocol);
                if (!eligible.ContainsKey(key))
                {
                    eligible.Add(key, new DesiredLanPort(
                        Key: key,
                        ContainerId: container.Id,
                        ContainerName: container.DisplayName,
                        PrivatePort: port.PrivatePort));
                }
            }
        }

        if (eligible.Count == 0)
        {
            return [];
        }

        List<DesiredLanPort> ordered = [.. eligible.Values];
        ordered.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        return ordered;
    }

    private static bool IsAllInterfacesBind(string? ip)
        => string.IsNullOrWhiteSpace(ip) || string.Equals(ip.Trim(), "0.0.0.0", StringComparison.Ordinal);
}
