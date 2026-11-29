using System.Text.Json;
using System.Text.Json.Serialization;
using Moor.Core.Engine;
using Moor.Core.Ipc;
using Moor.Core.Logging;

namespace Moor.Core.Configuration;

/// <summary>
/// Source-generated JSON serialization context for trim-safe, reflection-free serialization.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(MoorConfig))]
[JsonSerializable(typeof(DockerDaemonConfig))]
[JsonSerializable(typeof(IpcMessage))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(LogEntry))]
public sealed partial class MoorJsonContext : JsonSerializerContext;

/// <summary>
/// Compact single-line source-generated JSON context for newline-delimited IPC and log streams.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(IpcMessage))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(LogEntry))]
public sealed partial class CompactMoorJsonContext : JsonSerializerContext;
