namespace Eslinga.Core.Engine;

/// <summary>
/// Structured progress update emitted by engine lifecycle and maintenance services.
/// </summary>
public sealed record OperationProgress(
    string Stage,
    string Message,
    int? CurrentStep = null,
    int? TotalSteps = null);

public sealed record InstallOptions(
    string? DataVhdxPath = null,
    bool NonInteractive = false,
    Func<string, string?>? PromptDataVhdxPath = null);

public sealed record InstallResult(
    bool Succeeded,
    int ExitCode,
    string Message,
    bool RestartRequired = false,
    string? DistributionName = null,
    string? DataVhdxPath = null,
    string? DockerHost = null);

public sealed record StartOptions(bool NonInteractive = false);

public sealed record StartResult(
    bool Succeeded,
    string Message,
    string? WindowsHostAddress = null,
    bool DaemonConfigChanged = false);

public sealed record StopOptions(bool Force = false);

public sealed record StopResult(
    bool Succeeded,
    string Message,
    bool WasRunning = false,
    IReadOnlyList<string>? RemovedLanRules = null);

public sealed record RestartOptions(bool Force = false);

public sealed record RestartResult(
    bool Succeeded,
    string Message,
    StartResult? StartResult = null);

public enum ScheduledTaskState
{
    NotRegistered,
    Enabled,
    Disabled
}

public sealed record ScheduledTaskActionResult(
    bool Succeeded,
    string Message,
    ScheduledTaskState PreviousState,
    ScheduledTaskState CurrentState,
    bool EngineRunning);

public sealed record UpdateOptions(bool SkipBackup = false);

public sealed record UpdateResult(
    bool Succeeded,
    string Message,
    string? BeforeVersions = null,
    string? AfterVersions = null,
    string? BackupPath = null);

public sealed record UninstallOptions(
    bool DeleteDockerData = false,
    bool DeleteBackups = false,
    bool RemoveConfiguration = false,
    bool NonInteractive = false,
    Func<string, bool>? ConfirmDeleteDockerData = null);

public sealed record UninstallResult(
    bool Succeeded,
    string Message,
    bool DataVhdxDeleted = false,
    bool BackupsDeleted = false,
    bool ConfigurationRemoved = false);
