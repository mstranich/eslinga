using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eslinga.Core.Docker;

public sealed record DockerErrorResponse(
    [property: JsonPropertyName("message")] string? Message);

public sealed record DockerVersionDto(
    [property: JsonPropertyName("Version")] string? Version,
    [property: JsonPropertyName("ApiVersion")] string? ApiVersion,
    [property: JsonPropertyName("MinAPIVersion")] string? MinApiVersion,
    [property: JsonPropertyName("GitCommit")] string? GitCommit,
    [property: JsonPropertyName("GoVersion")] string? GoVersion,
    [property: JsonPropertyName("Os")] string? Os,
    [property: JsonPropertyName("Arch")] string? Arch,
    [property: JsonPropertyName("KernelVersion")] string? KernelVersion);

public sealed record DockerInfoDto(
    [property: JsonPropertyName("ID")] string? Id,
    [property: JsonPropertyName("Containers")] int Containers,
    [property: JsonPropertyName("ContainersRunning")] int ContainersRunning,
    [property: JsonPropertyName("ContainersPaused")] int ContainersPaused,
    [property: JsonPropertyName("ContainersStopped")] int ContainersStopped,
    [property: JsonPropertyName("Images")] int Images,
    [property: JsonPropertyName("ServerVersion")] string? ServerVersion,
    [property: JsonPropertyName("OperatingSystem")] string? OperatingSystem,
    [property: JsonPropertyName("OSType")] string? OsType,
    [property: JsonPropertyName("Architecture")] string? Architecture,
    [property: JsonPropertyName("KernelVersion")] string? KernelVersion,
    [property: JsonPropertyName("NCPU")] int CpuCount,
    [property: JsonPropertyName("MemTotal")] long MemoryTotalBytes,
    [property: JsonPropertyName("Name")] string? Name,
    [property: JsonPropertyName("DockerRootDir")] string? DockerRootDir);

public sealed record DockerEngineStatus(
    bool IsAvailable,
    string? ErrorMessage,
    TimeSpan Latency,
    string? DockerVersion,
    string? ApiVersion,
    string? KernelVersion,
    string? OperatingSystem,
    string? Architecture,
    int ContainersTotal,
    int ContainersRunning,
    int ContainersPaused,
    int ContainersStopped,
    int ImagesCount,
    int CpuCount,
    long MemoryTotalBytes,
    string? DockerRootDir,
    DateTimeOffset CheckedAt);

public sealed record DockerPortDto(
    [property: JsonPropertyName("IP")] string? Ip,
    [property: JsonPropertyName("PrivatePort")] int PrivatePort,
    [property: JsonPropertyName("PublicPort")] int? PublicPort,
    [property: JsonPropertyName("Type")] string? Type);

public sealed record DockerMountDto(
    [property: JsonPropertyName("Type")] string? Type,
    [property: JsonPropertyName("Name")] string? Name,
    [property: JsonPropertyName("Source")] string? Source,
    [property: JsonPropertyName("Destination")] string? Destination,
    [property: JsonPropertyName("Mode")] string? Mode,
    [property: JsonPropertyName("RW")] bool ReadWrite);

public sealed record DockerContainerSummaryDto(
    [property: JsonPropertyName("Id")] string Id,
    [property: JsonPropertyName("Names")] IReadOnlyList<string>? Names,
    [property: JsonPropertyName("Image")] string? Image,
    [property: JsonPropertyName("ImageID")] string? ImageId,
    [property: JsonPropertyName("Command")] string? Command,
    [property: JsonPropertyName("Created")] long Created,
    [property: JsonPropertyName("State")] string? State,
    [property: JsonPropertyName("Status")] string? Status,
    [property: JsonPropertyName("Ports")] IReadOnlyList<DockerPortDto>? Ports,
    [property: JsonPropertyName("Labels")] IReadOnlyDictionary<string, string>? Labels,
    [property: JsonPropertyName("Mounts")] IReadOnlyList<DockerMountDto>? Mounts)
{
    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            string? firstName = Names?.FirstOrDefault(static n => !string.IsNullOrWhiteSpace(n));
            if (!string.IsNullOrWhiteSpace(firstName))
            {
                return firstName.TrimStart('/');
            }

            return Id.Length > 12 ? Id[..12] : Id;
        }
    }

    [JsonIgnore]
    public string? ComposeProject
        => Labels is not null && Labels.TryGetValue("com.docker.compose.project", out string? value)
            ? value
            : null;

    [JsonIgnore]
    public string? ComposeService
        => Labels is not null && Labels.TryGetValue("com.docker.compose.service", out string? value)
            ? value
            : null;

    [JsonIgnore]
    public bool IsRunning
        => string.Equals(State, "running", StringComparison.OrdinalIgnoreCase);
}

public sealed record DockerHealthDto(
    [property: JsonPropertyName("Status")] string? Status,
    [property: JsonPropertyName("FailingStreak")] int FailingStreak);

public sealed record DockerContainerStateDto(
    [property: JsonPropertyName("Status")] string? Status,
    [property: JsonPropertyName("Running")] bool Running,
    [property: JsonPropertyName("Paused")] bool Paused,
    [property: JsonPropertyName("Restarting")] bool Restarting,
    [property: JsonPropertyName("OOMKilled")] bool OomKilled,
    [property: JsonPropertyName("Dead")] bool Dead,
    [property: JsonPropertyName("Pid")] int Pid,
    [property: JsonPropertyName("ExitCode")] int ExitCode,
    [property: JsonPropertyName("Error")] string? Error,
    [property: JsonPropertyName("StartedAt")] string? StartedAt,
    [property: JsonPropertyName("FinishedAt")] string? FinishedAt,
    [property: JsonPropertyName("Health")] DockerHealthDto? Health);

public sealed record DockerContainerConfigDto(
    [property: JsonPropertyName("Hostname")] string? Hostname,
    [property: JsonPropertyName("Image")] string? Image,
    [property: JsonPropertyName("Env")] IReadOnlyList<string>? Env,
    [property: JsonPropertyName("Cmd")] IReadOnlyList<string>? Cmd,
    [property: JsonPropertyName("Entrypoint")] IReadOnlyList<string>? Entrypoint,
    [property: JsonPropertyName("WorkingDir")] string? WorkingDir,
    [property: JsonPropertyName("Labels")] IReadOnlyDictionary<string, string>? Labels,
    [property: JsonPropertyName("Tty")] bool Tty,
    [property: JsonPropertyName("ExposedPorts")] IReadOnlyDictionary<string, JsonElement>? ExposedPorts);

public sealed record DockerRestartPolicyDto(
    [property: JsonPropertyName("Name")] string? Name,
    [property: JsonPropertyName("MaximumRetryCount")] int MaximumRetryCount);

public sealed record DockerPortBindingDto(
    [property: JsonPropertyName("HostIp")] string? HostIp,
    [property: JsonPropertyName("HostPort")] string? HostPort);

public sealed record DockerHostConfigDto(
    [property: JsonPropertyName("NetworkMode")] string? NetworkMode,
    [property: JsonPropertyName("Binds")] IReadOnlyList<string>? Binds,
    [property: JsonPropertyName("RestartPolicy")] DockerRestartPolicyDto? RestartPolicy,
    [property: JsonPropertyName("PortBindings")] IReadOnlyDictionary<string, IReadOnlyList<DockerPortBindingDto>>? PortBindings);

public sealed record DockerEndpointSettingsDto(
    [property: JsonPropertyName("NetworkID")] string? NetworkId,
    [property: JsonPropertyName("IPAddress")] string? IpAddress,
    [property: JsonPropertyName("Gateway")] string? Gateway,
    [property: JsonPropertyName("MacAddress")] string? MacAddress);

public sealed record DockerNetworkSettingsDto(
    [property: JsonPropertyName("IPAddress")] string? IpAddress,
    [property: JsonPropertyName("Ports")] IReadOnlyDictionary<string, IReadOnlyList<DockerPortBindingDto>?>? Ports,
    [property: JsonPropertyName("Networks")] IReadOnlyDictionary<string, DockerEndpointSettingsDto>? Networks);

public sealed record DockerContainerInspectDto(
    [property: JsonPropertyName("Id")] string Id,
    [property: JsonPropertyName("Name")] string? Name,
    [property: JsonPropertyName("Created")] string? Created,
    [property: JsonPropertyName("State")] DockerContainerStateDto? State,
    [property: JsonPropertyName("Image")] string? Image,
    [property: JsonPropertyName("RestartCount")] int RestartCount,
    [property: JsonPropertyName("Platform")] string? Platform,
    [property: JsonPropertyName("Config")] DockerContainerConfigDto? Config,
    [property: JsonPropertyName("HostConfig")] DockerHostConfigDto? HostConfig,
    [property: JsonPropertyName("NetworkSettings")] DockerNetworkSettingsDto? NetworkSettings,
    [property: JsonPropertyName("Mounts")] IReadOnlyList<DockerMountDto>? Mounts);

public sealed record DockerEventActorDto(
    [property: JsonPropertyName("ID")] string? Id,
    [property: JsonPropertyName("Attributes")] IReadOnlyDictionary<string, string>? Attributes);

public sealed record DockerEventDto(
    [property: JsonPropertyName("Type")] string? Type,
    [property: JsonPropertyName("Action")] string? Action,
    [property: JsonPropertyName("Scope")] string? Scope,
    [property: JsonPropertyName("time")] long Time,
    [property: JsonPropertyName("timeNano")] long TimeNano,
    [property: JsonPropertyName("Actor")] DockerEventActorDto? Actor);

public sealed record DockerCpuUsageDto(
    [property: JsonPropertyName("total_usage")] ulong TotalUsage,
    [property: JsonPropertyName("percpu_usage")] IReadOnlyList<ulong>? PerCpuUsage,
    [property: JsonPropertyName("usage_in_kernelmode")] ulong UsageInKernelMode,
    [property: JsonPropertyName("usage_in_usermode")] ulong UsageInUserMode);

public sealed record DockerCpuStatsDto(
    [property: JsonPropertyName("cpu_usage")] DockerCpuUsageDto? CpuUsage,
    [property: JsonPropertyName("system_cpu_usage")] ulong SystemCpuUsage,
    [property: JsonPropertyName("online_cpus")] int OnlineCpus);

public sealed record DockerMemoryDetailStatsDto(
    [property: JsonPropertyName("cache")] ulong? Cache,
    [property: JsonPropertyName("inactive_file")] ulong? InactiveFile);

public sealed record DockerMemoryStatsDto(
    [property: JsonPropertyName("usage")] ulong Usage,
    [property: JsonPropertyName("limit")] ulong Limit,
    [property: JsonPropertyName("stats")] DockerMemoryDetailStatsDto? Stats);

public sealed record DockerNetworkStatsDto(
    [property: JsonPropertyName("rx_bytes")] ulong RxBytes,
    [property: JsonPropertyName("tx_bytes")] ulong TxBytes);

public sealed record DockerStatsDto(
    [property: JsonPropertyName("read")] DateTimeOffset Read,
    [property: JsonPropertyName("preread")] DateTimeOffset PreRead,
    [property: JsonPropertyName("cpu_stats")] DockerCpuStatsDto? CpuStats,
    [property: JsonPropertyName("precpu_stats")] DockerCpuStatsDto? PreCpuStats,
    [property: JsonPropertyName("memory_stats")] DockerMemoryStatsDto? MemoryStats,
    [property: JsonPropertyName("networks")] IReadOnlyDictionary<string, DockerNetworkStatsDto>? Networks);

public sealed record DockerContainerStatsSample(
    DateTimeOffset Timestamp,
    double CpuPercent,
    ulong MemoryUsageBytes,
    ulong MemoryLimitBytes,
    double MemoryPercent,
    ulong NetworkRxBytes,
    ulong NetworkTxBytes);

/// <summary>
/// Computes human-readable CPU, memory, and network totals from raw Docker <c>/stats</c> frames.
/// </summary>
public static class DockerStatsCalculator
{
    public static DockerContainerStatsSample Calculate(DockerStatsDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        double cpuPercent = CalculateCpuPercent(dto.CpuStats, dto.PreCpuStats);

        ulong rawUsage = dto.MemoryStats?.Usage ?? 0;
        ulong cache = dto.MemoryStats?.Stats?.InactiveFile
            ?? dto.MemoryStats?.Stats?.Cache
            ?? 0;
        ulong memoryUsage = rawUsage > cache ? rawUsage - cache : rawUsage;
        ulong memoryLimit = dto.MemoryStats?.Limit ?? 0;
        double memoryPercent = memoryLimit > 0
            ? (double)memoryUsage / memoryLimit * 100.0
            : 0.0;

        ulong rxBytes = 0;
        ulong txBytes = 0;
        if (dto.Networks is not null)
        {
            foreach (DockerNetworkStatsDto net in dto.Networks.Values)
            {
                rxBytes += net.RxBytes;
                txBytes += net.TxBytes;
            }
        }

        return new DockerContainerStatsSample(
            Timestamp: dto.Read,
            CpuPercent: Math.Round(cpuPercent, 2),
            MemoryUsageBytes: memoryUsage,
            MemoryLimitBytes: memoryLimit,
            MemoryPercent: Math.Round(memoryPercent, 2),
            NetworkRxBytes: rxBytes,
            NetworkTxBytes: txBytes);
    }

    private static double CalculateCpuPercent(DockerCpuStatsDto? current, DockerCpuStatsDto? previous)
    {
        if (current?.CpuUsage is null || previous?.CpuUsage is null)
        {
            return 0.0;
        }

        if (current.CpuUsage.TotalUsage <= previous.CpuUsage.TotalUsage ||
            current.SystemCpuUsage <= previous.SystemCpuUsage)
        {
            return 0.0;
        }

        ulong cpuDelta = current.CpuUsage.TotalUsage - previous.CpuUsage.TotalUsage;
        ulong systemDelta = current.SystemCpuUsage - previous.SystemCpuUsage;
        int cpuCount = current.OnlineCpus > 0
            ? current.OnlineCpus
            : current.CpuUsage.PerCpuUsage?.Count ?? 1;

        if (cpuCount <= 0)
        {
            cpuCount = 1;
        }

        return (double)cpuDelta / systemDelta * cpuCount * 100.0;
    }
}

public enum DockerLogStreamType : byte
{
    Stdin = 0,
    Stdout = 1,
    Stderr = 2
}

public sealed record DockerLogEntry(
    DockerLogStreamType Stream,
    string Text,
    DateTimeOffset? Timestamp = null);

public sealed record DockerLogOptions(
    bool Follow = false,
    bool Stdout = true,
    bool Stderr = true,
    bool Timestamps = false,
    int? Tail = 200,
    long? SinceUnixSeconds = null,
    long? UntilUnixSeconds = null);

/// <summary>
/// Represents an HTTP or protocol error returned by the Docker Engine API.
/// </summary>
public sealed class DockerApiException : Exception
{
    public DockerApiException(
        HttpStatusCode statusCode,
        string requestUri,
        string? dockerMessage,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        RequestUri = requestUri;
        DockerMessage = dockerMessage;
    }

    public HttpStatusCode StatusCode { get; }
    public string RequestUri { get; }
    public string? DockerMessage { get; }
}
