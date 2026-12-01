using System.Text.Json;
using Eslinga.Core.Configuration;
using Xunit;

namespace Eslinga.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly string _tempRoot;

    public ConfigurationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eslinga-cfg-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void LoadOrDefault_MergesPartialConfigWithDefaultsAndResolvesPathsRelativeToEtc()
    {
        string etcDir = Path.Combine(_tempRoot, "etc");
        Directory.CreateDirectory(etcDir);

        string partialConfigPath = Path.Combine(etcDir, "config.json");
        File.WriteAllText(partialConfigPath, """
            {
              "distributionName": "custom-docker",
              "paths": {
                "dataVhdx": "..\\runtime\\custom-data.vhdx"
              },
              "windowsCli": {
                "tlsPort": 2476
              }
            }
            """);

        ConfigStore store = new();
        ConfigLoadResult result = store.LoadOrDefault(partialConfigPath);

        Assert.True(result.LoadedFromUserFile);
        Assert.Equal(1, result.Config.SchemaVersion);
        Assert.Equal("custom-docker", result.Config.DistributionName);
        Assert.Equal(2476, result.Config.WindowsCli.TlsPort);
        Assert.Equal("docker-compose.exe", result.Config.WindowsCli.ComposeExecutable);
        Assert.Equal(256, result.Config.Storage.MaximumSizeGB);

        string expectedDataVhdx = Path.GetFullPath(Path.Combine(_tempRoot, "runtime", "custom-data.vhdx"));
        string expectedLogs = Path.GetFullPath(Path.Combine(_tempRoot, "runtime", "logs"));
        Assert.Equal(expectedDataVhdx, result.Paths.DataVhdx);
        Assert.Equal(expectedLogs, result.Paths.Logs);
    }

    [Fact]
    public void LoadRequired_ThrowsConfigNotFoundException_WhenMissing()
    {
        string missingPath = Path.Combine(_tempRoot, "etc", "config.json");
        ConfigStore store = new();

        Assert.Throws<ConfigNotFoundException>(() => store.LoadRequired(missingPath));
    }

    [Fact]
    public void LoadOrDefault_ReturnsDefaults_WhenConfigMissing()
    {
        string etcDir = Path.Combine(_tempRoot, "etc");
        Directory.CreateDirectory(etcDir);
        string missingPath = Path.Combine(etcDir, "config.json");

        ConfigStore store = new();
        ConfigLoadResult result = store.LoadOrDefault(missingPath);

        Assert.False(result.LoadedFromUserFile);
        Assert.Equal("eslinga-marco", result.Config.DistributionName);
        Assert.Equal("Eslinga Gancho", result.Config.StartupTask.Name);
        Assert.Equal(string.Empty, result.Config.LanExposure.TaskName);
        Assert.Equal("Eslinga - LAN exposure", result.Config.LanExposure.RuleNamePrefix);
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempRoot, "runtime", "data.vhdx")), result.Paths.DataVhdx);
    }

    [Fact]
    public void ResolveConfiguredPath_IsIndependentOfCurrentWorkingDirectory_AndExpandsEnvVars()
    {
        string etcDir = Path.Combine(_tempRoot, "workspace", "etc");
        Directory.CreateDirectory(etcDir);

        string originalCwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = Path.GetTempPath();
            string resolved = PathResolver.ResolveConfiguredPath(etcDir, "../runtime/logs");
            string expected = Path.GetFullPath(Path.Combine(_tempRoot, "workspace", "runtime", "logs"));
            Assert.Equal(expected, resolved);

            string envVarName = $"ESLINGA_TEST_DIR_{Guid.NewGuid():N}";
            Environment.SetEnvironmentVariable(envVarName, Path.Combine(_tempRoot, "env-target"));
            try
            {
                string envResolved = PathResolver.ResolveConfiguredPath(etcDir, $"%{envVarName}%\\data.vhdx");
                Assert.Equal(Path.GetFullPath(Path.Combine(_tempRoot, "env-target", "data.vhdx")), envResolved);
            }
            finally
            {
                Environment.SetEnvironmentVariable(envVarName, null);
            }
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public void ConvertToPortablePath_And_ConvertToWslPath_WorkCorrectly()
    {
        string etcDir = Path.Combine(_tempRoot, "etc");
        string dataVhdx = Path.Combine(_tempRoot, "runtime", "data.vhdx");

        string portable = PathResolver.ConvertToPortablePath(etcDir, dataVhdx);
        Assert.Equal(Path.Combine("..", "runtime", "data.vhdx"), portable);

        Assert.Equal("/mnt/d/wsl/bare-wsl-docker/runtime/data.vhdx", PathResolver.ConvertToWslPath(@"D:\wsl\bare-wsl-docker\runtime\data.vhdx"));
        Assert.Throws<ArgumentException>(() => PathResolver.ConvertToWslPath(@"\\server\share\data.vhdx"));
    }

    [Theory]
    [InlineData(2, "bare-docker", "../runtime/data.vhdx", 2376, "schemaVersion")]
    [InlineData(1, "", "../runtime/data.vhdx", 2376, "distributionName")]
    [InlineData(1, "bare-docker", "../runtime/data.img", 2376, ".vhdx")]
    [InlineData(1, "bare-docker", "../runtime/data.vhdx", 70000, "tlsPort")]
    public void ConfigValidator_RejectsInvalidValues(
        int schemaVersion,
        string distro,
        string dataVhdx,
        int tlsPort,
        string expectedErrorFragment)
    {
        EslingaConfig invalid = new()
        {
            SchemaVersion = schemaVersion,
            DistributionName = distro,
            Paths = new PathsConfig { DataVhdx = dataVhdx },
            WindowsCli = new WindowsCliConfig { TlsPort = tlsPort }
        };

        ConfigValidationException ex = Assert.Throws<ConfigValidationException>(() => ConfigValidator.Validate(invalid));
        Assert.Contains(ex.Errors, e => e.Contains(expectedErrorFragment, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveAtomicAsync_PersistsAndRoundTripsUsingSourceGenerator()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        EslingaConfig original = new()
        {
            DistributionName = "roundtrip-docker",
            WindowsCli = new WindowsCliConfig { TlsPort = 2377 },
            Alpine = new AlpineConfig { Version = "3.24.1", Branch = "v3.24" }
        };

        ConfigStore store = new();
        await store.SaveAtomicAsync(configPath, original);

        Assert.True(File.Exists(configPath));
        string raw = await File.ReadAllTextAsync(configPath);
        EslingaConfig? deserialized = JsonSerializer.Deserialize(raw, EslingaJsonContext.Default.EslingaConfig);

        Assert.NotNull(deserialized);
        Assert.Equal("roundtrip-docker", deserialized.DistributionName);
        Assert.Equal(2377, deserialized.WindowsCli.TlsPort);
        Assert.Equal("3.24.1", deserialized.Alpine.Version);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(configPath)!, "*.tmp"));
    }

    [Fact]
    public void LoadRepoDefaultConfig_SucceedsAgainstRepositoryFile()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string defaultPath = Path.Combine(repoRoot, "etc", "config.default.json");
        Assert.True(File.Exists(defaultPath), $"Expected repo default config at {defaultPath}");

        string missingUserPath = Path.Combine(Path.GetDirectoryName(defaultPath)!, $"nonexistent-{Guid.NewGuid():N}.json");
        ConfigStore store = new();
        ConfigLoadResult result = store.LoadOrDefault(missingUserPath, defaultPath);

        Assert.Equal(1, result.Config.SchemaVersion);
        Assert.Equal("eslinga-marco", result.Config.DistributionName);
        Assert.Equal("Eslinga Gancho", result.Config.StartupTask.Name);
        Assert.Equal(string.Empty, result.Config.LanExposure.TaskName);
        Assert.Equal("Eslinga - LAN exposure", result.Config.LanExposure.RuleNamePrefix);
        Assert.Equal(Path.GetFullPath(Path.Combine(repoRoot, "runtime", "data.vhdx")), result.Paths.DataVhdx);
    }
}
