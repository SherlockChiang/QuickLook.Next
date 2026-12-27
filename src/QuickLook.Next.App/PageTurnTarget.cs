namespace QuickLook.Next.App;

/// <summary>
/// The page someone turned to. It is the current one while the preview still scrolls there, so that the
/// next turn counts from it and not from a page passing by, and until they scroll away from it.
/// </summary>
internal sealed class PageTurnTarget
{
    // The offset where a scroll ends is rounded to whole screen pixels.
    private const double Tolerance = 2;

    // A scroll that was just redirected still reports where it was going before.
    private const int MaxAims = 16;

    private readonly List<double> _aims = [];

    public int? Page { get; private set; }

    /// <summary>Whether the preview still scrolls to the page.</summary>
    public bool IsTurning { get; private set; }

    public void TurnTo(int page)
    {
        if (!IsTurning)
            _aims.Clear();
        Page = page;
        IsTurning = true;
    }

    /// <summary>The preview is being scrolled to this offset, where the page is now.</summary>
    public void AimAt(double offset)
    {
        if (Page is null)
            return;
        if (!IsTurning)
            _aims.Clear();
        else if (_aims.Count == MaxAims)
            _aims.RemoveAt(0);
        _aims.Add(offset);
    }

    public void Clear()
    {
        Page = null;
        IsTurning = false;
        _aims.Clear();
    }

    /// <summary>
    /// A scroll that will end anywhere else than at the page is the reader's, even if it began during the
    /// turn. The page is given up at once, so that nothing brings the reader back to it.
    /// </summary>
    public void OnViewChanging(double destination, double scrollableHeight)
    {
        if (!_aims.Exists(aim => Math.Abs(Math.Min(aim, scrollableHeight) - destination) < Tolerance))
            Clear();
    }

    /// <summary>Scrolling that ends short of the page was taken over by the reader.</summary>
    public void OnViewChanged(bool isIntermediate)
    {
        if (!isIntermediate)
            Settle();
    }

    // A delayed notification may still name the final offset. Earlier destinations
    // belong only to the uninterrupted sequence of turns that just ended.
    private void Settle()
    {
        IsTurning = false;
        if (_aims.Count > 1)
            _aims.RemoveRange(0, _aims.Count - 1);
    }

    /// <summary>The page turned to, or null when the scroll offset tells which page is the current one.</summary>
    public int? Follow(double offset, Func<int, double> offsetOf)
    {
        if (Page is not { } page)
            return null;
        if (Math.Abs(offset - offsetOf(page)) < Tolerance)
            Settle();
        else if (!IsTurning)
            Clear();
        return Page;
    }
}
