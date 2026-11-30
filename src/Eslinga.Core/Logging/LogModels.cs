namespace Eslinga.Core.Logging;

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

public interface IEslingaLogSink
{
    void Write(LogEntry entry);
}

public interface IEslingaLogger
{
    event Action<LogEntry>? EntryWritten;
    void Log(LogChannel channel, LogLevel level, string category, string message);
}

public static class EslingaLoggerExtensions
{
    public static void Debug(this IEslingaLogger logger, LogChannel channel, string category, string message)
        => logger.Log(channel, LogLevel.Debug, category, message);

    public static void Info(this IEslingaLogger logger, LogChannel channel, string category, string message)
        => logger.Log(channel, LogLevel.Info, category, message);

    public static void Warning(this IEslingaLogger logger, LogChannel channel, string category, string message)
        => logger.Log(channel, LogLevel.Warning, category, message);

    public static void Error(this IEslingaLogger logger, LogChannel channel, string category, string message)
        => logger.Log(channel, LogLevel.Error, category, message);
}
