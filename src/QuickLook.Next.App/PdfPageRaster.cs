using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Which pixels a PDF page needs on screen, and how a rendered page is laid over it.</summary>
internal static class PdfPageRaster
{
    /// <summary>
    /// All pages drawn at a time stay within this many pixels, unless the ones in view need more. The
    /// render host keeps two copies of each, and has a hard memory limit.
    /// </summary>
    public const long MaxHeldPixels = 28_000_000;
    // Pages outside the view share what the ones in view leave, but stay readable while they scroll in.
    private const long MinHiddenPagePixels = 2_000_000;
    private const long MaxHiddenPagePixels = 6_000_000;
    // A page drawn ahead much too large wastes memory; a little too large is not worth another render.
    private const double MaxHiddenOversize = 1.5;

    /// <param name="pixelsPerUnit">Screen pixels per layout unit, with the reader's zoom.</param>
    public static (int Width, int Height) Target(
        double width, double height, double pixelsPerUnit, long maxPixels = PdfRenderBudget.MaxPixels)
        => PdfRenderBudget.Fit(width * pixelsPerUnit, height * pixelsPerUnit, maxPixels);

    /// <summary>How large a page outside the view may be drawn ahead.</summary>
    public static long HiddenPagePixels(long visiblePixels, int hiddenPages)
        => Math.Clamp(
            (MaxHeldPixels - visiblePixels) / Math.Max(1, hiddenPages), MinHiddenPagePixels, MaxHiddenPagePixels);

    /// <summary>Whether a page drawn at one width should be drawn again for another.</summary>
    public static bool NeedsRender(int renderedWidth, int targetWidth, bool isVisible)
        => isVisible
            ? Math.Abs(renderedWidth - targetWidth) > 1
            : renderedWidth < targetWidth - 1 || renderedWidth > targetWidth * MaxHiddenOversize;

    /// <summary>
    /// The scale, in layout units per surface pixel, and the offset that lay a surface over its page.
    /// A surface drawn for the present view gets exactly one screen pixel per surface pixel.
    /// </summary>
    public static (double Scale, double X, double Y) Place(
        double width, double height, double surfaceWidth, double surfaceHeight, double pixelsPerUnit)
    {
        bool isExact = Math.Abs(width * pixelsPerUnit - surfaceWidth) <= 1
            && Math.Abs(height * pixelsPerUnit - surfaceHeight) <= 1;
        if (isExact)
            return (1 / pixelsPerUnit, 0, 0);
        double scale = Math.Min(width / surfaceWidth, height / surfaceHeight);
        return (scale, (width - surfaceWidth * scale) / 2, (height - surfaceHeight * scale) / 2);
    }

    /// <summary>The shift, in layout units, that moves a point of the screen onto whole pixels.</summary>
    public static double SnapToPixel(double position, double pixelsPerDip, double pixelsPerUnit)
    {
        double pixels = position * pixelsPerDip;
        double shift = Math.Round(pixels) - pixels;
        return Math.Abs(shift) < 0.02 ? 0 : shift / pixelsPerUnit;
    }
}
