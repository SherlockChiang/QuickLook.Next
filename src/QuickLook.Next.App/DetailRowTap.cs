namespace QuickLook.Next.App;

/// <summary>
/// Whether a click on a row copies its value. A click that ends a selection does not, because the
/// selected part may just have been copied, and neither does one that selects a word.
/// </summary>
internal sealed class DetailRowTap
{
    private object? _selected;

    public void Reset() => _selected = null;

    public void OnSelectionChanged(object row, bool hasSelection)
    {
        if (hasSelection)
            _selected = row;
    }

    /// <summary>The pointer came or went. A selection that ended otherwise no longer matters.</summary>
    public void OnPointerCrossed(object row, bool hasSelection)
    {
        if (!hasSelection && ReferenceEquals(_selected, row))
            _selected = null;
    }

    public bool Copies(object row, bool hasSelection)
    {
        bool endsSelection = ReferenceEquals(_selected, row);
        if (endsSelection && !hasSelection)
            _selected = null;
        return !hasSelection && !endsSelection;
    }
}
