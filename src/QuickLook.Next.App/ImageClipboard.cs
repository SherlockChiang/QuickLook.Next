using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace QuickLook.Next.App;

/// <summary>
/// Puts decoded pixels on the Windows clipboard. The system owns the memory afterwards, so the
/// image stays available after the preview closes. Input is premultiplied BGRA, top row first.
/// </summary>
internal static class ImageClipboard
{
    internal const uint FormatDib = 8;
    internal const uint FormatDibV5 = 17;
    private const int DibHeaderBytes = 40;
    private const int DibV5HeaderBytes = 124;

    /// <summary>One clipboard format in movable global memory, owned here until the clipboard takes it.</summary>
    internal sealed class Block(uint format, nint memory) : IDisposable
    {
        private nint _memory = memory;
        public uint Format { get; } = format;

        public void SetOnOpenClipboard()
        {
            if (SetClipboardData(Format, _memory) == 0)
                throw new Win32Exception();
            _memory = 0;
        }

        public void Dispose()
        {
            if (_memory != 0)
                GlobalFree(_memory);
            _memory = 0;
        }
    }

    /// <summary>Safe on a background thread; a large photo takes noticeable time.</summary>
    public static IReadOnlyList<Block> Prepare(ReadOnlySpan<byte> bgra, int width, int height, int quarterTurns)
    {
        // Every program reads the opaque picture. Only transparent images need the second format.
        var blocks = new List<Block> { Fill(FormatDib, bgra, width, height, quarterTurns) };
        try
        {
            if (HasTransparency(bgra))
                blocks.Add(Fill(FormatDibV5, bgra, width, height, quarterTurns));
            return blocks;
        }
        catch
        {
            blocks[0].Dispose();
            throw;
        }
    }

    /// <summary>Consumes the blocks. Another program may hold the clipboard for a moment.</summary>
    public static async Task SetAsync(nint window, IReadOnlyList<Block> blocks, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int attempt = 0; !OpenClipboard(window); attempt++)
            {
                if (attempt == 10)
                    throw new Win32Exception();
                await Task.Delay(50, cancellationToken);
            }
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!EmptyClipboard())
                    throw new Win32Exception();
                foreach (Block block in blocks)
                    block.SetOnOpenClipboard();
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            foreach (Block block in blocks)
                block.Dispose();
        }
    }

    internal static bool HasTransparency(ReadOnlySpan<byte> bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
            if (bgra[i] != 255)
                return true;
        return false;
    }

    internal static byte[] Write(uint format, ReadOnlySpan<byte> bgra, int width, int height, int quarterTurns)
    {
        var bytes = new byte[Length(format, width, height, quarterTurns)];
        Write(format, bgra, width, height, quarterTurns, bytes);
        return bytes;
    }

    private static unsafe Block Fill(uint format, ReadOnlySpan<byte> bgra, int width, int height, int quarterTurns)
    {
        int length = Length(format, width, height, quarterTurns);
        nint memory = GlobalAlloc(2 /* GMEM_MOVEABLE */, (nuint)length);
        if (memory == 0)
            throw new Win32Exception();
        var block = new Block(format, memory);
        nint data = GlobalLock(memory);
        try
        {
            if (data == 0)
                throw new Win32Exception();
            Write(format, bgra, width, height, quarterTurns, new Span<byte>((void*)data, length));
            return block;
        }
        catch
        {
            block.Dispose();
            throw;
        }
        finally
        {
            if (data != 0)
                GlobalUnlock(memory);
        }
    }

    private static int Length(uint format, int width, int height, int quarterTurns)
    {
        (int columns, int rows) = (quarterTurns & 1) == 0 ? (width, height) : (height, width);
        return format == FormatDibV5
            ? checked(DibV5HeaderBytes + columns * 4 * rows)
            : checked(DibHeaderBytes + Stride24(columns) * rows);
    }

    private static int Stride24(int width) => checked(width * 3 + 3) & ~3;

    private static void Write(
        uint format, ReadOnlySpan<byte> bgra, int width, int height, int quarterTurns, Span<byte> output)
    {
        if (width <= 0 || height <= 0 || bgra.Length != checked(width * height * 4))
            throw new ArgumentException("Pixels do not match the image size.", nameof(bgra));
        bool transparent = format == FormatDibV5;
        (int columns, int rows) = (quarterTurns & 1) == 0 ? (width, height) : (height, width);
        int header = transparent ? DibV5HeaderBytes : DibHeaderBytes;
        int stride = transparent ? columns * 4 : Stride24(columns);
        output.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(output, header);
        BinaryPrimitives.WriteInt32LittleEndian(output[4..], columns);
        BinaryPrimitives.WriteInt32LittleEndian(output[8..], rows);
        BinaryPrimitives.WriteInt16LittleEndian(output[12..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(output[14..], (short)(transparent ? 32 : 24));
        BinaryPrimitives.WriteInt32LittleEndian(output[20..], stride * rows);
        if (transparent)
        {
            BinaryPrimitives.WriteInt32LittleEndian(output[16..], 3); // BI_BITFIELDS
            BinaryPrimitives.WriteUInt32LittleEndian(output[40..], 0x00FF0000);
            BinaryPrimitives.WriteUInt32LittleEndian(output[44..], 0x0000FF00);
            BinaryPrimitives.WriteUInt32LittleEndian(output[48..], 0x000000FF);
            BinaryPrimitives.WriteUInt32LittleEndian(output[52..], 0xFF000000);
            BinaryPrimitives.WriteUInt32LittleEndian(output[56..], 0x73524742); // sRGB
            BinaryPrimitives.WriteUInt32LittleEndian(output[108..], 4); // LCS_GM_IMAGES
        }

        for (int row = 0; row < rows; row++)
        {
            // Bitmaps store the bottom row first.
            Span<byte> line = output.Slice(header + (rows - 1 - row) * stride, stride);
            (int source, int step) = (quarterTurns & 3) switch
            {
                1 => (((height - 1) * width + row) * 4, -width * 4),
                2 => (((height - 1 - row) * width + width - 1) * 4, -4),
                3 => ((width - 1 - row) * 4, width * 4),
                _ => (row * width * 4, 4),
            };
            if (transparent)
                WriteStraight(bgra, source, step, line, columns);
            else
                WriteOnWhite(bgra, source, step, line, columns);
        }
    }

    private static void WriteOnWhite(ReadOnlySpan<byte> bgra, int source, int step, Span<byte> line, int columns)
    {
        for (int i = 0; i < columns * 3; i += 3, source += step)
        {
            int rest = 255 - bgra[source + 3];
            line[i] = (byte)Math.Min(255, bgra[source] + rest);
            line[i + 1] = (byte)Math.Min(255, bgra[source + 1] + rest);
            line[i + 2] = (byte)Math.Min(255, bgra[source + 2] + rest);
        }
    }

    private static void WriteStraight(ReadOnlySpan<byte> bgra, int source, int step, Span<byte> line, int columns)
    {
        for (int i = 0; i < columns * 4; i += 4, source += step)
        {
            int alpha = bgra[source + 3];
            if (alpha == 0)
                continue;
            line[i] = (byte)Math.Min(255, (bgra[source] * 255 + alpha / 2) / alpha);
            line[i + 1] = (byte)Math.Min(255, (bgra[source + 1] * 255 + alpha / 2) / alpha);
            line[i + 2] = (byte)Math.Min(255, (bgra[source + 2] * 255 + alpha / 2) / alpha);
            line[i + 3] = (byte)alpha;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(nint window);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint memory);
}
