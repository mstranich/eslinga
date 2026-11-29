using Moor.Core.Configuration;

namespace Moor.Core.Engine;

public interface IEnvironmentVariableService
{
    string? GetVariable(string name, EnvironmentVariableTarget target);
    void SetVariable(string name, string? value, EnvironmentVariableTarget target);
    string GetDockerHostValue(MoorConfig config);
    void SetDockerClientEnvironment(MoorConfig config, ResolvedConfigPaths paths, bool persist);
    void SetComposeWindowsPathConversion();
    void ClearManagedEnvironment(MoorConfig config);
    void AddDirectoryToUserPath(string directory);
    void RefreshProcessPath();
}

/// <summary>
/// Manages process and user-scoped environment variables for Docker CLI and Compose interoperability.
/// </summary>
public sealed class EnvironmentVariableService : IEnvironmentVariableService
{
    public string? GetVariable(string name, EnvironmentVariableTarget target)
        => Environment.GetEnvironmentVariable(name, target);

    public void SetVariable(string name, string? value, EnvironmentVariableTarget target)
        => Environment.SetEnvironmentVariable(name, value, target);

    public string GetDockerHostValue(MoorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return $"tcp://127.0.0.1:{config.WindowsCli.TlsPort}";
    }

    public void SetDockerClientEnvironment(MoorConfig config, ResolvedConfigPaths paths, bool persist)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(paths);

        string hostValue = GetDockerHostValue(config);
        string certPath = Path.GetFullPath(paths.ClientCertificates);

        SetVariable("DOCKER_HOST", hostValue, EnvironmentVariableTarget.Process);
        SetVariable("DOCKER_TLS_VERIFY", "1", EnvironmentVariableTarget.Process);
        SetVariable("DOCKER_CERT_PATH", certPath, EnvironmentVariableTarget.Process);

        if (persist)
        {
            SetVariable("DOCKER_HOST", hostValue, EnvironmentVariableTarget.User);
            SetVariable("DOCKER_TLS_VERIFY", "1", EnvironmentVariableTarget.User);
            SetVariable("DOCKER_CERT_PATH", certPath, EnvironmentVariableTarget.User);
        }
    }

    public void SetComposeWindowsPathConversion()
    {
        SetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", "1", EnvironmentVariableTarget.Process);
        SetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", "1", EnvironmentVariableTarget.User);

        if (!string.Equals(GetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", EnvironmentVariableTarget.User), "1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Could not persist COMPOSE_CONVERT_WINDOWS_PATHS=1 for the current user.");
        }
    }

    public void ClearManagedEnvironment(MoorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        string expectedHost = GetDockerHostValue(config);
        string? configuredUserHost = GetVariable("DOCKER_HOST", EnvironmentVariableTarget.User);
        if (string.Equals(configuredUserHost, expectedHost, StringComparison.OrdinalIgnoreCase))
        {
            SetVariable("DOCKER_HOST", null, EnvironmentVariableTarget.User);
            SetVariable("DOCKER_TLS_VERIFY", null, EnvironmentVariableTarget.User);
            SetVariable("DOCKER_CERT_PATH", null, EnvironmentVariableTarget.User);
        }

        string? composePathConversion = GetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", EnvironmentVariableTarget.User);
        if (string.Equals(composePathConversion, "1", StringComparison.Ordinal))
        {
            SetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", null, EnvironmentVariableTarget.User);
        }
    }

    public void AddDirectoryToUserPath(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        string fullDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? userPath = GetVariable("Path", EnvironmentVariableTarget.User);
        string[] entries = (userPath ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        bool alreadyPresent = entries.Any(entry =>
        {
            try
            {
                string expanded = Environment.ExpandEnvironmentVariables(entry);
                string normalized = Path.GetFullPath(expanded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(normalized, fullDirectory, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        });

        if (alreadyPresent)
        {
            return;
        }

        string updatedPath = string.Join(';', entries.Append(fullDirectory));
        SetVariable("Path", updatedPath, EnvironmentVariableTarget.User);
    }

    public void RefreshProcessPath()
    {
        string machinePath = GetVariable("Path", EnvironmentVariableTarget.Machine) ?? string.Empty;
        string userPath = GetVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty;
        string combined = string.IsNullOrEmpty(machinePath)
            ? userPath
            : string.IsNullOrEmpty(userPath)
                ? machinePath
                : $"{machinePath};{userPath}";
        SetVariable("Path", combined, EnvironmentVariableTarget.Process);
    }
}
