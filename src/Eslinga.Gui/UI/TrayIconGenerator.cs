using System.Buffers.Binary;
using System.IO.Compression;
using Avalonia.Controls;

namespace Eslinga.Gui.UI;

public enum TrayEngineState
{
    Stopped,
    Transitioning,
    Running,
    Warning
}

/// <summary>
/// Generates lightweight in-memory 32x32 PNG tray icons representing Eslinga's current state.
/// </summary>
public static class TrayIconGenerator
{
    private const int Size = 32;

    public static WindowIcon CreateIcon(TrayEngineState state)
    {
        byte[] pngBytes = BuildPngBytes(state);
        using MemoryStream stream = new(pngBytes);
        return new WindowIcon(stream);
    }

    internal static byte[] BuildPngBytes(TrayEngineState state)
    {
        byte[] rawRows = new byte[Size * (1 + Size * 4)];
        (byte dotR, byte dotG, byte dotB) = state switch
        {
            TrayEngineState.Running => ((byte)34, (byte)197, (byte)94),
            TrayEngineState.Transitioning => ((byte)245, (byte)158, (byte)11),
            TrayEngineState.Warning => ((byte)239, (byte)68, (byte)68),
            _ => ((byte)148, (byte)163, (byte)184)
        };

        for (int y = 0; y < Size; y++)
        {
            int rowOffset = y * (1 + Size * 4);
            rawRows[rowOffset] = 0; // Filter type 0 (None)

            for (int x = 0; x < Size; x++)
            {
                (byte r, byte g, byte b, byte a) = SamplePixel(x, y, dotR, dotG, dotB);
                int px = rowOffset + 1 + x * 4;
                rawRows[px] = r;
                rawRows[px + 1] = g;
                rawRows[px + 2] = b;
                rawRows[px + 3] = a;
            }
        }

        using MemoryStream ms = new();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], Size);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], Size);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 6;  // RGBA
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace
        WriteChunk(ms, "IHDR"u8, ihdr);

        byte[] compressed;
        using (MemoryStream zlibMs = new())
        {
            using (ZLibStream zlib = new(zlibMs, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(rawRows);
            }

            compressed = zlibMs.ToArray();
        }

        WriteChunk(ms, "IDAT"u8, compressed);
        WriteChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static (byte R, byte G, byte B, byte A) SamplePixel(int x, int y, byte dotR, byte dotG, byte dotB)
    {
        // Status dot in bottom-right corner
        double dx = x - 24.5;
        double dy = y - 24.5;
        double distSq = dx * dx + dy * dy;
        if (distSq <= 22.0)
        {
            return distSq <= 14.5
                ? (dotR, dotG, dotB, (byte)255)
                : ((byte)18, (byte)24, (byte)38, (byte)255);
        }

        // Minimal rounded square badge background
        bool inBadge = x >= 2 && x <= 28 && y >= 2 && y <= 28 &&
                       !((x < 5 || x > 25) && (y < 5 || y > 25) &&
                         (Math.Pow(Math.Max(5 - x, x - 25), 2) + Math.Pow(Math.Max(5 - y, y - 25), 2) > 9));

        if (!inBadge)
        {
            return (0, 0, 0, 0);
        }

        // Minimal lifting-sling / rigging triangle + base bar in crisp light ink
        bool isHookRing = Math.Abs(x - 15) <= 2 && Math.Abs(y - 6) <= 2 && !(x == 15 && y == 6);
        bool isApexStem = x == 15 && y >= 8 && y <= 11;
        bool isLeftSling = y >= 11 && y <= 18 && Math.Abs((x - 15) + (y - 11) * 0.85) <= 1.2;
        bool isRightSling = y >= 11 && y <= 18 && Math.Abs((x - 15) - (y - 11) * 0.85) <= 1.2;
        bool isContainerBar = x >= 7 && x <= 23 && y >= 18 && y <= 23;

        if (isHookRing || isApexStem || isLeftSling || isRightSling || isContainerBar)
        {
            return (241, 245, 249, 255);
        }

        return (30, 41, 59, 245);
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);

        uint crc = 0xFFFFFFFF;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        crc ^= 0xFFFFFFFF;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return crc;
    }
}
