namespace QuickLook.Next.App;

/// <summary>
/// Where the pages of a scrolling preview lie below each other. All pages have a place, although only
/// those near the viewport exist as controls.
/// </summary>
internal sealed class PageStack(double spacing)
{
    private double[] _heights = [];
    private double[] _tops = [];

    public int Count => _heights.Length;
    public double TotalHeight => Count == 0 ? 0 : _tops[^1] + _heights[^1];

    public double Top(int index) => _tops[index];
    public double Height(int index) => _heights[index];

    public void Reset(int count, Func<int, double> height)
    {
        if (count != Count)
        {
            _heights = new double[count];
            _tops = new double[count];
        }
        double top = 0;
        for (int index = 0; index < count; index++)
        {
            _tops[index] = top;
            _heights[index] = height(index);
            top += _heights[index] + spacing;
        }
    }

    /// <summary>The page at a scroll offset. The gap below a page belongs to it.</summary>
    public int PageAt(double offset)
    {
        int index = Array.BinarySearch(_tops, Math.Max(0, offset));
        if (index < 0)
            index = ~index - 1;
        return Math.Clamp(index, 0, Math.Max(0, Count - 1));
    }

    /// <summary>The page someone is reading: the first and the last one at the ends of the document.</summary>
    public int CurrentPage(double offset, double viewport)
    {
        if (offset <= 1)
            return 0;
        return offset + viewport >= TotalHeight - 1 ? Math.Max(0, Count - 1) : PageAt(offset + viewport * 0.45);
    }

    /// <summary>The offset that brings a page to the top, as far as the document can be scrolled.</summary>
    public double OffsetOf(int index, double viewport)
        => Math.Clamp(Top(index), 0, Math.Max(0, TotalHeight - viewport));
}
