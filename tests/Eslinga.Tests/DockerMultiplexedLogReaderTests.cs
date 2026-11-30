using System.Buffers.Binary;
using System.Text;
using Eslinga.Core.Docker;
using Xunit;

namespace Eslinga.Tests;

public sealed class DockerMultiplexedLogReaderTests
{
    [Fact]
    public async Task ReadAsync_SeparatesInterleavedStdoutStderrAndStdin()
    {
        byte[] payload = BuildStream(
            (DockerLogStreamType.Stdout, Encoding.UTF8.GetBytes("hello stdout\n")),
            (DockerLogStreamType.Stderr, Encoding.UTF8.GetBytes("warn stderr\r\n")),
            (DockerLogStreamType.Stdin, Encoding.UTF8.GetBytes("input line\n")),
            (DockerLogStreamType.Stdout, Encoding.UTF8.GetBytes("second stdout\n")));

        await using MemoryStream ms = new(payload);
        List<DockerLogEntry> entries = await CollectAsync(DockerMultiplexedLogReader.ReadAsync(ms));

        Assert.Equal(4, entries.Count);
        Assert.Equal(new DockerLogEntry(DockerLogStreamType.Stdout, "hello stdout"), entries[0]);
        Assert.Equal(new DockerLogEntry(DockerLogStreamType.Stderr, "warn stderr"), entries[1]);
        Assert.Equal(new DockerLogEntry(DockerLogStreamType.Stdin, "input line"), entries[2]);
        Assert.Equal(new DockerLogEntry(DockerLogStreamType.Stdout, "second stdout"), entries[3]);
    }

    [Fact]
    public async Task ReadAsync_ReassemblesFragmentedUtf8AndPartialLinesAcrossFrames()
    {
        byte[] fullLine = Encoding.UTF8.GetBytes("Contenedor áéíóúñ 🐳 listo\n");
        // Split inside a 4-byte UTF-8 emoji sequence and across partial lines.
        int split1 = 15; // inside "áéíóúñ"
        int split2 = fullLine.Length - 4; // inside "🐳"

        byte[] payload = BuildStream(
            (DockerLogStreamType.Stdout, fullLine[..split1]),
            (DockerLogStreamType.Stderr, Encoding.UTF8.GetBytes("err-part1 ")),
            (DockerLogStreamType.Stdout, fullLine[split1..split2]),
            (DockerLogStreamType.Stdout, fullLine[split2..]),
            (DockerLogStreamType.Stderr, Encoding.UTF8.GetBytes("err-part2"))); // no trailing newline -> flushed at EOF

        await using OneByteAtATimeStream stream = new(payload);
        List<DockerLogEntry> entries = await CollectAsync(DockerMultiplexedLogReader.ReadAsync(stream));

        Assert.Equal(2, entries.Count);
        Assert.Equal(DockerLogStreamType.Stdout, entries[0].Stream);
        Assert.Equal("Contenedor áéíóúñ 🐳 listo", entries[0].Text);
        Assert.DoesNotContain('\uFFFD', entries[0].Text);

        Assert.Equal(DockerLogStreamType.Stderr, entries[1].Stream);
        Assert.Equal("err-part1 err-part2", entries[1].Text);
    }

    [Fact]
    public async Task ReadAsync_MultipleLinesInSingleFrameAndTimestamps_ParsedCorrectly()
    {
        byte[] payload = BuildStream(
            (DockerLogStreamType.Stdout, Encoding.UTF8.GetBytes("2026-11-29T18:00:00.123456789Z first\n2026-11-29T18:00:01Z second\n")));

        await using MemoryStream ms = new(payload);
        List<DockerLogEntry> entries = await CollectAsync(
            DockerMultiplexedLogReader.ReadAsync(ms, parseTimestamps: true));

        Assert.Equal(2, entries.Count);
        Assert.Equal("first", entries[0].Text);
        Assert.NotNull(entries[0].Timestamp);
        Assert.Equal(2026, entries[0].Timestamp!.Value.Year);
        Assert.Equal("second", entries[1].Text);
        Assert.Equal(DateTimeOffset.Parse("2026-11-29T18:00:01Z"), entries[1].Timestamp);
    }

    [Fact]
    public async Task ReadRawAsync_ReadsUnframedTtyLines()
    {
        byte[] payload = Encoding.UTF8.GetBytes("line 1\r\nline 2\npartial");
        await using OneByteAtATimeStream stream = new(payload);

        List<DockerLogEntry> entries = await CollectAsync(DockerMultiplexedLogReader.ReadRawAsync(stream));

        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.Equal(DockerLogStreamType.Stdout, e.Stream));
        Assert.Equal("line 1", entries[0].Text);
        Assert.Equal("line 2", entries[1].Text);
        Assert.Equal("partial", entries[2].Text);
    }

    [Fact]
    public async Task ReadAsync_InvalidStreamType_ThrowsInvalidDataException()
    {
        byte[] frame = new byte[9];
        frame[0] = 9; // invalid stream type
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), 1);
        frame[8] = (byte)'a';

        await using MemoryStream ms = new(frame);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await CollectAsync(DockerMultiplexedLogReader.ReadAsync(ms)));
    }

    private static byte[] BuildStream(params (DockerLogStreamType Stream, byte[] Data)[] frames)
    {
        using MemoryStream output = new();
        byte[] header = new byte[8];
        foreach ((DockerLogStreamType stream, byte[] data) in frames)
        {
            Array.Clear(header);
            header[0] = (byte)stream;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), (uint)data.Length);
            output.Write(header);
            output.Write(data);
        }

        return output.ToArray();
    }

    private static async Task<List<DockerLogEntry>> CollectAsync(IAsyncEnumerable<DockerLogEntry> source)
    {
        List<DockerLogEntry> list = [];
        await foreach (DockerLogEntry item in source)
        {
            list.Add(item);
        }

        return list;
    }

    private sealed class OneByteAtATimeStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length || count == 0)
            {
                return 0;
            }

            buffer[offset] = data[_position++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position >= data.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = data[_position++];
            return ValueTask.FromResult(1);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
