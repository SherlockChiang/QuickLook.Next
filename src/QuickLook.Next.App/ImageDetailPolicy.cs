using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>What the presenter shows right now, enough to decide which source pixels are missing.</summary>
internal readonly record struct ImageDetailView(
    int SourceWidth,
    int SourceHeight,
    uint SurfaceWidth,
    double Scale,
    double Left,
    double Top,
    double Right,
    double Bottom);

/// <summary>
/// Plans the sharp overlay for zoomed images larger than the whole-image raster budget. Only the
/// visible part plus a panning margin is decoded, so a large photo reaches its real pixels while
/// the surface stays bounded by <see cref="ImageRegion.MaxPixels"/>.
/// </summary>
internal static class ImageDetailPolicy
{
    private static readonly double[] Margins = [0.25, 0.1, 0.0];

    /// <summary>True when the whole-image surface is stretched and can never hold all source pixels.</summary>
    public static bool IsNeeded(in ImageDetailView view)
        => view.SourceWidth > 0
            && view.SourceHeight > 0
            && view.SurfaceWidth > 0
            && view.SourceWidth > view.SurfaceWidth
            && !RasterZoomPolicy.FitsWholeBudget(view.SourceWidth, view.SourceHeight)
            && view.Scale * view.SourceWidth / view.SurfaceWidth > RasterZoomPolicy.UpscaleThreshold
            && view.Right > view.Left
            && view.Bottom > view.Top;

    /// <summary>The region to decode for this view, or null when the surface is already sharp enough.</summary>
    public static ImageRegion? Plan(in ImageDetailView view, long maxPixels = ImageRegion.MaxPixels)
    {
        if (!IsNeeded(view))
            return null;
        maxPixels = Math.Clamp(maxPixels, 1, ImageRegion.MaxPixels);
        double scale = Math.Min(1.0, view.Scale);
        // Even one screen of pixels can exceed the budget; then the region is decoded slightly smaller.
        double visibleWidth = (view.Right - view.Left) * view.SourceWidth;
        double visibleHeight = (view.Bottom - view.Top) * view.SourceHeight;
        scale = Math.Min(scale, Math.Sqrt(maxPixels / (visibleWidth * visibleHeight)) * 0.99);
        scale = Math.Min(scale, (ImageRegion.MaxEdge - 4) / Math.Max(visibleWidth, visibleHeight));
        int scaledWidth = Math.Clamp((int)Math.Round(view.SourceWidth * scale), 1, view.SourceWidth);
        int scaledHeight = Math.Clamp((int)Math.Round(view.SourceHeight * scale), 1, view.SourceHeight);

        foreach (double margin in Margins)
        {
            (int x, int width) = Span(view.Left, view.Right, margin, scaledWidth);
            (int y, int height) = Span(view.Top, view.Bottom, margin, scaledHeight);
            var region = new ImageRegion(scaledWidth, scaledHeight, x, y, width, height);
            if (region.IsValid() && (long)width * height <= maxPixels)
                return region;
        }
        return null;
    }

    /// <summary>True when the region already shows this view at the resolution the view needs.</summary>
    public static bool Covers(ImageRegion region, in ImageDetailView view)
    {
        double regionScale = (double)region.ScaledWidth / view.SourceWidth;
        return regionScale * RasterZoomPolicy.UpscaleThreshold >= Math.Min(1.0, view.Scale)
            && ContainsView(region, view);
    }

    /// <summary>True when the overlay hides the whole-image surface completely.</summary>
    public static bool ContainsView(ImageRegion region, in ImageDetailView view)
    {
        const double tolerance = 1.0; // Region edges are rounded outwards to whole pixels.
        return region.X <= view.Left * region.ScaledWidth + tolerance
            && region.Y <= view.Top * region.ScaledHeight + tolerance
            && region.X + region.Width >= view.Right * region.ScaledWidth - tolerance
            && region.Y + region.Height >= view.Bottom * region.ScaledHeight - tolerance;
    }

    private static (int Start, int Length) Span(double from, double to, double margin, int size)
    {
        double extra = (to - from) * margin;
        int start = Math.Clamp((int)Math.Floor((from - extra) * size), 0, size - 1);
        int end = Math.Clamp((int)Math.Ceiling((to + extra) * size), start + 1, size);
        return (start, end - start);
    }
}
