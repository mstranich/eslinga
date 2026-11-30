using System.Text;

namespace Eslinga.Core.Logging;

/// <summary>
/// Thread-safe rotating file sink writing <c>app.log</c>, <c>start.log</c>, and <c>expose.log</c> under <c>runtime/logs/</c>.
/// </summary>
public sealed class RotatingFileLogSink : IEslingaLogSink
{
    public const long DefaultMaxFileBytes = 5L * 1024 * 1024;
    public const int DefaultMaxRetainedFiles = 5;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _logsDirectory;
    private readonly long _maxFileBytes;
    private readonly int _maxRetainedFiles;
    private readonly Lock _sync = new();

    public RotatingFileLogSink(
        string logsDirectory,
        long maxFileBytes = DefaultMaxFileBytes,
        int maxRetainedFiles = DefaultMaxRetainedFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        if (maxFileBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes), "Max file size must be greater than zero.");
        }

        if (maxRetainedFiles < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetainedFiles), "At least one retained log file must be allowed.");
        }

        _logsDirectory = Path.GetFullPath(logsDirectory);
        _maxFileBytes = maxFileBytes;
        _maxRetainedFiles = maxRetainedFiles;
    }

    public static string GetChannelFileName(LogChannel channel) => channel switch
    {
        LogChannel.App => "app.log",
        LogChannel.Start => "start.log",
        LogChannel.Expose => "expose.log",
        _ => "app.log"
    };

    public string GetChannelFilePath(LogChannel channel)
        => Path.Combine(_logsDirectory, GetChannelFileName(channel));

    public void Write(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        string line = entry.FormatLine() + Environment.NewLine;
        byte[] bytes = Utf8NoBom.GetBytes(line);
        string targetPath = GetChannelFilePath(entry.Channel);

        lock (_sync)
        {
            Directory.CreateDirectory(_logsDirectory);
            RotateIfNeeded(targetPath, bytes.Length);

            using FileStream fs = new(targetPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            fs.Write(bytes);
            fs.Flush();
        }
    }

    private void RotateIfNeeded(string targetPath, int incomingBytes)
    {
        FileInfo info = new(targetPath);
        if (!info.Exists || info.Length == 0 || info.Length + incomingBytes <= _maxFileBytes)
        {
            return;
        }

        string oldest = $"{targetPath}.{_maxRetainedFiles}";
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (int index = _maxRetainedFiles - 1; index >= 1; index--)
        {
            string source = $"{targetPath}.{index}";
            string destination = $"{targetPath}.{index + 1}";
            if (File.Exists(source))
            {
                File.Move(source, destination, overwrite: true);
            }
        }

        File.Move(targetPath, $"{targetPath}.1", overwrite: true);
    }
}
