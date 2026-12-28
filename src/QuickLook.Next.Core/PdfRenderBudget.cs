namespace QuickLook.Next.Core;

/// <summary>
/// Bounds of one rendered PDF page, shared by the App, which asks for pages at the pixels they cover on
/// screen, and RasterHost, which enforces them.
/// </summary>
public static class PdfRenderBudget
{
    public const int MaxEdge = 8192;
    public const long MaxPixels = 12_000_000;
    /// <summary>No picture in the list of pages is wider or higher.</summary>
    public const int MaxThumbnailEdge = 640;

    /// <summary>The size to draw a page at that covers this many pixels, reduced to the budget.</summary>
    public static (int Width, int Height) Fit(double width, double height, long maxPixels = MaxPixels)
    {
        if (!(width > 0) || !(height > 0) || !double.IsFinite(width) || !double.IsFinite(height))
            return (1, 1);
        double scale = Math.Min(1, MaxEdge / Math.Max(width, height));
        double pixels = width * scale * height * scale;
        if (pixels > maxPixels)
            scale *= Math.Sqrt(maxPixels / pixels);
        return (Edge(width * scale), Edge(height * scale));

        static int Edge(double value) => Math.Clamp((int)Math.Round(value), 1, MaxEdge);
    }

    public static bool IsThumbnail(int width, int height)
        => width is > 0 and <= MaxThumbnailEdge && height is > 0 and <= MaxThumbnailEdge;

    /// <summary>The largest size of a page within a frame.</summary>
    public static (int Width, int Height) FitThumbnail(double width, double height, int maxWidth, int maxHeight)
    {
        if (!(width > 0) || !(height > 0) || !double.IsFinite(width) || !double.IsFinite(height))
            return (1, 1);
        double scale = Math.Min(maxWidth / width, maxHeight / height);
        return (Math.Clamp((int)Math.Round(width * scale), 1, maxWidth),
            Math.Clamp((int)Math.Round(height * scale), 1, maxHeight));
    }
}
