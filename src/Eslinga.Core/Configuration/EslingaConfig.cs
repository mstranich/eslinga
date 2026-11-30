using System.Text.Json.Serialization;

namespace Eslinga.Core.Configuration;

/// <summary>
/// Root configuration model matching <c>etc/config.default.json</c> (schemaVersion 1).
/// </summary>
public sealed class EslingaConfig
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("distributionName")]
    public string DistributionName { get; init; } = "bare-docker";

    [JsonPropertyName("paths")]
    public PathsConfig Paths { get; init; } = new();

    [JsonPropertyName("storage")]
    public StorageConfig Storage { get; init; } = new();

    [JsonPropertyName("startupTask")]
    public StartupTaskConfig StartupTask { get; init; } = new();

    [JsonPropertyName("lanExposure")]
    public LanExposureConfig LanExposure { get; init; } = new();

    [JsonPropertyName("windowsCli")]
    public WindowsCliConfig WindowsCli { get; init; } = new();

    [JsonPropertyName("tls")]
    public TlsConfig Tls { get; init; } = new();

    [JsonPropertyName("alpine")]
    public AlpineConfig Alpine { get; init; } = new();

    public static EslingaConfig CreateDefault() => new();
}

public sealed class PathsConfig
{
    [JsonPropertyName("distributionDirectory")]
    public string DistributionDirectory { get; init; } = "../runtime/bare-docker";

    [JsonPropertyName("dataVhdx")]
    public string DataVhdx { get; init; } = "../runtime/data.vhdx";

    [JsonPropertyName("downloads")]
    public string Downloads { get; init; } = "../runtime/downloads";

    [JsonPropertyName("logs")]
    public string Logs { get; init; } = "../runtime/logs";

    [JsonPropertyName("backups")]
    public string Backups { get; init; } = "../runtime/backups";

    [JsonPropertyName("clientCertificates")]
    public string ClientCertificates { get; init; } = "../runtime/certs/client";
}

public sealed class StorageConfig
{
    [JsonPropertyName("maximumSizeGB")]
    public int MaximumSizeGB { get; init; } = 256;

    [JsonPropertyName("label")]
    public string Label { get; init; } = "dockerd-data";

    [JsonPropertyName("mountPoint")]
    public string MountPoint { get; init; } = "/mnt/docker-data";

    [JsonPropertyName("dockerDataRoot")]
    public string DockerDataRoot { get; init; } = "/mnt/docker-data/docker";
}

public sealed class StartupTaskConfig
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "Docker Engine for WSL";

    [JsonPropertyName("delaySeconds")]
    public int DelaySeconds { get; init; } = 30;
}

public sealed class LanExposureConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; } = true;

    [JsonPropertyName("taskName")]
    public string TaskName { get; init; } = "Docker Engine for WSL - LAN exposure";

    [JsonPropertyName("ruleNamePrefix")]
    public string RuleNamePrefix { get; init; } = "bwd LAN";

    [JsonPropertyName("firewallProfile")]
    public string FirewallProfile { get; init; } = "Private";
}

public sealed class WindowsCliConfig
{
    [JsonPropertyName("installWithWinget")]
    public bool InstallWithWinget { get; init; } = true;

    [JsonPropertyName("tlsPort")]
    public int TlsPort { get; init; } = 2376;

    [JsonPropertyName("setEnvironmentVariables")]
    public bool SetEnvironmentVariables { get; init; } = true;

    [JsonPropertyName("composeExecutable")]
    public string ComposeExecutable { get; init; } = "docker-compose.exe";
}

public sealed class TlsConfig
{
    [JsonPropertyName("validityDays")]
    public int ValidityDays { get; init; } = 3650;
}

public sealed class AlpineConfig
{
    [JsonPropertyName("mirror")]
    public string Mirror { get; init; } = "https://dl-cdn.alpinelinux.org/alpine";

    [JsonPropertyName("releaseChannel")]
    public string ReleaseChannel { get; init; } = "latest-stable";

    [JsonPropertyName("architecture")]
    public string Architecture { get; init; } = "x86_64";

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    [JsonPropertyName("rootfsUrl")]
    public string? RootfsUrl { get; init; }

    [JsonPropertyName("rootfsSha256")]
    public string? RootfsSha256 { get; init; }
}
