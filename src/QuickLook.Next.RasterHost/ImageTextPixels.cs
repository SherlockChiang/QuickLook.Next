using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>Prepares decoded pixels for text recognition: upright, gray, and large enough.</summary>
internal static class ImageTextPixels
{
    // The recognizer misses strokes of the text of a usual screenshot, but reads it at twice the size.
    private const double MaxEnlarge = 2;

    /// <summary>How much larger an image is made before it is read.</summary>
    public static double Enlarge(int width, int height)
    {
        double scale = Math.Min(MaxEnlarge, Math.Sqrt((double)ImageRegion.MaxPixels / ((double)width * height)));
        scale = Math.Min(scale, (double)ImageRegion.MaxEdge / Math.Max(width, height));
        return scale < 1.25 ? 1 : scale;
    }

    public static (byte[] Gray, int Width, int Height) Prepare(byte[] bgra, int width, int height, int quarterTurns)
    {
        byte[] gray = ToGray(bgra);
        (gray, width, height) = Turn(gray, width, height, quarterTurns & 3);
        double scale = Enlarge(width, height);
        return scale == 1 ? (gray, width, height) : Resize(gray, width, height, (int)(width * scale), (int)(height * scale));
    }

    /// <summary>Transparent parts become the opposite of what is drawn on them.</summary>
    private static byte[] ToGray(byte[] bgra)
    {
        var gray = new byte[bgra.Length / 4];
        long sum = 0, opacity = 0;
        for (int i = 0, at = 0; i < gray.Length; i++, at += 4)
        {
            gray[i] = (byte)((bgra[at] * 29 + bgra[at + 1] * 150 + bgra[at + 2] * 77) >> 8);
            sum += gray[i];
            opacity += bgra[at + 3];
        }
        // The colors are premultiplied, so transparency is black already.
        bool lightContent = sum * 2 > opacity;
        if (opacity == gray.Length * 255L || lightContent)
            return gray;
        for (int i = 0; i < gray.Length; i++)
            gray[i] = (byte)Math.Min(255, gray[i] + 255 - bgra[i * 4 + 3]);
        return gray;
    }

    private static (byte[] Gray, int Width, int Height) Turn(byte[] gray, int width, int height, int turns)
    {
        if (turns == 0)
            return (gray, width, height);
        var turned = new byte[gray.Length];
        (int newWidth, int newHeight) = turns == 2 ? (width, height) : (height, width);
        for (int y = 0; y < newHeight; y++)
        {
            for (int x = 0; x < newWidth; x++)
            {
                turned[y * newWidth + x] = turns switch
                {
                    1 => gray[(height - 1 - x) * width + y],
                    2 => gray[(height - 1 - y) * width + width - 1 - x],
                    _ => gray[x * width + width - 1 - y],
                };
            }
        }
        return (turned, newWidth, newHeight);
    }

    private static (byte[] Gray, int Width, int Height) Resize(byte[] gray, int width, int height, int newWidth, int newHeight)
    {
        var resized = new byte[newWidth * newHeight];
        var columns = new (int Left, int Right, int Weight)[newWidth];
        for (int x = 0; x < newWidth; x++)
            columns[x] = Between(x, newWidth, width);
        for (int y = 0; y < newHeight; y++)
        {
            (int top, int bottom, int down) = Between(y, newHeight, height);
            ReadOnlySpan<byte> above = gray.AsSpan(top * width, width);
            ReadOnlySpan<byte> below = gray.AsSpan(bottom * width, width);
            Span<byte> row = resized.AsSpan(y * newWidth, newWidth);
            for (int x = 0; x < newWidth; x++)
            {
                (int left, int right, int over) = columns[x];
                int upper = above[left] * (256 - over) + above[right] * over;
                int lower = below[left] * (256 - over) + below[right] * over;
                row[x] = (byte)((upper * (256 - down) + lower * down + 32768) >> 16);
            }
        }
        return (resized, newWidth, newHeight);
    }

    private static (int First, int Second, int Weight) Between(int at, int newSize, int size)
    {
        double position = Math.Clamp((at + 0.5) * size / newSize - 0.5, 0, size - 1);
        int first = (int)position;
        return (first, Math.Min(first + 1, size - 1), (int)((position - first) * 256));
    }
}
