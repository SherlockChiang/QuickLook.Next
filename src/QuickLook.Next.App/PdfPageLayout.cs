using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// The size and place of every PDF page, in DIPs before the reader's zoom. Each page fits the width of
/// the viewer by its own size, so a wide page in the middle of a document stays whole.
/// </summary>
internal sealed class PdfPageLayout
{
    /// <summary>Pages grow with the window up to this multiple of their printed size.</summary>
    public const double MaxFitScale = 1.6;
    /// <summary>A very low window crops a wide page rather than making it unreadable.</summary>
    private const double MinHeightFit = 0.5;
    private const double MaxPageEdge = 100_000;
    // Windows that differ by less leave the pages as they are.
    private const double SizeTolerance = 2;

    private readonly PageStack _stack;
    private (double Width, double Height)[] _sizes = [];
    private double[] _widths = [];
    private (double Width, double Height, double PixelsPerDip) _viewer;

    public PdfPageLayout(double spacing) => _stack = new PageStack(spacing);

    public int Count => _sizes.Length;
    /// <summary>The width of the widest page. A constant width keeps zoomed pages in place while they scroll.</summary>
    public double ContentWidth { get; private set; }
    public double TotalHeight => _stack.TotalHeight;

    public double Width(int index) => _widths[index];
    public double Height(int index) => _stack.Height(index);
    public double Top(int index) => _stack.Top(index);
    public int PageAt(double offset) => _stack.PageAt(offset);
    public int CurrentPage(double offset, double viewport) => _stack.CurrentPage(offset, viewport);

    /// <summary>The printed width, in the units of the render host.</summary>
    public double PageWidth(int index) => _sizes[index].Width;

    /// <summary>The printed height, in the same units.</summary>
    public double PageHeight(int index) => _sizes[index].Height;

    /// <summary>How large a page is shown compared with its printed size.</summary>
    public double ScaleOf(int index) => _widths[index] / _sizes[index].Width;

    /// <summary>The render host reports the sizes; pages without a usable one are as large as the first page.</summary>
    public void Reset(int pageCount, double firstWidth, double firstHeight, PdfPageGeometry[]? geometries)
    {
        var first = (Width: Edge(firstWidth), Height: Edge(firstHeight));
        if (geometries is { Length: > 0 } && IsUsable(geometries[0]))
            first = (Edge(geometries[0].Width), Edge(geometries[0].Height));
        _sizes = new (double, double)[pageCount];
        for (int index = 0; index < pageCount; index++)
        {
            _sizes[index] = geometries is not null && index < geometries.Length && IsUsable(geometries[index])
                ? (Edge(geometries[index].Width), Edge(geometries[index].Height))
                : first;
        }
        _widths = new double[pageCount];
        _viewer = default;
        ContentWidth = 0;
        _stack.Reset(pageCount, static _ => 0);
    }

    /// <summary>Fits the pages to the viewer. Returns whether any page changed.</summary>
    public bool Arrange(double width, double height, double pixelsPerDip)
    {
        if (!(pixelsPerDip > 0) || !double.IsFinite(pixelsPerDip))
            pixelsPerDip = 1;
        if (pixelsPerDip == _viewer.PixelsPerDip
            && Math.Abs(width - _viewer.Width) < SizeTolerance
            && Math.Abs(height - _viewer.Height) < SizeTolerance)
        {
            return false;
        }

        _viewer = (width, height, pixelsPerDip);
        var heights = new double[Count];
        bool changed = false;
        ContentWidth = 0;
        for (int index = 0; index < Count; index++)
        {
            var size = _sizes[index];
            double scale = FitScale(size.Width, size.Height, width, height);
            // Whole screen pixels, so that a page drawn at this size is shown without resampling.
            double shownWidth = Math.Max(1, Math.Round(size.Width * scale * pixelsPerDip)) / pixelsPerDip;
            heights[index] = Math.Max(1, Math.Round(size.Height * scale * pixelsPerDip)) / pixelsPerDip;
            changed |= shownWidth != _widths[index] || heights[index] != _stack.Height(index);
            _widths[index] = shownWidth;
            ContentWidth = Math.Max(ContentWidth, shownWidth);
        }
        _stack.Reset(Count, index => heights[index]);
        return changed;
    }

    private static double FitScale(double pageWidth, double pageHeight, double width, double height)
    {
        double scale = Math.Min(MaxFitScale, width / pageWidth);
        // Slides and landscape pages are read as a whole; upright pages are scrolled anyway.
        return pageWidth > pageHeight
            ? Math.Clamp(height / pageHeight, scale * MinHeightFit, scale)
            : scale;
    }

    private static bool IsUsable(PdfPageGeometry geometry)
        => double.IsFinite(geometry.Width) && double.IsFinite(geometry.Height)
            && geometry.Width > 0 && geometry.Height > 0;

    private static double Edge(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 1, MaxPageEdge) : 1;
}
