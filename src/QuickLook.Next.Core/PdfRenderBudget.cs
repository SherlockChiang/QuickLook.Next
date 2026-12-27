namespace QuickLook.Next.Core;

/// <summary>
/// Bounds of one rendered PDF page, shared by the App, which asks for pages at the pixels they cover on
/// screen, and RasterHost, which enforces them.
/// </summary>
public static class PdfRenderBudget
{
    public const int MaxEdge = 8192;
    public const long MaxPixels = 12_000_000;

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
}
