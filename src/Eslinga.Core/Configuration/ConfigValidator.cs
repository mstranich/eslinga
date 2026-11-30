namespace Eslinga.Core.Configuration;

/// <summary>
/// Exception thrown when configuration validation fails with one or more actionable errors.
/// </summary>
public sealed class ConfigValidationException : Exception
{
    public IReadOnlyList<string> Errors { get; }

    public ConfigValidationException(IReadOnlyList<string> errors)
        : base($"Configuration validation failed: {string.Join("; ", errors)}")
    {
        Errors = errors;
    }
}

/// <summary>
/// Validates <see cref="EslingaConfig"/> values against schema v1 invariants.
/// </summary>
public static class ConfigValidator
{
    public const int SupportedSchemaVersion = 1;

    public static void Validate(EslingaConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        List<string> errors = [];

        if (config.SchemaVersion != SupportedSchemaVersion)
        {
            errors.Add($"Unsupported schemaVersion: {config.SchemaVersion}. Expected {SupportedSchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(config.DistributionName))
        {
            errors.Add("distributionName must not be empty.");
        }

        ValidateRequiredPath(config.Paths.DistributionDirectory, "paths.distributionDirectory", errors);
        ValidateRequiredPath(config.Paths.DataVhdx, "paths.dataVhdx", errors);
        if (!string.IsNullOrWhiteSpace(config.Paths.DataVhdx) &&
            !config.Paths.DataVhdx.Trim().EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("paths.dataVhdx must end in .vhdx.");
        }

        ValidateRequiredPath(config.Paths.Downloads, "paths.downloads", errors);
        ValidateRequiredPath(config.Paths.Logs, "paths.logs", errors);
        ValidateRequiredPath(config.Paths.Backups, "paths.backups", errors);
        ValidateRequiredPath(config.Paths.ClientCertificates, "paths.clientCertificates", errors);

        if (config.Storage.MaximumSizeGB <= 0)
        {
            errors.Add("storage.maximumSizeGB must be greater than 0.");
        }

        if (string.IsNullOrWhiteSpace(config.Storage.Label))
        {
            errors.Add("storage.label must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(config.Storage.MountPoint) || !config.Storage.MountPoint.StartsWith('/'))
        {
            errors.Add("storage.mountPoint must be an absolute Linux path starting with '/'.");
        }

        if (string.IsNullOrWhiteSpace(config.Storage.DockerDataRoot) || !config.Storage.DockerDataRoot.StartsWith('/'))
        {
            errors.Add("storage.dockerDataRoot must be an absolute Linux path starting with '/'.");
        }

        if (string.IsNullOrWhiteSpace(config.StartupTask.Name))
        {
            errors.Add("startupTask.name must not be empty.");
        }

        if (config.StartupTask.DelaySeconds < 0)
        {
            errors.Add("startupTask.delaySeconds must be 0 or greater.");
        }

        if (string.IsNullOrWhiteSpace(config.LanExposure.TaskName))
        {
            errors.Add("lanExposure.taskName must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(config.LanExposure.RuleNamePrefix))
        {
            errors.Add("lanExposure.ruleNamePrefix must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(config.LanExposure.FirewallProfile))
        {
            errors.Add("lanExposure.firewallProfile must not be empty.");
        }

        if (config.WindowsCli.TlsPort is < 1 or > 65535)
        {
            errors.Add("windowsCli.tlsPort must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(config.WindowsCli.ComposeExecutable))
        {
            errors.Add("windowsCli.composeExecutable must not be empty.");
        }

        if (config.Tls.ValidityDays <= 0)
        {
            errors.Add("tls.validityDays must be greater than 0.");
        }

        if (string.IsNullOrWhiteSpace(config.Alpine.Mirror))
        {
            errors.Add("alpine.mirror must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(config.Alpine.ReleaseChannel))
        {
            errors.Add("alpine.releaseChannel must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(config.Alpine.Architecture))
        {
            errors.Add("alpine.architecture must not be empty.");
        }

        if (errors.Count > 0)
        {
            throw new ConfigValidationException(errors);
        }
    }

    private static void ValidateRequiredPath(string? value, string fieldName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{fieldName} must not be empty.");
        }
    }
}
