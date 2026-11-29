using System.Reflection;
using System.Text.Json;
using Moor.Core.Configuration;
using Moor.Core.Logging;
using Moor.Core.Security;

namespace Moor.App;

/// <summary>
/// Dispatches parsed CLI commands against core configuration, logging, and elevation services.
/// </summary>
public sealed class CliDispatcher
{
    private readonly ConfigStore _configStore;
    private readonly IElevationService _elevationService;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly string? _workspaceBaseOverride;

    public CliDispatcher(
        ConfigStore? configStore = null,
        IElevationService? elevationService = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        string? workspaceBaseOverride = null)
    {
        _configStore = configStore ?? new ConfigStore();
        _elevationService = elevationService ?? new ElevationService();
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
        _workspaceBaseOverride = workspaceBaseOverride;
    }

    public int Execute(string[] args)
    {
        CliParseResult parsed = CliParser.Parse(args);
        switch (parsed.Mode)
        {
            case CliMode.Help:
                _stdout.WriteLine(CliParser.GetUsageText());
                return 0;

            case CliMode.Version:
                _stdout.WriteLine($"moor {GetAppVersion()}");
                return 0;

            case CliMode.Error:
                _stderr.WriteLine($"ERROR: {parsed.ErrorMessage}");
                return 1;

            case CliMode.Command:
                return ExecuteCommand(parsed);

            case CliMode.Gui:
            default:
                _stderr.WriteLine("ERROR: No CLI command specified.");
                return 1;
        }
    }

    private int ExecuteCommand(CliParseResult parsed)
    {
        string command = parsed.Command!;
        ConfigLocations locations = PathResolver.ResolveConfigLocations(parsed.Options.ConfigPath, _workspaceBaseOverride);

        if (command == "status")
        {
            return ExecuteStatus(locations, parsed.Options.Json);
        }

        // Validate config when present (or required for non-install commands) so early config issues fail cleanly.
        ConfigLoadResult? loadedConfig = null;
        if (command != "install" || File.Exists(locations.ConfigPath))
        {
            try
            {
                loadedConfig = command == "install"
                    ? _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath)
                    : _configStore.LoadRequired(locations.ConfigPath, locations.DefaultConfigPath);
            }
            catch (Exception ex) when (ex is ConfigNotFoundException or ConfigValidationException or JsonException)
            {
                _stderr.WriteLine($"ERROR: {ex.Message}");
                return 1;
            }
        }

        if (loadedConfig is not null)
        {
            LogChannel channel = command switch
            {
                "start" or "stop" or "restart" => LogChannel.Start,
                "expose" => LogChannel.Expose,
                _ => LogChannel.App
            };

            using MoorLogger logger = new([new RotatingFileLogSink(loadedConfig.Paths.Logs)]);
            logger.Warning(channel, "cli", $"Command '{command}' is pending native engine migration (see specs 002-004).");
        }

        _stderr.WriteLine(
            $"Command '{command}' is recognized, but native engine/network implementation is scheduled for specs 002-004. " +
            $"Use '.\\bwd.ps1 {command}' in the meantime.");
        return 2;
    }

    private int ExecuteStatus(ConfigLocations locations, bool asJson)
    {
        UserIdentityInfo user = _elevationService.GetCurrentUser();
        DesktopSessionCheckResult sessionCheck = _elevationService.CheckDesktopSessionUserMatch();

        bool configExists = File.Exists(locations.ConfigPath);
        ConfigLoadResult? loadResult = null;
        string? configError = null;

        try
        {
            loadResult = _configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);
        }
        catch (Exception ex) when (ex is ConfigValidationException or JsonException or IOException)
        {
            configError = ex.Message;
        }

        if (asJson)
        {
            StatusReportDto dto = new(
                Version: GetAppVersion(),
                ConfigPath: locations.ConfigPath,
                ConfigExists: configExists,
                ConfigValid: loadResult is not null,
                ConfigError: configError,
                DistributionName: loadResult?.Config.DistributionName,
                ResolvedPaths: loadResult is null
                    ? null
                    : new ResolvedPathsDto(
                        loadResult.Paths.DistributionDirectory,
                        loadResult.Paths.DataVhdx,
                        loadResult.Paths.Downloads,
                        loadResult.Paths.Logs,
                        loadResult.Paths.Backups,
                        loadResult.Paths.ClientCertificates),
                Elevation: new ElevationStatusDto(
                    user.AccountName,
                    user.IsElevated,
                    user.IsLocalSystem,
                    sessionCheck.IsMismatch,
                    sessionCheck.DesktopUser,
                    sessionCheck.WarningMessage));

            _stdout.WriteLine(JsonSerializer.Serialize(dto, AppJsonContext.Default.StatusReportDto));
            return loadResult is null ? 1 : 0;
        }

        _stdout.WriteLine($"moor version: {GetAppVersion()}");
        _stdout.WriteLine($"User:        {user.AccountName} (Elevated: {user.IsElevated})");
        if (sessionCheck.IsMismatch && !string.IsNullOrWhiteSpace(sessionCheck.WarningMessage))
        {
            _stdout.WriteLine($"WARNING:     {sessionCheck.WarningMessage}");
        }

        _stdout.WriteLine($"Config path: {locations.ConfigPath} ({(configExists ? "present" : "missing, using defaults")})");
        if (loadResult is null)
        {
            _stderr.WriteLine($"Config error: {configError}");
            return 1;
        }

        _stdout.WriteLine($"Distro:      {loadResult.Config.DistributionName}");
        _stdout.WriteLine($"Distro dir:  {loadResult.Paths.DistributionDirectory}");
        _stdout.WriteLine($"Data VHDX:   {loadResult.Paths.DataVhdx}");
        _stdout.WriteLine($"Logs dir:    {loadResult.Paths.Logs}");
        _stdout.WriteLine($"Certs dir:   {loadResult.Paths.ClientCertificates}");
        return 0;
    }

    private static string GetAppVersion()
    {
        AssemblyInformationalVersionAttribute? info = typeof(CliDispatcher).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(info?.InformationalVersion))
        {
            int plusIndex = info.InformationalVersion.IndexOf('+');
            return plusIndex > 0 ? info.InformationalVersion[..plusIndex] : info.InformationalVersion;
        }

        return typeof(CliDispatcher).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    }
}
