using System.ComponentModel;
using System.Diagnostics;

namespace Eslinga.App.Security;

public enum ElevationRelaunchStatus
{
    Launched,
    Cancelled,
    Failed
}

public sealed record ElevationRelaunchResult(
    ElevationRelaunchStatus Status,
    string? ErrorMessage = null);

public interface IElevationRelauncher
{
    ElevationRelaunchResult TryRelaunchElevated(string elevatedAction, string? configPath = null);
}

/// <summary>
/// Relaunches <c>eslinga.exe</c> with UAC elevation (<c>runas</c>) when an administrative operation is requested
/// from a standard non-elevated desktop session.
/// </summary>
public sealed class ElevationRelauncher : IElevationRelauncher
{
    private const int ErrorCancelled = 1223;
    private readonly Func<string> _executablePathProvider;
    private readonly Func<ProcessStartInfo, bool> _processStarter;

    public ElevationRelauncher()
        : this(ResolveDefaultExecutablePath, StartShellProcess)
    {
    }

    internal ElevationRelauncher(
        Func<string> executablePathProvider,
        Func<ProcessStartInfo, bool> processStarter)
    {
        _executablePathProvider = executablePathProvider ?? throw new ArgumentNullException(nameof(executablePathProvider));
        _processStarter = processStarter ?? throw new ArgumentNullException(nameof(processStarter));
    }

    public ElevationRelaunchResult TryRelaunchElevated(string elevatedAction, string? configPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(elevatedAction);

        string exePath = _executablePathProvider();
        string arguments = BuildArguments(elevatedAction, configPath);

        ProcessStartInfo startInfo = new()
        {
            FileName = exePath,
            Arguments = arguments,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
        };

        try
        {
            bool started = _processStarter(startInfo);
            return started
                ? new ElevationRelaunchResult(ElevationRelaunchStatus.Launched)
                : new ElevationRelaunchResult(ElevationRelaunchStatus.Failed, "Process did not start.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new ElevationRelaunchResult(ElevationRelaunchStatus.Cancelled, ex.Message);
        }
        catch (Exception ex)
        {
            return new ElevationRelaunchResult(ElevationRelaunchStatus.Failed, ex.Message);
        }
    }

    internal static string BuildArguments(string elevatedAction, string? configPath)
    {
        List<string> args = ["--elevated-action", QuoteArg(elevatedAction.Trim())];
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            args.Add("--config");
            args.Add(QuoteArg(configPath.Trim()));
        }

        return string.Join(' ', args);
    }

    private static string QuoteArg(string value)
        => value.Contains(' ') || value.Contains('"')
            ? $"\"{value.Replace("\"", "\\\"")}\""
            : value;

    private static string ResolveDefaultExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(processPath))
        {
            return processPath;
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "eslinga.exe"));
    }

    private static bool StartShellProcess(ProcessStartInfo startInfo)
    {
        using Process? process = Process.Start(startInfo);
        return process is not null;
    }
}
