namespace QuickLook.Next.Core;

/// <summary>
/// Static image preview raster bounds, shared by RasterHost decoders and the App. Mirrors the
/// native <c>raster_scale_within_budget</c> rule: a raster fits its target box without enlarging,
/// may use one edge up to <see cref="MaxEdge"/>, and never exceeds <see cref="MaxPixels"/>.
/// </summary>
public static class PreviewRasterBudget
{
    /// <summary>Default target box side and the side of the square pixel budget.</summary>
    public const int DefaultBoxEdge = 2048;
    public const int MaxEdge = 8192;
    public const long MaxPixels = (long)DefaultBoxEdge * DefaultBoxEdge;
    public const int MaxBgraBytes = (int)(MaxPixels * 4);

    public static bool IsValid(int width, int height)
        => width is > 0 and <= MaxEdge
            && height is > 0 and <= MaxEdge
            && (long)width * height <= MaxPixels;

    /// <summary>
    /// Output size for a source fitted into a target box (0 = the default box), within the budget.
    /// </summary>
    public static (int Width, int Height) Fit(long sourceWidth, long sourceHeight, uint targetWidth, uint targetHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceWidth));
        double boxWidth = Math.Clamp(targetWidth == 0 ? DefaultBoxEdge : targetWidth, 1, MaxEdge);
        double boxHeight = Math.Clamp(targetHeight == 0 ? DefaultBoxEdge : targetHeight, 1, MaxEdge);
        double scale = Math.Min(1.0, Math.Min(boxWidth / sourceWidth, boxHeight / sourceHeight));
        double pixels = sourceWidth * (double)sourceHeight * scale * scale;
        if (pixels > MaxPixels)
            scale *= Math.Sqrt(MaxPixels / pixels);

        int roundedWidth = Math.Max(1, (int)Math.Round(sourceWidth * scale, MidpointRounding.AwayFromZero));
        int roundedHeight = Math.Max(1, (int)Math.Round(sourceHeight * scale, MidpointRounding.AwayFromZero));
        if (IsValid(roundedWidth, roundedHeight))
            return (roundedWidth, roundedHeight);
        // Rounding both edges up can cross the budget; flooring keeps the product inside it.
        return (
            Math.Max(1, (int)Math.Floor(sourceWidth * scale)),
            Math.Max(1, (int)Math.Floor(sourceHeight * scale)));
    }
}
