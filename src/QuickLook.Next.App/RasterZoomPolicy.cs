using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal enum ImageZoomPreset
{
    Custom,
    Fit,
    Percent50,
    Percent100,
    Percent200,
}

/// <summary>
/// Zoom bounds and decode upgrades for static raster previews. The first surface is decoded for
/// the window; zooming past its pixels asks RasterHost for a larger decode of the same object.
/// </summary>
internal static class RasterZoomPolicy
{
    /// <summary>Zoom range relative to the fitted view when the source size is unknown.</summary>
    public const double MaxFitZoom = 12.0;
    /// <summary>Largest magnification of source pixels, in DIPs per source pixel.</summary>
    public const double MaxSourceScale = 4.0;
    /// <summary>Absolute guard for extreme aspect ratios.</summary>
    public const double MaxZoom = 1000.0;
    /// <summary>Upgrade once the surface is stretched beyond this many physical pixels per pixel.</summary>
    public const double UpscaleThreshold = 1.1;
    /// <summary>A larger decode must add at least this factor along one edge.</summary>
    public const double MinUpgradeGain = 1.05;
    private const int MaxSourceEdge = 1_000_000;
    private const double PresetMatchTolerance = 0.015;

    public static ImageZoomPreset ResolveActivePreset(bool isFitMode, double sourceScale)
    {
        if (isFitMode)
            return ImageZoomPreset.Fit;
        if (Math.Abs(sourceScale - 0.5) <= PresetMatchTolerance)
            return ImageZoomPreset.Percent50;
        if (Math.Abs(sourceScale - 1.0) <= PresetMatchTolerance)
            return ImageZoomPreset.Percent100;
        if (Math.Abs(sourceScale - 2.0) <= PresetMatchTolerance)
            return ImageZoomPreset.Percent200;
        return ImageZoomPreset.Custom;
    }

    /// <summary>Host-reported source sizes are used only when consistent with the surface.</summary>
    public static bool IsPlausibleSource(int sourceWidth, int sourceHeight, uint surfaceWidth, uint surfaceHeight)
        => sourceWidth is > 0 and <= MaxSourceEdge
            && sourceHeight is > 0 and <= MaxSourceEdge
            && surfaceWidth > 0
            && surfaceHeight > 0
            && sourceWidth >= surfaceWidth
            && sourceHeight >= surfaceHeight;

    /// <summary>Fit-relative zoom that shows <paramref name="sourceScale"/> DIPs per source pixel.</summary>
    public static double ZoomForSourceScale(double sourceScale, double fitScale, uint surfaceWidth, int sourceWidth)
        => sourceScale * sourceWidth / (Math.Max(1e-9, fitScale) * Math.Max(1u, surfaceWidth));

    /// <summary>DIPs per source pixel for a fit-relative zoom.</summary>
    public static double SourceScale(double zoom, double fitScale, uint surfaceWidth, int sourceWidth)
        => zoom * fitScale * surfaceWidth / Math.Max(1, sourceWidth);

    /// <summary>
    /// Long images fit to a thin strip, so a fixed multiple of the fitted view cannot reach their
    /// pixels. Allow zooming until source pixels are <see cref="MaxSourceScale"/> DIPs wide.
    /// </summary>
    public static double MaxZoomFor(double fitScale, uint surfaceWidth, int sourceWidth)
        => sourceWidth > 0
            ? Math.Clamp(ZoomForSourceScale(MaxSourceScale, fitScale, surfaceWidth, sourceWidth), MaxFitZoom, MaxZoom)
            : MaxFitZoom;

    /// <summary>
    /// The decode box to request when the surface is visibly stretched and the source has more
    /// pixels than the budgeted surface already shows; otherwise null.
    /// </summary>
    public static (uint Width, uint Height)? LargerDecodeTarget(
        int sourceWidth,
        int sourceHeight,
        uint surfaceWidth,
        uint surfaceHeight,
        double physicalPixelsPerSurfacePixel)
    {
        if (!IsPlausibleSource(sourceWidth, sourceHeight, surfaceWidth, surfaceHeight)
            || !(physicalPixelsPerSurfacePixel > UpscaleThreshold))
        {
            return null;
        }
        (int width, int height) = PreviewRasterBudget.Fit(
            sourceWidth, sourceHeight, PreviewRasterBudget.MaxEdge, PreviewRasterBudget.MaxEdge);
        // Box fitting can trim a pixel; only a meaningful gain is worth another full decode.
        return width > surfaceWidth * MinUpgradeGain || height > surfaceHeight * MinUpgradeGain
            ? ((uint)width, (uint)height)
            : null;
    }
}
