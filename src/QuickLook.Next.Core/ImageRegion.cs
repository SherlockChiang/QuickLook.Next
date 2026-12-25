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
        => ScaledWidth is > 0 and <= MaxScaledEdge
            && ScaledHeight is > 0 and <= MaxScaledEdge
            && X >= 0
            && Y >= 0
            && Width is > 0 and <= MaxEdge
            && Height is > 0 and <= MaxEdge
            && (long)Width * Height <= MaxPixels
            && X <= ScaledWidth - Width
            && Y <= ScaledHeight - Height;

    /// <summary>The scaled image may only shrink the source, keeping its proportions within rounding.</summary>
    public bool Matches(long sourceWidth, long sourceHeight)
    {
        if (!IsValid() || sourceWidth <= 0 || sourceHeight <= 0
            || ScaledWidth > sourceWidth || ScaledHeight > sourceHeight)
            return false;
        double scale = Math.Max((double)ScaledWidth / sourceWidth, (double)ScaledHeight / sourceHeight);
        return Math.Abs(sourceWidth * scale - ScaledWidth) <= 1.0 + scale
            && Math.Abs(sourceHeight * scale - ScaledHeight) <= 1.0 + scale;
    }
}
