namespace Eslinga.Cli;

public enum CliMode
{
    Gui,
    Command,
    Help,
    Version,
    Error
}

public sealed record CliOptions
{
    public string? ConfigPath { get; init; }
    public string? DataVhdxPath { get; init; }
    public bool NonInteractive { get; init; }
    public bool DeleteDockerData { get; init; }
    public bool RemoveConfiguration { get; init; }
    public bool SkipBackup { get; init; }
    public bool Force { get; init; }
    public bool All { get; init; }
    public bool Watch { get; init; }
    public bool Clear { get; init; }
    public bool Json { get; init; }
    public bool Tray { get; init; }
}

public sealed record CliParseResult(
    CliMode Mode,
    string? Command,
    CliOptions Options,
    string? ErrorMessage = null);

/// <summary>
/// Parses dual-mode CLI arguments supporting both modern <c>--kebab-case</c> and legacy PowerShell <c>-PascalCase</c> switches.
/// </summary>
public static class CliParser
{
    public static readonly IReadOnlyList<string> SupportedCommands =
    [
        "gui",
        "install",
        "start",
        "stop",
        "restart",
        "enable",
        "disable",
        "expose",
        "update",
        "uninstall",
        "status"
    ];

    private static readonly Dictionary<string, HashSet<string>> AllowedFlagsByCommand = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gui"] = new(StringComparer.OrdinalIgnoreCase) { "tray" },
        ["install"] = new(StringComparer.OrdinalIgnoreCase) { "data-vhdx-path", "non-interactive" },
        ["uninstall"] = new(StringComparer.OrdinalIgnoreCase) { "delete-docker-data", "remove-configuration", "non-interactive" },
        ["start"] = new(StringComparer.OrdinalIgnoreCase) { "non-interactive" },
        ["update"] = new(StringComparer.OrdinalIgnoreCase) { "skip-backup" },
        ["enable"] = new(StringComparer.OrdinalIgnoreCase),
        ["disable"] = new(StringComparer.OrdinalIgnoreCase),
        ["stop"] = new(StringComparer.OrdinalIgnoreCase) { "force", "all" },
        ["restart"] = new(StringComparer.OrdinalIgnoreCase) { "force" },
        ["expose"] = new(StringComparer.OrdinalIgnoreCase) { "watch", "clear" },
        ["status"] = new(StringComparer.OrdinalIgnoreCase) { "json" }
    };

    public static CliParseResult Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0)
        {
            return new CliParseResult(CliMode.Gui, "gui", new CliOptions());
        }

        string? command = null;
        string? configPath = null;
        string? dataVhdxPath = null;
        bool nonInteractive = false;
        bool deleteDockerData = false;
        bool removeConfiguration = false;
        bool skipBackup = false;
        bool force = false;
        bool all = false;
        bool watch = false;
        bool clear = false;
        bool json = false;
        bool tray = false;
        List<(string CanonicalFlag, string RawFlag)> commandFlags = [];

        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (IsHelpToken(token))
            {
                return new CliParseResult(CliMode.Help, command, new CliOptions { ConfigPath = configPath });
            }

            if (IsVersionToken(token))
            {
                return new CliParseResult(CliMode.Version, command, new CliOptions { ConfigPath = configPath });
            }

            if (token.StartsWith('-'))
            {
                (string rawName, string? inlineValue) = SplitFlagToken(token);
                string canonical = NormalizeFlagName(rawName);

                if (canonical == "config")
                {
                    if (!TryConsumeValue(args, ref i, inlineValue, token, out string? value, out string? error))
                    {
                        return ErrorResult(command, error!);
                    }

                    configPath = value;
                    continue;
                }

                if (canonical == "data-vhdx-path")
                {
                    if (!TryConsumeValue(args, ref i, inlineValue, token, out string? value, out string? error))
                    {
                        return ErrorResult(command, error!);
                    }

                    dataVhdxPath = value;
                    commandFlags.Add((canonical, token));
                    continue;
                }

                if (inlineValue is not null)
                {
                    return ErrorResult(command, $"Flag '{token}' does not accept a value.");
                }

                switch (canonical)
                {
                    case "non-interactive":
                        nonInteractive = true;
                        commandFlags.Add((canonical, token));
                        break;
                    case "delete-docker-data":
                        deleteDockerData = true;
                        commandFlags.Add((canonical, token));
                        break;
                    case "remove-configuration":
                        removeConfiguration = true;
                        commandFlags.Add((canonical, token));
                        break;
                    case "skip-backup":
                        skipBackup = true;
                        commandFlags.Add((canonical, token));
                        break;
                    case "force":
                        force = true;
                        commandFlags.Add((canonical, token));
                        break;
                    case "all":
                        all = true;
                        commandFlags.Add((canonical, token));
                        break;
                    case "watch":
                        watch = true;
                        commandFlags.Add((canonical, token));
                        break;
                    case "clear":
                        clear = true;
                        commandFlags.Add((canonical, token));
                        break;
                    case "json":
                        json = true;
                        commandFlags.Add((canonical, token));
                        break;
                    case "tray":
                        tray = true;
                        commandFlags.Add((canonical, token));
                        break;
                    default:
                        return ErrorResult(command, $"Unknown argument '{token}'.");
                }

                continue;
            }

            if (command is null)
            {
                if (!AllowedFlagsByCommand.ContainsKey(token))
                {
                    return ErrorResult(null, $"Unknown command '{token}'. Run 'eslinga --help' to see available commands.");
                }

                command = token.ToLowerInvariant();
            }
            else
            {
                return ErrorResult(command, $"Unexpected positional argument '{token}' for command '{command}'.");
            }
        }

        if (command is null && tray)
        {
            return new CliParseResult(CliMode.Gui, "gui", new CliOptions
            {
                ConfigPath = configPath,
                Tray = true
            });
        }

        if (command is null)
        {
            return ErrorResult(null, "A command is required when passing CLI flags. Run 'eslinga --help' for usage.");
        }

        HashSet<string> allowed = AllowedFlagsByCommand[command];
        foreach ((string canonicalFlag, string rawFlag) in commandFlags)
        {
            if (!allowed.Contains(canonicalFlag))
            {
                return ErrorResult(command, $"The argument '{rawFlag}' is not valid for '{command}'.");
            }
        }

        CliOptions options = new()
        {
            ConfigPath = configPath,
            DataVhdxPath = dataVhdxPath,
            NonInteractive = nonInteractive,
            DeleteDockerData = deleteDockerData,
            RemoveConfiguration = removeConfiguration,
            SkipBackup = skipBackup,
            Force = force,
            All = all,
            Watch = watch,
            Clear = clear,
            Json = json,
            Tray = tray
        };

        if (string.Equals(command, "gui", StringComparison.OrdinalIgnoreCase))
        {
            return new CliParseResult(CliMode.Gui, "gui", options);
        }

        return new CliParseResult(CliMode.Command, command, options);
    }

    public static string GetUsageText() =>
        """
        Eslinga - Lightweight Docker Engine on WSL 2

        Usage:
          eslinga.exe                       Open workbench window and tray icon
          eslinga.exe gui [--tray]          Open workbench window (or --tray for tray only)
          eslinga.exe <command> [options]   Run CLI command

        Commands:
          gui         Launch the graphical workbench and system tray icon
          install     Install Alpine WSL 2 distro, data.vhdx, certs and Docker Engine
          start       Mount data.vhdx, start Docker Engine and sync LAN exposure
          stop        Stop LAN exposure and Docker Engine
          restart     Restart Docker Engine
          enable      Enable automatic startup task at Windows logon
          disable     Disable automatic startup task
          expose      Reconcile or watch LAN port exposure
          update      Back up and update Alpine / Docker packages
          uninstall   Remove WSL distro, tasks and managed environment settings
          status      Show configuration, resolved paths and elevation status

        Global options:
          --config <path>, -Config <path>   Use explicit etc/config.json path
          --help, -h, -?                    Show this help message
          --version, -v                     Show application version

        Command options:
          gui:       --tray (-Tray)
          install:   --data-vhdx-path <path> (-DataVhdxPath), --non-interactive (-NonInteractive)
          uninstall: --delete-docker-data (-DeleteDockerData), --remove-configuration (-RemoveConfiguration), --non-interactive (-NonInteractive)
          start:     --non-interactive (-NonInteractive)
          update:    --skip-backup (-SkipBackup)
          stop:      --force (-Force), --all (-All)
          restart:   --force (-Force)
          expose:    --watch (-Watch), --clear (-Clear)
          status:    --json (-Json)
        """;

    private static bool IsHelpToken(string token) =>
        token.Equals("help", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("-?", StringComparison.OrdinalIgnoreCase);

    private static bool IsVersionToken(string token) =>
        token.Equals("--version", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("-v", StringComparison.OrdinalIgnoreCase);

    private static (string Name, string? Value) SplitFlagToken(string token)
    {
        string trimmed = token.TrimStart('-');
        int eqIndex = trimmed.IndexOf('=');
        if (eqIndex > 0)
        {
            return (trimmed[..eqIndex], trimmed[(eqIndex + 1)..]);
        }

        return (trimmed, null);
    }

    private static string NormalizeFlagName(string rawName) => rawName.ToLowerInvariant() switch
    {
        "config" => "config",
        "datavhdxpath" or "data-vhdx-path" => "data-vhdx-path",
        "noninteractive" or "non-interactive" => "non-interactive",
        "deletedockerdata" or "delete-docker-data" => "delete-docker-data",
        "removeconfiguration" or "remove-configuration" => "remove-configuration",
        "skipbackup" or "skip-backup" => "skip-backup",
        "force" => "force",
        "all" => "all",
        "watch" => "watch",
        "clear" => "clear",
        "json" => "json",
        "tray" => "tray",
        _ => rawName.ToLowerInvariant()
    };

    private static bool TryConsumeValue(
        string[] args,
        ref int index,
        string? inlineValue,
        string rawFlag,
        out string? value,
        out string? error)
    {
        if (inlineValue is not null)
        {
            if (string.IsNullOrWhiteSpace(inlineValue))
            {
                value = null;
                error = $"Flag '{rawFlag}' requires a non-empty value.";
                return false;
            }

            value = inlineValue;
            error = null;
            return true;
        }

        if (index + 1 >= args.Length || args[index + 1].StartsWith('-'))
        {
            value = null;
            error = $"Flag '{rawFlag}' requires a value.";
            return false;
        }

        index++;
        value = args[index];
        error = null;
        return true;
    }

    private static CliParseResult ErrorResult(string? command, string message)
        => new(CliMode.Error, command, new CliOptions(), message);
}
