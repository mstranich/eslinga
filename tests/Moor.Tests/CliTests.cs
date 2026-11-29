using System.Text.Json;
using Moor.App;
using Xunit;

namespace Moor.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string _tempRoot;

    public CliTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"moor-cli-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempRoot, "etc"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Parse_EmptyArgs_SelectsGuiMode()
    {
        CliParseResult result = CliParser.Parse([]);
        Assert.Equal(CliMode.Gui, result.Mode);
    }

    [Theory]
    [InlineData(new[] { "--help" }, CliMode.Help)]
    [InlineData(new[] { "-h" }, CliMode.Help)]
    [InlineData(new[] { "--version" }, CliMode.Version)]
    [InlineData(new[] { "-v" }, CliMode.Version)]
    public void Parse_HelpAndVersionFlags_Work(string[] args, CliMode expectedMode)
    {
        CliParseResult result = CliParser.Parse(args);
        Assert.Equal(expectedMode, result.Mode);
    }

    [Theory]
    [InlineData("install", new[] { "install", "--data-vhdx-path", @"C:\data\docker.vhdx", "--non-interactive" })]
    [InlineData("install", new[] { "install", "-DataVhdxPath", @"C:\data\docker.vhdx", "-NonInteractive" })]
    [InlineData("uninstall", new[] { "uninstall", "--delete-docker-data", "--remove-configuration" })]
    [InlineData("uninstall", new[] { "uninstall", "-DeleteDockerData", "-RemoveConfiguration" })]
    [InlineData("start", new[] { "start", "-NonInteractive" })]
    [InlineData("update", new[] { "update", "--skip-backup" })]
    [InlineData("enable", new[] { "enable" })]
    [InlineData("disable", new[] { "disable" })]
    [InlineData("stop", new[] { "stop", "--force" })]
    [InlineData("restart", new[] { "restart", "-Force" })]
    [InlineData("expose", new[] { "expose", "--watch" })]
    [InlineData("expose", new[] { "expose", "-Clear" })]
    [InlineData("status", new[] { "status", "--json" })]
    public void Parse_AllCommandsAndFlags_Succeed(string expectedCommand, string[] args)
    {
        CliParseResult result = CliParser.Parse(args);
        Assert.Equal(CliMode.Command, result.Mode);
        Assert.Equal(expectedCommand, result.Command);
    }

    [Theory]
    [InlineData("unknowncmd")]
    [InlineData("install", "--force")]
    [InlineData("stop", "--skip-backup")]
    [InlineData("install", "--data-vhdx-path")]
    [InlineData("--config")]
    public void Parse_InvalidCommandOrFlags_ReturnsError(params string[] args)
    {
        CliParseResult result = CliParser.Parse(args);
        Assert.Equal(CliMode.Error, result.Mode);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void Dispatcher_StatusJson_OutputsValidReport()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        File.WriteAllText(configPath, """
            {
              "distributionName": "status-distro"
            }
            """);

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliDispatcher dispatcher = new(stdout: stdout, stderr: stderr, workspaceBaseOverride: _tempRoot);

        int exitCode = dispatcher.Execute(["status", "--config", configPath, "--json"]);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());

        StatusReportDto? report = JsonSerializer.Deserialize(stdout.ToString(), AppJsonContext.Default.StatusReportDto);
        Assert.NotNull(report);
        Assert.True(report.ConfigExists);
        Assert.True(report.ConfigValid);
        Assert.Equal("status-distro", report.DistributionName);
        Assert.NotNull(report.ResolvedPaths);
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempRoot, "runtime", "data.vhdx")), report.ResolvedPaths.DataVhdx);
    }

    [Fact]
    public void Dispatcher_PendingEngineCommand_LogsWarningAndReturnsExitCode2()
    {
        string configPath = Path.Combine(_tempRoot, "etc", "config.json");
        File.WriteAllText(configPath, """{ "distributionName": "bare-docker" }""");

        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliDispatcher dispatcher = new(stdout: stdout, stderr: stderr, workspaceBaseOverride: _tempRoot);

        int exitCode = dispatcher.Execute(["start", "--config", configPath, "--non-interactive"]);

        Assert.Equal(2, exitCode);
        Assert.Contains("specs 002-004", stderr.ToString());
        Assert.True(File.Exists(Path.Combine(_tempRoot, "runtime", "logs", "start.log")));
    }
}
