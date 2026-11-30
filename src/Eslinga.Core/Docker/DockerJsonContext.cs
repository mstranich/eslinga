using System.Text.Json.Serialization;

namespace Eslinga.Core.Docker;

/// <summary>
/// Source-generated JSON serialization context for Docker Engine API DTOs (AOT/trim-safe).
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DockerErrorResponse))]
[JsonSerializable(typeof(DockerVersionDto))]
[JsonSerializable(typeof(DockerInfoDto))]
[JsonSerializable(typeof(List<DockerContainerSummaryDto>))]
[JsonSerializable(typeof(DockerContainerSummaryDto))]
[JsonSerializable(typeof(DockerContainerInspectDto))]
[JsonSerializable(typeof(DockerEventDto))]
[JsonSerializable(typeof(DockerStatsDto))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
public sealed partial class DockerJsonContext : JsonSerializerContext;
