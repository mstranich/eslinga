using System.Text.Json.Serialization;
using Eslinga.Core.Networking;

namespace Eslinga.Core.Ipc;

/// <summary>
/// Strict allowlist of typed commands accepted by <c>eslinga-gancho.exe</c> over the local Named Pipe.
/// </summary>
public static class GanchoCommands
{
    public const string Status = "status";
    public const string Start = "start";
    public const string Stop = "stop";
    public const string Restart = "restart";
    public const string LanSnapshot = "lan-snapshot";
    public const string LanResync = "lan-resync";
    public const string LanClear = "lan-clear";
    public const string ToggleLan = "toggle-lan";
    public const string ToggleAutostart = "toggle-autostart";
    public const string Update = "update";
    public const string Install = "install";
    public const string Uninstall = "uninstall";
    public const string Shutdown = "shutdown-gancho";

    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        Status,
        Start,
        Stop,
        Restart,
        LanSnapshot,
        LanResync,
        LanClear,
        ToggleLan,
        ToggleAutostart,
        Update,
        Install,
        Uninstall,
        Shutdown
    };

    public static bool IsAllowed(string? command)
        => !string.IsNullOrWhiteSpace(command) && Allowed.Contains(command.Trim());
}

public sealed record GanchoRequest(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("boolArg")] bool? BoolArg = null,
    [property: JsonPropertyName("force")] bool Force = false,
    [property: JsonPropertyName("createBackup")] bool CreateBackup = true,
    [property: JsonPropertyName("configPath")] string? ConfigPath = null,
    [property: JsonPropertyName("deleteDockerData")] bool DeleteDockerData = false,
    [property: JsonPropertyName("deleteBackups")] bool DeleteBackups = false,
    [property: JsonPropertyName("removeConfiguration")] bool RemoveConfiguration = false);

public sealed record GanchoLanBindingDto(
    [property: JsonPropertyName("publicPort")] int PublicPort,
    [property: JsonPropertyName("protocol")] string Protocol,
    [property: JsonPropertyName("containerId")] string ContainerId,
    [property: JsonPropertyName("containerName")] string ContainerName,
    [property: JsonPropertyName("privatePort")] int PrivatePort,
    [property: JsonPropertyName("listenAddress")] string ListenAddress,
    [property: JsonPropertyName("targetAddress")] string TargetAddress,
    [property: JsonPropertyName("firewallRuleName")] string FirewallRuleName,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("errorMessage")] string? ErrorMessage = null)
{
    public static GanchoLanBindingDto FromState(LanPortBindingState state) => new(
        state.Key.Port,
        state.Key.Protocol == LanProtocol.Udp ? "udp" : "tcp",
        state.ContainerId,
        state.ContainerName,
        state.PrivatePort,
        state.ListenAddress,
        state.TargetAddress,
        state.FirewallRuleName,
        state.Status.ToString(),
        state.ErrorMessage);

    public LanPortBindingState ToState()
    {
        LanProtocol proto = string.Equals(Protocol, "udp", StringComparison.OrdinalIgnoreCase)
            ? LanProtocol.Udp
            : LanProtocol.Tcp;
        LanPortBindingStatus parsedStatus = Enum.TryParse<LanPortBindingStatus>(Status, ignoreCase: true, out LanPortBindingStatus s)
            ? s
            : LanPortBindingStatus.Error;
        return new LanPortBindingState(
            new LanPortKey(PublicPort, proto),
            ContainerId,
            ContainerName,
            PrivatePort,
            ListenAddress,
            TargetAddress,
            FirewallRuleName,
            parsedStatus,
            ErrorMessage);
    }
}

public sealed record GanchoLanSnapshotDto(
    [property: JsonPropertyName("isRunning")] bool IsRunning,
    [property: JsonPropertyName("isEnabled")] bool IsEnabled,
    [property: JsonPropertyName("listenAddress")] string? ListenAddress,
    [property: JsonPropertyName("lastReconciledAt")] DateTimeOffset? LastReconciledAt,
    [property: JsonPropertyName("bindings")] GanchoLanBindingDto[] Bindings)
{
    public static GanchoLanSnapshotDto FromSnapshot(LanExposureSnapshot snapshot) => new(
        snapshot.IsRunning,
        snapshot.IsEnabled,
        snapshot.ListenAddress,
        snapshot.LastReconciledAt,
        snapshot.Bindings.Select(GanchoLanBindingDto.FromState).ToArray());

    public LanExposureSnapshot ToSnapshot() => new(
        IsRunning,
        IsEnabled,
        ListenAddress,
        LastReconciledAt,
        (Bindings ?? []).Select(static b => b.ToState()).ToArray());
}

public sealed record GanchoStatusDto(
    [property: JsonPropertyName("isElevated")] bool IsElevated,
    [property: JsonPropertyName("processId")] int ProcessId,
    [property: JsonPropertyName("engineRunning")] bool EngineRunning,
    [property: JsonPropertyName("autostartEnabled")] bool AutostartEnabled,
    [property: JsonPropertyName("lanExposureEnabled")] bool LanExposureEnabled,
    [property: JsonPropertyName("lanAddress")] string? LanAddress,
    [property: JsonPropertyName("lanSnapshot")] GanchoLanSnapshotDto? LanSnapshot = null);

public sealed record GanchoResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("exitCode")] int ExitCode = 0,
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("status")] GanchoStatusDto? Status = null,
    [property: JsonPropertyName("lanSnapshot")] GanchoLanSnapshotDto? LanSnapshot = null);
