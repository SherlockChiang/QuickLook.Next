namespace QuickLook.Next.App;

/// <summary>Zoom steps of a paged preview, relative to pages that fit the window.</summary>
internal static class PageZoom
{
    public const double Fit = 1;
    public const double Min = 0.4;
    public const double Max = 6;
    public const double Step = 1.2;
    private const double FitTolerance = 0.02;

    public static bool IsFit(double zoom) => Math.Abs(zoom - Fit) < FitTolerance;

    public static double By(double zoom, double factor)
    {
        double target = zoom * factor;
        // Steps back to the fitted size end exactly there, and none jumps over it.
        if (IsFit(target) || (!IsFit(zoom) && (zoom < Fit) != (target < Fit)))
            return Fit;
        return Math.Clamp(target, Min, Max);
    }

    /// <summary>
    /// The scroll offset after a zoom that keeps the content under a point of the viewer in place.
    /// Content smaller than the viewer is centered in it, or starts at its edge.
    /// </summary>
    public static double Offset(
        double offset, double point, double content, double viewport, double zoom, double target, bool isCentered)
    {
        double contentPoint = (offset + point - Lead(zoom)) / zoom;
        return Math.Max(0, contentPoint * target + Lead(target) - point);

        double Lead(double factor) => isCentered ? Math.Max(0, (viewport - content * factor) / 2) : 0;
    }
}
