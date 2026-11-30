using Eslinga.Core.Logging;
using Xunit;

namespace Eslinga.Tests;

public sealed class LoggingTests : IDisposable
{
    private readonly string _tempLogsDir;

    public LoggingTests()
    {
        _tempLogsDir = Path.Combine(Path.GetTempPath(), $"eslinga-log-tests-{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempLogsDir))
        {
            Directory.Delete(_tempLogsDir, recursive: true);
        }
    }

    [Fact]
    public void Logger_WritesDistinctChannelFilesAndDispatchesToConsoleSink()
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();

        RotatingFileLogSink fileSink = new(_tempLogsDir);
        ConsoleLogSink consoleSink = new(stdout, stderr);
        using EslingaLogger logger = new([fileSink, consoleSink], LogLevel.Debug);

        List<LogEntry> observed = [];
        logger.EntryWritten += observed.Add;

        logger.Info(LogChannel.App, "core", "App started");
        logger.Info(LogChannel.Start, "engine", "Engine starting");
        logger.Warning(LogChannel.Expose, "lan", "Port conflict detected");

        Assert.True(File.Exists(Path.Combine(_tempLogsDir, "app.log")));
        Assert.True(File.Exists(Path.Combine(_tempLogsDir, "start.log")));
        Assert.True(File.Exists(Path.Combine(_tempLogsDir, "expose.log")));

        Assert.Contains("App started", File.ReadAllText(Path.Combine(_tempLogsDir, "app.log")));
        Assert.Contains("Engine starting", File.ReadAllText(Path.Combine(_tempLogsDir, "start.log")));
        Assert.Contains("Port conflict detected", File.ReadAllText(Path.Combine(_tempLogsDir, "expose.log")));

        Assert.Contains("App started", stdout.ToString());
        Assert.Contains("Port conflict detected", stderr.ToString());
        Assert.Equal(3, observed.Count);
    }

    [Fact]
    public void RotatingFileLogSink_RotatesFilesAndCapsRetainedCount()
    {
        RotatingFileLogSink sink = new(_tempLogsDir, maxFileBytes: 180, maxRetainedFiles: 2);
        using EslingaLogger logger = new([sink]);

        for (int i = 0; i < 12; i++)
        {
            logger.Info(LogChannel.App, "rotation", $"Log entry number {i:D2} with enough padding text to trigger rotation.");
        }

        string baseLog = Path.Combine(_tempLogsDir, "app.log");
        Assert.True(File.Exists(baseLog));
        Assert.True(File.Exists($"{baseLog}.1"));
        Assert.True(File.Exists($"{baseLog}.2"));
        Assert.False(File.Exists($"{baseLog}.3"));
    }
}
