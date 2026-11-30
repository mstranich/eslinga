namespace Eslinga.Core.Logging;

/// <summary>
/// Unified logger dispatching entries to all configured sinks and live UI/CLI subscribers.
/// </summary>
public sealed class EslingaLogger : IEslingaLogger, IDisposable
{
    private readonly IReadOnlyList<IEslingaLogSink> _sinks;
    private readonly LogLevel _minimumLevel;

    public event Action<LogEntry>? EntryWritten;

    public EslingaLogger(IEnumerable<IEslingaLogSink> sinks, LogLevel minimumLevel = LogLevel.Info)
    {
        ArgumentNullException.ThrowIfNull(sinks);
        _sinks = sinks.ToArray();
        _minimumLevel = minimumLevel;
    }

    public void Log(LogChannel channel, LogLevel level, string category, string message)
    {
        if (level < _minimumLevel)
        {
            return;
        }

        LogEntry entry = new(
            Timestamp: DateTimeOffset.Now,
            Channel: channel,
            Level: level,
            Category: string.IsNullOrWhiteSpace(category) ? "eslinga" : category,
            Message: message ?? string.Empty);

        foreach (IEslingaLogSink sink in _sinks)
        {
            sink.Write(entry);
        }

        EntryWritten?.Invoke(entry);
    }

    public void Dispose()
    {
        foreach (IEslingaLogSink sink in _sinks)
        {
            if (sink is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
