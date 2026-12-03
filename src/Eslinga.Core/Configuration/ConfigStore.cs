using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eslinga.Core.Configuration;

/// <summary>
/// Exception thrown when a required <c>etc/config.json</c> file does not exist.
/// </summary>
public sealed class ConfigNotFoundException : FileNotFoundException
{
    public ConfigNotFoundException(string configPath)
        : base($"Configuration file does not exist at '{configPath}'. Run 'eslinga install' first.", configPath)
    {
    }
}

/// <summary>
/// Result of loading and resolving a <see cref="EslingaConfig"/>.
/// </summary>
public sealed record ConfigLoadResult(
    EslingaConfig Config,
    ResolvedConfigPaths Paths,
    string ConfigPath,
    string EtcDirectory,
    bool LoadedFromUserFile);

/// <summary>
/// Loads, merges with defaults, validates, and atomically persists <c>etc/config.json</c>.
/// </summary>
public sealed class ConfigStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonDocumentOptions ParseDocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Loads <paramref name="configPath"/>, throwing <see cref="ConfigNotFoundException"/> if it is missing.
    /// </summary>
    public ConfigLoadResult LoadRequired(string configPath, string? defaultConfigPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        string fullConfigPath = Path.GetFullPath(configPath);

        if (!File.Exists(fullConfigPath))
        {
            throw new ConfigNotFoundException(fullConfigPath);
        }

        return LoadInternal(fullConfigPath, defaultConfigPath, allowMissingUserConfig: false);
    }

    /// <summary>
    /// Loads <paramref name="configPath"/> if present, or falls back to defaults if it does not exist.
    /// </summary>
    public ConfigLoadResult LoadOrDefault(string configPath, string? defaultConfigPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        string fullConfigPath = Path.GetFullPath(configPath);
        return LoadInternal(fullConfigPath, defaultConfigPath, allowMissingUserConfig: true);
    }

    /// <summary>
    /// Validates and atomically writes <paramref name="config"/> to <paramref name="configPath"/> using UTF-8 (no BOM).
    /// </summary>
    public void SaveAtomic(string configPath, EslingaConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(config);

        ConfigValidator.Validate(config);

        string fullPath = Path.GetFullPath(configPath);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"Invalid configuration path: {configPath}", nameof(configPath));
        Directory.CreateDirectory(directory);

        string json = JsonSerializer.Serialize(config, EslingaJsonContext.Default.EslingaConfig) + Environment.NewLine;
        string tempPath = Path.Combine(directory, $"{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (FileStream fs = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, FileOptions.WriteThrough))
            using (StreamWriter writer = new(fs, Utf8NoBom))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Validates and asynchronously atomically writes <paramref name="config"/> to <paramref name="configPath"/>.
    /// </summary>
    public async Task SaveAtomicAsync(string configPath, EslingaConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(config);

        ConfigValidator.Validate(config);

        string fullPath = Path.GetFullPath(configPath);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"Invalid configuration path: {configPath}", nameof(configPath));
        Directory.CreateDirectory(directory);

        string json = JsonSerializer.Serialize(config, EslingaJsonContext.Default.EslingaConfig) + Environment.NewLine;
        byte[] bytes = Utf8NoBom.GetBytes(json);
        string tempPath = Path.Combine(directory, $"{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (FileStream fs = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true))
            {
                await fs.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private static ConfigLoadResult LoadInternal(string fullConfigPath, string? defaultConfigPath, bool allowMissingUserConfig)
    {
        string etcDirectory = Path.GetDirectoryName(fullConfigPath)
            ?? throw new ArgumentException($"Invalid configuration path: {fullConfigPath}", nameof(fullConfigPath));

        string resolvedDefaultPath = string.IsNullOrWhiteSpace(defaultConfigPath)
            ? Path.Combine(etcDirectory, "config.default.json")
            : Path.GetFullPath(defaultConfigPath);

        JsonObject defaultsObj = LoadDefaultsObject(resolvedDefaultPath);

        bool loadedFromUserFile = File.Exists(fullConfigPath);
        JsonObject mergedObj;
        if (loadedFromUserFile)
        {
            string rawUserJson = File.ReadAllText(fullConfigPath, Encoding.UTF8);
            JsonNode? parsedUser = JsonNode.Parse(rawUserJson, documentOptions: ParseDocumentOptions);
            if (parsedUser is not JsonObject userObj)
            {
                throw new ConfigValidationException(["Configuration root must be a JSON object."]);
            }

            MergeMissingDefaults(userObj, defaultsObj);
            mergedObj = userObj;
        }
        else if (allowMissingUserConfig)
        {
            mergedObj = defaultsObj;
        }
        else
        {
            throw new ConfigNotFoundException(fullConfigPath);
        }

        EslingaConfig config = mergedObj.Deserialize(EslingaJsonContext.Default.EslingaConfig)
            ?? throw new ConfigValidationException(["Failed to deserialize configuration JSON."]);

        ConfigValidator.Validate(config);
        ResolvedConfigPaths resolvedPaths = PathResolver.ResolveAll(config, etcDirectory);

        return new ConfigLoadResult(
            Config: config,
            Paths: resolvedPaths,
            ConfigPath: fullConfigPath,
            EtcDirectory: etcDirectory,
            LoadedFromUserFile: loadedFromUserFile);
    }

    private const string EmbeddedDefaultConfigResourceName = "Eslinga.Core.Configuration.config.default.json";

    private static JsonObject LoadDefaultsObject(string defaultConfigPath)
    {
        if (!string.IsNullOrWhiteSpace(defaultConfigPath) && File.Exists(defaultConfigPath))
        {
            string rawDefaults = File.ReadAllText(defaultConfigPath, Encoding.UTF8);
            if (JsonNode.Parse(rawDefaults, documentOptions: ParseDocumentOptions) is JsonObject parsedDefaults)
            {
                return MergeWithCodeFallback(parsedDefaults);
            }
        }

        using Stream? embeddedStream = typeof(ConfigStore).Assembly.GetManifestResourceStream(EmbeddedDefaultConfigResourceName);
        if (embeddedStream is not null)
        {
            using StreamReader reader = new(embeddedStream, Encoding.UTF8);
            string rawEmbedded = reader.ReadToEnd();
            if (JsonNode.Parse(rawEmbedded, documentOptions: ParseDocumentOptions) is JsonObject parsedEmbedded)
            {
                return MergeWithCodeFallback(parsedEmbedded);
            }
        }

        JsonNode? defaultNode = JsonSerializer.SerializeToNode(EslingaConfig.CreateDefault(), EslingaJsonContext.Default.EslingaConfig);
        return defaultNode as JsonObject ?? new JsonObject();
    }

    private static JsonObject MergeWithCodeFallback(JsonObject parsedDefaults)
    {
        JsonNode? fallbackNode = JsonSerializer.SerializeToNode(EslingaConfig.CreateDefault(), EslingaJsonContext.Default.EslingaConfig);
        if (fallbackNode is JsonObject fallbackObj)
        {
            MergeMissingDefaults(parsedDefaults, fallbackObj);
        }

        return parsedDefaults;
    }

    private static void MergeMissingDefaults(JsonObject target, JsonObject defaults)
    {
        foreach (KeyValuePair<string, JsonNode?> property in defaults)
        {
            if (!target.TryGetPropertyValue(property.Key, out JsonNode? existing))
            {
                target[property.Key] = property.Value?.DeepClone();
                continue;
            }

            if (existing is JsonObject existingChild && property.Value is JsonObject defaultChild)
            {
                MergeMissingDefaults(existingChild, defaultChild);
            }
        }
    }

    private static void TryDeleteFile(string path)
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
            // Best-effort cleanup for temporary files.
        }
    }
}
