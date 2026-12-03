using System.Text.RegularExpressions;

namespace Eslinga.Core.Configuration;

/// <summary>
/// Absolute Windows paths resolved relative to the <c>etc/</c> directory.
/// </summary>
public sealed record ResolvedConfigPaths(
    string DistributionDirectory,
    string DataVhdx,
    string Downloads,
    string Logs,
    string Backups,
    string ClientCertificates);

/// <summary>
/// Discovered workspace and configuration file locations.
/// </summary>
public sealed record ConfigLocations(
    string WorkspaceBaseDirectory,
    string EtcDirectory,
    string ConfigPath,
    string DefaultConfigPath);

/// <summary>
/// Resolves relative configuration paths anchored to <c>etc/</c> and converts between Windows and WSL paths.
/// </summary>
public static partial class PathResolver
{
    [GeneratedRegex(@"^(?<drive>[A-Za-z]):\\(?<rest>.*)$")]
    private static partial Regex WindowsDrivePathRegex();

    /// <summary>
    /// Resolves a configured path relative to <paramref name="etcDirectory"/> (never <see cref="Environment.CurrentDirectory"/>),
    /// expanding any environment variables first.
    /// </summary>
    public static string ResolveConfiguredPath(string etcDirectory, string configuredPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(etcDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuredPath);

        string expanded = Environment.ExpandEnvironmentVariables(configuredPath.Trim());
        if (Path.IsPathRooted(expanded))
        {
            return Path.GetFullPath(expanded);
        }

        string baseEtc = Path.GetFullPath(etcDirectory);
        return Path.GetFullPath(Path.Combine(baseEtc, expanded));
    }

    /// <summary>
    /// Resolves all path entries in <paramref name="config"/> against <paramref name="etcDirectory"/>.
    /// </summary>
    public static ResolvedConfigPaths ResolveAll(EslingaConfig config, string etcDirectory)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(etcDirectory);

        return new ResolvedConfigPaths(
            DistributionDirectory: ResolveConfiguredPath(etcDirectory, config.Paths.DistributionDirectory),
            DataVhdx: ResolveConfiguredPath(etcDirectory, config.Paths.DataVhdx),
            Downloads: ResolveConfiguredPath(etcDirectory, config.Paths.Downloads),
            Logs: ResolveConfiguredPath(etcDirectory, config.Paths.Logs),
            Backups: ResolveConfiguredPath(etcDirectory, config.Paths.Backups),
            ClientCertificates: ResolveConfiguredPath(etcDirectory, config.Paths.ClientCertificates));
    }

    /// <summary>
    /// Converts an absolute path to a portable path relative to <paramref name="etcDirectory"/> when on the same root.
    /// </summary>
    public static string ConvertToPortablePath(string etcDirectory, string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(etcDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

        string normalizedEtc = Path.GetFullPath(etcDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedTarget = Path.GetFullPath(fullPath);

        string? etcRoot = Path.GetPathRoot(normalizedEtc);
        string? targetRoot = Path.GetPathRoot(normalizedTarget);
        if (!string.Equals(etcRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
        {
            return normalizedTarget;
        }

        return Path.GetRelativePath(normalizedEtc, normalizedTarget);
    }

    /// <summary>
    /// Converts a local Windows drive-letter path (e.g. <c>C:\foo\bar</c>) to a WSL mount path (<c>/mnt/c/foo/bar</c>).
    /// </summary>
    public static string ConvertToWslPath(string windowsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowsPath);

        string full = Path.GetFullPath(windowsPath);
        Match match = WindowsDrivePathRegex().Match(full);
        if (!match.Success)
        {
            throw new ArgumentException($"Only local paths with a drive letter are supported for WSL interoperability: {full}", nameof(windowsPath));
        }

        string drive = match.Groups["drive"].Value.ToLowerInvariant();
        string rest = match.Groups["rest"].Value.Replace('\\', '/');
        return $"/mnt/{drive}/{rest}";
    }

    /// <summary>
    /// Returns the default per-user Eslinga data directory under <c>%LOCALAPPDATA%\Eslinga</c>.
    /// </summary>
    public static string GetDefaultAppDataDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".eslinga");
        }

        return Path.Combine(localAppData, "Eslinga");
    }

    /// <summary>
    /// Locates the workspace root containing <c>etc/config.json</c>, preferring <c>%LOCALAPPDATA%\Eslinga</c>
    /// when configured, falling back to ancestor directories from <see cref="AppContext.BaseDirectory"/>,
    /// and defaulting to <see cref="GetDefaultAppDataDirectory"/> when unconfigured.
    /// </summary>
    public static string FindWorkspaceBaseDirectory(string? explicitConfigPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitConfigPath))
        {
            string fullExplicit = Path.GetFullPath(explicitConfigPath);
            string? explicitDir = Path.GetDirectoryName(fullExplicit);
            if (!string.IsNullOrEmpty(explicitDir))
            {
                string dirName = Path.GetFileName(explicitDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.Equals(dirName, "etc", StringComparison.OrdinalIgnoreCase))
                {
                    string? parent = Directory.GetParent(explicitDir)?.FullName;
                    if (!string.IsNullOrEmpty(parent))
                    {
                        return parent;
                    }
                }

                return explicitDir;
            }
        }

        string appDataBase = GetDefaultAppDataDirectory();
        if (File.Exists(Path.Combine(appDataBase, "etc", "config.json")))
        {
            return appDataBase;
        }

        string baseDir = Path.GetFullPath(AppContext.BaseDirectory);
        DirectoryInfo? current = new(baseDir);
        while (current is not null)
        {
            string etcDir = Path.Combine(current.FullName, "etc");
            if (File.Exists(Path.Combine(etcDir, "config.json")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return appDataBase;
    }

    /// <summary>
    /// Resolves the <c>etc/</c> directory and config file paths for the workspace or an explicit config path.
    /// </summary>
    public static ConfigLocations ResolveConfigLocations(string? explicitConfigPath = null, string? workspaceBaseOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitConfigPath))
        {
            string fullConfig = Path.GetFullPath(explicitConfigPath);
            string etcDir = Path.GetDirectoryName(fullConfig)
                ?? throw new ArgumentException($"Invalid configuration path: {explicitConfigPath}", nameof(explicitConfigPath));
            string workspaceBase = workspaceBaseOverride is not null
                ? Path.GetFullPath(workspaceBaseOverride)
                : FindWorkspaceBaseDirectory(fullConfig);
            string defaultConfig = Path.Combine(etcDir, "config.default.json");
            return new ConfigLocations(workspaceBase, etcDir, fullConfig, defaultConfig);
        }

        string baseDir = workspaceBaseOverride is not null
            ? Path.GetFullPath(workspaceBaseOverride)
            : FindWorkspaceBaseDirectory();
        string resolvedEtc = Path.Combine(baseDir, "etc");
        return new ConfigLocations(
            WorkspaceBaseDirectory: baseDir,
            EtcDirectory: resolvedEtc,
            ConfigPath: Path.Combine(resolvedEtc, "config.json"),
            DefaultConfigPath: Path.Combine(resolvedEtc, "config.default.json"));
    }
}
