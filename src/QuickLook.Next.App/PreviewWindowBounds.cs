using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// Presenter sizes and the available client area are both in DIPs. The window
// sizer applies the current display constraints and DPI when committing a size.
internal readonly record struct PreviewRenderResult(string Status, double Width, double Height);

internal readonly record struct PreviewWindowBounds(double MaxWidth, double MaxHeight, double MinContentWidth = 0)
{
    public const double ContentMargin = 14;
    private const double InfoRailWidth = 246;
    private const double DockedRailSpace = InfoRailWidth + ContentMargin;
    public const double ToolbarHeight = 162;
    private const double PaneCaptionHeight = 30;
    public const double PaneGap = 12;
    private const double MinRasterChromeContentWidth = 760;

    public static PreviewWindowBounds Text => new(1440, 1000);
    public static PreviewWindowBounds Raster => new(1320, 900, MinRasterChromeContentWidth);

    public static PreviewWindowBounds For(PreviewRenderer renderer) => renderer switch
    {
        PreviewRenderer.Raster => Raster,
        PreviewRenderer.Media => new(Raster.MaxWidth, Raster.MaxHeight),
        PreviewRenderer.Pdf => new(1040, 900),
        PreviewRenderer.Text or PreviewRenderer.Office or PreviewRenderer.Listing or PreviewRenderer.Table => Text,
        PreviewRenderer.Card => Text,
        _ => throw new ArgumentOutOfRangeException(nameof(renderer)),
    };

    public double ContentWidth(double width) => Math.Max(width, MinContentWidth);

    /// <summary>Two images side by side, with a caption above each and without the info rail.</summary>
    public static PreviewWindowBounds Comparison => new(1760, 1000, MinRasterChromeContentWidth);

    public static (double Width, double Height) FitPair(
        (double Width, double Height) left, (double Width, double Height) right,
        (double Width, double Height) maxContent)
    {
        double chrome = ToolbarHeight + PaneCaptionHeight;
        double maxWidth = Math.Max(1, (maxContent.Width - PaneGap) / 2);
        double maxHeight = Math.Max(1, maxContent.Height - chrome);
        (double Width, double Height) Fit((double Width, double Height) image)
        {
            double scale = image.Width > 0 && image.Height > 0
                ? Math.Min(1, Math.Min(maxWidth / image.Width, maxHeight / image.Height))
                : 1;
            return (image.Width * scale, image.Height * scale);
        }
        var (a, b) = (Fit(left), Fit(right));
        return (2 * Math.Max(a.Width, b.Width) + PaneGap, Math.Max(a.Height, b.Height) + chrome);
    }

    public static double RasterRightMargin(bool show, bool compact)
        => ContentMargin + (show && !compact ? DockedRailSpace : 0);

    private static (double Width, double Height) ImageArea((double Width, double Height) maxContent)
        => (Math.Max(1, maxContent.Width - DockedRailSpace), Math.Max(1, maxContent.Height - ToolbarHeight));

    /// <summary>Physical pixels of the image area, so a fitted image is sharp on scaled displays.</summary>
    public static (uint Width, uint Height) DecodeTarget((double Width, double Height) maxContent, double scale = 1)
    {
        var (width, height) = ImageArea(maxContent);
        scale = double.IsFinite(scale) ? Math.Clamp(scale, 1, 5) : 1;
        return (Edge(width), Edge(height));

        uint Edge(double dips) => (uint)Math.Min(PreviewRasterBudget.MaxEdge, Math.Ceiling(dips * scale));
    }

    public static PreviewRenderResult FitRaster(
        string status, double width, double height, (double Width, double Height) maxContent)
    {
        var area = ImageArea(maxContent);
        double scale = width > 0 && height > 0
            ? Math.Min(1, Math.Min(area.Width / width, area.Height / height))
            : 1;
        return new(status, width * scale + DockedRailSpace, height * scale + ToolbarHeight);
    }
}
