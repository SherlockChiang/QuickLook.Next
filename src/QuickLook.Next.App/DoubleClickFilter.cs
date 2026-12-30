namespace QuickLook.Next.App;

/// <summary>
/// One click opens an entry of a listing, and whatever comes next lies under the mouse at once. The second half of
/// a double click must not open that too.
/// </summary>
internal sealed class DoubleClickFilter
{
    private const double Reach = 4;
    private (long Time, double X, double Y)? _first;

    /// <param name="time">When the button went down, in milliseconds.</param>
    /// <param name="x">Where on the screen that was. The window itself can move between the two clicks.</param>
    /// <param name="y">Where on the screen that was.</param>
    /// <param name="limit">The double-click time of Windows.</param>
    public bool IsSecond(long time, double x, double y, long limit)
    {
        bool second = _first is { } first && time - first.Time <= limit
            && Math.Abs(x - first.X) <= Reach && Math.Abs(y - first.Y) <= Reach;
        _first = second ? null : (time, x, y);
        return second;
    }
}
