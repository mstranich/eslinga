namespace Eslinga.Core.Logging;

/// <summary>
/// Writes structured log entries to standard output and standard error streams.
/// </summary>
public sealed class ConsoleLogSink : IEslingaLogSink
{
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly Lock _sync = new();

    public ConsoleLogSink(TextWriter? stdout = null, TextWriter? stderr = null)
    {
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
    }

    public void Write(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string formatted = entry.FormatLine();
        TextWriter target = entry.Level >= LogLevel.Warning ? _stderr : _stdout;

        lock (_sync)
        {
            target.WriteLine(formatted);
        }
    }
}
