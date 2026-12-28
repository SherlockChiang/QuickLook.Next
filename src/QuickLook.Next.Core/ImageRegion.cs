namespace QuickLook.Next.Core;

/// <summary>
/// Part of an oriented source image, decoded at up to its own resolution for a zoomed view.
/// The rectangle is measured on the whole image scaled to <see cref="ScaledWidth"/> by
/// <see cref="ScaledHeight"/>, so equal scaled and source sizes mean one output pixel per source pixel.
/// </summary>
public sealed record ImageRegion(int ScaledWidth, int ScaledHeight, int X, int Y, int Width, int Height)
{
    /// <summary>Enough for a 4K view with a panning margin; far below a whole large photo.</summary>
    public const long MaxPixels = 12L * 1024 * 1024;
    public const int MaxEdge = PreviewRasterBudget.MaxEdge;
    private const int MaxScaledEdge = 1_000_000;

    public bool IsValid()
        => Width is > 0 and <= MaxEdge
            && Height is > 0 and <= MaxEdge
            && (long)Width * Height <= MaxPixels
            && IsInside();

    /// <summary>For the clipboard, where a part may be as large as a whole copied image.</summary>
    public bool IsValidCopy() => ImageCopyBudget.IsValid(Width, Height) && IsInside();

    private bool IsInside()
        => ScaledWidth is > 0 and <= MaxScaledEdge
            && ScaledHeight is > 0 and <= MaxScaledEdge
            && X >= 0
            && Y >= 0
            && X <= ScaledWidth - Width
            && Y <= ScaledHeight - Height;

    /// <summary>The scaled image may only shrink the source, keeping its proportions within rounding.</summary>
    public bool Matches(long sourceWidth, long sourceHeight, bool copy = false)
    {
        if (!(copy ? IsValidCopy() : IsValid()) || sourceWidth <= 0 || sourceHeight <= 0
            || ScaledWidth > sourceWidth || ScaledHeight > sourceHeight)
            return false;
        double scale = Math.Max((double)ScaledWidth / sourceWidth, (double)ScaledHeight / sourceHeight);
        return Math.Abs(sourceWidth * scale - ScaledWidth) <= 1.0 + scale
            && Math.Abs(sourceHeight * scale - ScaledHeight) <= 1.0 + scale;
    }

    /// <summary>Cuts this part out of the whole image, decoded at any size. Rows are BGRA, top first.</summary>
    public (byte[] Bgra, int Width, int Height) CutFrom(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (!IsValidCopy() || width <= 0 || height <= 0 || bgra.Length != checked(width * height * 4))
            throw new ArgumentException("Pixels do not match the image size.", nameof(bgra));
        (int left, int columns) = Span(X, Width, ScaledWidth, width);
        (int top, int rows) = Span(Y, Height, ScaledHeight, height);
        var cut = new byte[checked(columns * rows * 4)];
        for (int row = 0; row < rows; row++)
            bgra.Slice(((top + row) * width + left) * 4, columns * 4).CopyTo(cut.AsSpan(row * columns * 4));
        return (cut, columns, rows);
    }

    private static (int Start, int Length) Span(int start, int length, int scaled, int actual)
    {
        int first = Math.Min(actual - 1, (int)Math.Round((double)start * actual / scaled));
        int end = Math.Clamp((int)Math.Round((double)(start + length) * actual / scaled), first + 1, actual);
        return (first, end - first);
    }
}
