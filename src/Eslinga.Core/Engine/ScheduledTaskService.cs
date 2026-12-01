using System.Security;
using System.Text;
using System.Xml.Linq;
using Eslinga.Core.Configuration;
using Eslinga.Core.Logging;
using Eslinga.Core.Processes;
using Eslinga.Core.Security;

namespace Eslinga.Core.Engine;

public interface IScheduledTaskService
{
    Task<ScheduledTaskState> GetTaskStateAsync(string taskName, CancellationToken cancellationToken = default);
    Task<ScheduledTaskActionResult> EnableAsync(
        ConfigLoadResult configResult,
        string? executablePath = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
    Task<ScheduledTaskActionResult> DisableAsync(
        ConfigLoadResult configResult,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
    Task UnregisterTaskAsync(string taskName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages the elevated Windows Task Scheduler logon entry for <c>eslinga.exe</c> without UAC prompts.
/// </summary>
public sealed class ScheduledTaskService : IScheduledTaskService
{
    private readonly IProcessRunner _processRunner;
    private readonly IWslManager _wsl;
    private readonly IElevationService _elevationService;
    private readonly IEslingaLogger? _logger;

    public ScheduledTaskService(
        IProcessRunner processRunner,
        IWslManager wsl,
        IElevationService? elevationService = null,
        IEslingaLogger? logger = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _wsl = wsl ?? throw new ArgumentNullException(nameof(wsl));
        _elevationService = elevationService ?? new ElevationService();
        _logger = logger;
    }

    public async Task<ScheduledTaskState> GetTaskStateAsync(string taskName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);

        ProcessRunResult xmlQuery = await _processRunner.RunAsync(new ProcessRunRequest
        {
            FileName = "schtasks.exe",
            Arguments = ["/Query", "/TN", taskName, "/XML"]
        }, cancellationToken).ConfigureAwait(false);

        if (!xmlQuery.Succeeded)
        {
            return ScheduledTaskState.NotRegistered;
        }

        return ParseTaskStateFromOutput(xmlQuery.StandardOutput);
    }

    public async Task<ScheduledTaskActionResult> EnableAsync(
        ConfigLoadResult configResult,
        string? executablePath = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configResult);

        EslingaConfig config = configResult.Config;
        string taskName = config.StartupTask.Name;
        progress?.Report(new OperationProgress("enable", $"Checking scheduled task '{taskName}'..."));

        ScheduledTaskState previousState = await GetTaskStateAsync(taskName, cancellationToken).ConfigureAwait(false);

        string resolvedExe = ResolveExecutablePath(executablePath);
        string workingDirectory = Path.GetDirectoryName(resolvedExe) ?? configResult.EtcDirectory;
        string? arguments = Path.GetFileName(resolvedExe).Equals("eslinga-gancho.exe", StringComparison.OrdinalIgnoreCase)
            ? "--startup"
            : null;
        UserIdentityInfo currentUser = _elevationService.GetCurrentUser();

        string xmlContent = BuildStartupTaskXml(
            userId: currentUser.AccountName,
            delaySeconds: Math.Max(0, config.StartupTask.DelaySeconds),
            executablePath: resolvedExe,
            workingDirectory: workingDirectory,
            arguments: arguments);

        string tempXmlPath = Path.Combine(Path.GetTempPath(), $"eslinga-task-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(tempXmlPath, xmlContent, Encoding.Unicode, cancellationToken).ConfigureAwait(false);

            progress?.Report(new OperationProgress("enable", $"Registering scheduled task '{taskName}'..."));
            ProcessRunResult createResult = await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "schtasks.exe",
                Arguments = ["/Create", "/TN", taskName, "/XML", tempXmlPath, "/F"]
            }, cancellationToken).ConfigureAwait(false);
            createResult.EnsureSuccess($"schtasks /Create {taskName}");
        }
        finally
        {
            TryDeleteTempFile(tempXmlPath);
        }

        bool engineRunning = await _wsl.IsDockerEngineRunningAsync(config.DistributionName, cancellationToken).ConfigureAwait(false);
        string message = previousState switch
        {
            ScheduledTaskState.NotRegistered => $"Scheduled task '{taskName}' registered and enabled.",
            ScheduledTaskState.Disabled => $"Scheduled task '{taskName}' updated and enabled.",
            _ => $"Scheduled task '{taskName}' updated; it was already enabled."
        };

        _logger?.Info(LogChannel.App, "startup-task", message);
        progress?.Report(new OperationProgress("enable", message));

        return new ScheduledTaskActionResult(
            Succeeded: true,
            Message: message,
            PreviousState: previousState,
            CurrentState: ScheduledTaskState.Enabled,
            EngineRunning: engineRunning);
    }

    public async Task<ScheduledTaskActionResult> DisableAsync(
        ConfigLoadResult configResult,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configResult);

        EslingaConfig config = configResult.Config;
        string taskName = config.StartupTask.Name;
        progress?.Report(new OperationProgress("disable", $"Checking scheduled task '{taskName}'..."));

        ScheduledTaskState previousState = await GetTaskStateAsync(taskName, cancellationToken).ConfigureAwait(false);
        ScheduledTaskState currentState = previousState;
        string message;

        if (previousState == ScheduledTaskState.NotRegistered)
        {
            message = $"The scheduled task '{taskName}' is not registered.";
        }
        else if (previousState == ScheduledTaskState.Disabled)
        {
            message = $"The scheduled task '{taskName}' is already disabled.";
        }
        else
        {
            ProcessRunResult disableResult = await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "schtasks.exe",
                Arguments = ["/Change", "/TN", taskName, "/DISABLE"]
            }, cancellationToken).ConfigureAwait(false);
            disableResult.EnsureSuccess($"schtasks /Change /DISABLE {taskName}");
            currentState = ScheduledTaskState.Disabled;
            message = $"Scheduled task '{taskName}' disabled.";
        }

        bool engineRunning = await _wsl.IsDockerEngineRunningAsync(config.DistributionName, cancellationToken).ConfigureAwait(false);
        _logger?.Info(LogChannel.App, "startup-task", message);
        progress?.Report(new OperationProgress("disable", message));

        return new ScheduledTaskActionResult(
            Succeeded: true,
            Message: message,
            PreviousState: previousState,
            CurrentState: currentState,
            EngineRunning: engineRunning);
    }

    public async Task UnregisterTaskAsync(string taskName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(taskName))
        {
            return;
        }

        await _processRunner.RunAsync(new ProcessRunRequest
        {
            FileName = "schtasks.exe",
            Arguments = ["/Delete", "/TN", taskName, "/F"]
        }, cancellationToken).ConfigureAwait(false);
    }

    public static string BuildStartupTaskXml(
        string userId,
        int delaySeconds,
        string executablePath,
        string workingDirectory,
        string? arguments = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        string escapedUser = SecurityElement.Escape(userId);
        string escapedExe = SecurityElement.Escape(Path.GetFullPath(executablePath));
        string escapedWorkDir = SecurityElement.Escape(Path.GetFullPath(workingDirectory));
        string argumentsElement = string.IsNullOrWhiteSpace(arguments)
            ? string.Empty
            : $"\r\n      <Arguments>{SecurityElement.Escape(arguments.Trim())}</Arguments>";
        string executionTimeLimit = Path.GetFileName(executablePath).Equals("eslinga-gancho.exe", StringComparison.OrdinalIgnoreCase)
            ? "PT0S"
            : "PT5M";
        int clampedDelay = Math.Max(0, delaySeconds);

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Launches Eslinga in the background with elevated privileges at logon without a UAC prompt.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{escapedUser}</UserId>
                  <Delay>PT{clampedDelay}S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{escapedUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>{executionTimeLimit}</ExecutionTimeLimit>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>3</Count>
                </RestartOnFailure>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escapedExe}</Command>{argumentsElement}
                  <WorkingDirectory>{escapedWorkDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    internal static ScheduledTaskState ParseTaskStateFromOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return ScheduledTaskState.Enabled;
        }

        string trimmed = output.TrimStart();
        if (trimmed.StartsWith('<'))
        {
            try
            {
                XDocument doc = XDocument.Parse(trimmed);
                XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
                XElement? settingsEnabled = doc.Root?.Element(ns + "Settings")?.Element(ns + "Enabled");
                if (settingsEnabled is not null &&
                    string.Equals(settingsEnabled.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase))
                {
                    return ScheduledTaskState.Disabled;
                }

                return ScheduledTaskState.Enabled;
            }
            catch
            {
                // Fall back to plain-text parsing below.
            }
        }

        if (output.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Deshabilitado", StringComparison.OrdinalIgnoreCase))
        {
            return ScheduledTaskState.Disabled;
        }

        return ScheduledTaskState.Enabled;
    }

    private static string ResolveExecutablePath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        string siblingGancho = Path.Combine(AppContext.BaseDirectory, "eslinga-gancho.exe");
        if (File.Exists(siblingGancho))
        {
            return Path.GetFullPath(siblingGancho);
        }

        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            return Path.GetFullPath(Environment.ProcessPath);
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "eslinga.exe"));
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
