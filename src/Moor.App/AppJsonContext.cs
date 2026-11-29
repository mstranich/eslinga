using System.Text.Json.Serialization;

namespace Moor.App;

public sealed record StatusReportDto(
    string Version,
    string ConfigPath,
    bool ConfigExists,
    bool ConfigValid,
    string? ConfigError,
    string? DistributionName,
    ResolvedPathsDto? ResolvedPaths,
    ElevationStatusDto Elevation);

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
public sealed partial class AppJsonContext : JsonSerializerContext;
