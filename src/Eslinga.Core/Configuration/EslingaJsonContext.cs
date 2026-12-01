using System.Text.Json;
using System.Text.Json.Serialization;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Configuration;

/// <summary>
/// Source-generated JSON serialization context for trim-safe, reflection-free serialization.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(EslingaConfig))]
[JsonSerializable(typeof(DockerDaemonConfig))]
[JsonSerializable(typeof(IpcMessage))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(LogEntry))]
public sealed partial class EslingaJsonContext : JsonSerializerContext;

/// <summary>
/// Compact single-line source-generated JSON context for newline-delimited IPC and log streams.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(IpcMessage))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(GanchoRequest))]
[JsonSerializable(typeof(GanchoResponse))]
[JsonSerializable(typeof(GanchoStatusDto))]
[JsonSerializable(typeof(GanchoLanSnapshotDto))]
[JsonSerializable(typeof(GanchoLanBindingDto))]
[JsonSerializable(typeof(LogEntry))]
public sealed partial class CompactEslingaJsonContext : JsonSerializerContext;
