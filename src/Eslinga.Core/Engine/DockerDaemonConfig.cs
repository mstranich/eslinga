using System.Text.Json.Serialization;

namespace Eslinga.Core.Engine;

/// <summary>
/// Serialized to <c>/etc/docker/daemon.json</c> inside the Alpine WSL 2 distribution.
/// </summary>
public sealed class DockerDaemonConfig
{
    [JsonPropertyName("data-root")]
    public required string DataRoot { get; init; }

    [JsonPropertyName("hosts")]
    public required IReadOnlyList<string> Hosts { get; init; }

    [JsonPropertyName("tls")]
    public bool Tls { get; init; } = true;

    [JsonPropertyName("tlsverify")]
    public bool TlsVerify { get; init; } = true;

    [JsonPropertyName("tlscacert")]
    public string TlsCaCert { get; init; } = "/etc/docker/tls/ca.pem";

    [JsonPropertyName("tlscert")]
    public string TlsCert { get; init; } = "/etc/docker/tls/server-cert.pem";

    [JsonPropertyName("tlskey")]
    public string TlsKey { get; init; } = "/etc/docker/tls/server-key.pem";

    [JsonPropertyName("host-gateway-ips")]
    public required IReadOnlyList<string> HostGatewayIps { get; init; }
}
