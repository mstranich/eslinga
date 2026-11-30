using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Eslinga.Core.Docker;

/// <summary>
/// Decodes Docker Engine container log streams (8-byte multiplexed binary framing or raw TTY text).
/// </summary>
public static class DockerMultiplexedLogReader
{
    private const int HeaderLength = 8;
    private const int MaxFrameSizeBytes = 16 * 1024 * 1024;
    private const int ReadChunkSize = 8192;

    /// <summary>
    /// Reads a Docker multiplexed stream (<c>application/vnd.docker.multiplexed-stream</c>),
    /// safely reassembling partial frames, fragmented lines, and multi-byte UTF-8 sequences per stream.
    /// </summary>
    public static async IAsyncEnumerable<DockerLogEntry> ReadAsync(
        Stream stream,
        bool parseTimestamps = false,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        byte[] header = new byte[HeaderLength];
        Dictionary<DockerLogStreamType, StreamLineState> states = new()
        {
            [DockerLogStreamType.Stdin] = new StreamLineState(),
            [DockerLogStreamType.Stdout] = new StreamLineState(),
            [DockerLogStreamType.Stderr] = new StreamLineState()
        };

        while (true)
        {
            bool hasHeader = await ReadExactlyOrEofAsync(stream, header, cancellationToken).ConfigureAwait(false);
            if (!hasHeader)
            {
                break;
            }

            byte streamCode = header[0];
            if (streamCode > (byte)DockerLogStreamType.Stderr)
            {
                throw new InvalidDataException($"Unsupported Docker log stream type: {streamCode}.");
            }

            DockerLogStreamType streamType = (DockerLogStreamType)streamCode;
            uint payloadLengthUInt = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));
            if (payloadLengthUInt > MaxFrameSizeBytes)
            {
                throw new InvalidDataException($"Docker log frame size {payloadLengthUInt} exceeds maximum allowed {MaxFrameSizeBytes} bytes.");
            }

            int remaining = (int)payloadLengthUInt;
            if (remaining == 0)
            {
                continue;
            }

            StreamLineState state = states[streamType];
            byte[] readBuffer = ArrayPool<byte>.Shared.Rent(Math.Min(remaining, ReadChunkSize));
            try
            {
                while (remaining > 0)
                {
                    int toRead = Math.Min(remaining, readBuffer.Length);
                    int bytesRead = await stream.ReadAsync(readBuffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        throw new EndOfStreamException("Unexpected end of stream inside Docker multiplexed log frame.");
                    }

                    remaining -= bytesRead;
                    state.AppendBytes(readBuffer.AsSpan(0, bytesRead), flush: false);

                    while (state.TryTakeLine(out string? line))
                    {
                        yield return CreateEntry(streamType, line, parseTimestamps);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(readBuffer);
            }
        }

        foreach (DockerLogStreamType streamType in Enum.GetValues<DockerLogStreamType>())
        {
            StreamLineState state = states[streamType];
            state.Flush();
            while (state.TryTakeLine(out string? line))
            {
                yield return CreateEntry(streamType, line, parseTimestamps);
            }

            if (state.TryTakeRemaining(out string? tail))
            {
                yield return CreateEntry(streamType, tail, parseTimestamps);
            }
        }
    }

    /// <summary>
    /// Reads an unframed raw TTY log stream (<c>application/vnd.docker.raw-stream</c>) as stdout lines.
    /// </summary>
    public static async IAsyncEnumerable<DockerLogEntry> ReadRawAsync(
        Stream stream,
        bool parseTimestamps = false,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        StreamLineState state = new();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
        try
        {
            while (true)
            {
                int bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    break;
                }

                state.AppendBytes(buffer.AsSpan(0, bytesRead), flush: false);
                while (state.TryTakeLine(out string? line))
                {
                    yield return CreateEntry(DockerLogStreamType.Stdout, line, parseTimestamps);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        state.Flush();
        while (state.TryTakeLine(out string? line))
        {
            yield return CreateEntry(DockerLogStreamType.Stdout, line, parseTimestamps);
        }

        if (state.TryTakeRemaining(out string? tail))
        {
            yield return CreateEntry(DockerLogStreamType.Stdout, tail, parseTimestamps);
        }
    }

    private static async ValueTask<bool> ReadExactlyOrEofAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (offset == 0)
                {
                    return false;
                }

                throw new EndOfStreamException("Unexpected end of stream while reading Docker log frame header.");
            }

            offset += read;
        }

        return true;
    }

    private static DockerLogEntry CreateEntry(DockerLogStreamType streamType, string rawLine, bool parseTimestamps)
    {
        if (!parseTimestamps || string.IsNullOrEmpty(rawLine))
        {
            return new DockerLogEntry(streamType, rawLine);
        }

        int spaceIndex = rawLine.IndexOf(' ');
        if (spaceIndex > 0 &&
            DateTimeOffset.TryParse(
                rawLine.AsSpan(0, spaceIndex),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTimeOffset timestamp))
        {
            return new DockerLogEntry(streamType, rawLine[(spaceIndex + 1)..], timestamp);
        }

        return new DockerLogEntry(streamType, rawLine);
    }

    private sealed class StreamLineState
    {
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private readonly StringBuilder _buffer = new();

        public void AppendBytes(ReadOnlySpan<byte> bytes, bool flush)
        {
            int maxChars = Encoding.UTF8.GetMaxCharCount(bytes.Length);
            char[] charBuffer = ArrayPool<char>.Shared.Rent(maxChars);
            try
            {
                int charCount = _decoder.GetChars(bytes, charBuffer, flush);
                if (charCount > 0)
                {
                    _buffer.Append(charBuffer, 0, charCount);
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(charBuffer);
            }
        }

        public void Flush()
        {
            char[] charBuffer = ArrayPool<char>.Shared.Rent(8);
            try
            {
                int charCount = _decoder.GetChars(ReadOnlySpan<byte>.Empty, charBuffer, flush: true);
                if (charCount > 0)
                {
                    _buffer.Append(charBuffer, 0, charCount);
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(charBuffer);
            }
        }

        public bool TryTakeLine(out string line)
        {
            for (int i = 0; i < _buffer.Length; i++)
            {
                if (_buffer[i] == '\n')
                {
                    int length = i > 0 && _buffer[i - 1] == '\r' ? i - 1 : i;
                    line = _buffer.ToString(0, length);
                    _buffer.Remove(0, i + 1);
                    return true;
                }
            }

            line = string.Empty;
            return false;
        }

        public bool TryTakeRemaining(out string line)
        {
            if (_buffer.Length == 0)
            {
                line = string.Empty;
                return false;
            }

            if (_buffer[^1] == '\r')
            {
                _buffer.Length -= 1;
            }

            line = _buffer.ToString();
            _buffer.Clear();
            return line.Length > 0;
        }
    }
}
