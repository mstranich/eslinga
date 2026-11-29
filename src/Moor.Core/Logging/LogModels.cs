namespace Moor.Core.Logging;

public enum LogChannel
{
    App,
    Start,
    Expose
}

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

public sealed record LogEntry(
    DateTimeOffset Timestamp,
    LogChannel Channel,
    LogLevel Level,
    string Category,
    string Message)
{
    public string FormatLine()
        => $"{Timestamp:O} [{Level}] [{Category}] {Message}";
}

public interface IMoorLogSink
{
    void Write(LogEntry entry);
}

public interface IMoorLogger
{
    event Action<LogEntry>? EntryWritten;
    void Log(LogChannel channel, LogLevel level, string category, string message);
}

public static class MoorLoggerExtensions
{
    public static void Debug(this IMoorLogger logger, LogChannel channel, string category, string message)
        => logger.Log(channel, LogLevel.Debug, category, message);

    public static void Info(this IMoorLogger logger, LogChannel channel, string category, string message)
        => logger.Log(channel, LogLevel.Info, category, message);

    public static void Warning(this IMoorLogger logger, LogChannel channel, string category, string message)
        => logger.Log(channel, LogLevel.Warning, category, message);

    public static void Error(this IMoorLogger logger, LogChannel channel, string category, string message)
        => logger.Log(channel, LogLevel.Error, category, message);
}
