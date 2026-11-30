using System.Text.Json.Serialization;

namespace Eslinga.Core.Ipc;

public sealed record IpcMessage(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("arguments")] string[]? Arguments = null);

public sealed record IpcResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("exitCode")] int ExitCode = 0,
    [property: JsonPropertyName("message")] string? Message = null);
