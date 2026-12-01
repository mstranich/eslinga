using System.Text.Json.Serialization;

namespace Eslinga.Cli;

public sealed record StatusReportDto(
    string Version,
    string ConfigPath,
    bool ConfigExists,
    bool ConfigValid,
    string? ConfigError,
    string? DistributionName,
    ResolvedPathsDto? ResolvedPaths,
    ElevationStatusDto Elevation,
    EngineStatusDto? Engine = null,
    GanchoStatusReportDto? Gancho = null);

public sealed record GanchoStatusReportDto(
    bool IsRunning,
    int? ProcessId,
    bool IsElevated,
    bool LanExposureEnabled);

public sealed record EngineStatusDto(
    bool IsAvailable,
    string? ErrorMessage,
    double LatencyMs,
    string? DockerVersion,
    string? ApiVersion,
    string? KernelVersion,
    int ContainersTotal,
    int ContainersRunning,
    int ContainersPaused,
    int ContainersStopped,
    int ImagesCount,
    int CpuCount,
    long MemoryTotalBytes);

public sealed record ResolvedPathsDto(
    string DistributionDirectory,
    string DataVhdx,
    string Downloads,
    string Logs,
    string Backups,
    string ClientCertificates);

public sealed record ElevationStatusDto(
    string AccountName,
    bool IsElevated,
    bool IsLocalSystem,
    bool DesktopUserMismatch,
    string? DesktopUser,
    string? Warning);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StatusReportDto))]
[JsonSerializable(typeof(EngineStatusDto))]
[JsonSerializable(typeof(GanchoStatusReportDto))]
public sealed partial class AppJsonContext : JsonSerializerContext;
