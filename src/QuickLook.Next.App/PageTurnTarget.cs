namespace QuickLook.Next.App;

/// <summary>
/// The page someone turned to. It is the current one while the preview still scrolls there, so that the
/// next turn counts from it and not from a page passing by, and until they scroll away from it.
/// </summary>
internal sealed class PageTurnTarget
{
    // The offset where a scroll ends is rounded to whole screen pixels.
    private const double Tolerance = 2;

    public int? Page { get; private set; }

    /// <summary>Whether the preview still scrolls to the page.</summary>
    public bool IsTurning { get; private set; }

    public void TurnTo(int page)
    {
        Page = page;
        IsTurning = true;
    }

    public void Clear()
    {
        Page = null;
        IsTurning = false;
    }

    /// <summary>Scrolling that ends short of the page was taken over by the reader.</summary>
    public void OnViewChanged(bool isIntermediate)
    {
        if (!isIntermediate)
            IsTurning = false;
    }

    /// <summary>The page turned to, or null when the scroll offset tells which page is the current one.</summary>
    public int? Follow(double offset, Func<int, double> offsetOf)
    {
        if (Page is not { } page)
            return null;
        if (Math.Abs(offset - offsetOf(page)) < Tolerance)
            IsTurning = false;
        else if (!IsTurning)
            Page = null;
        return Page;
    }
}
