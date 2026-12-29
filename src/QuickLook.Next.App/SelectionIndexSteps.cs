namespace QuickLook.Next.App;

/// <summary>What Escape does next in the file grid.</summary>
internal enum IndexEscape { EndPicking, ShowFile, ClosePreview }

/// <summary>
/// The steps between the file grid of a selection and its files, and the images chosen there. Escape goes
/// one step back: from a file to the grid that it was opened from, and from there out of the preview. A grid
/// that was opened over a file gives that file back instead, so no two steps lead to each other for ever.
/// </summary>
internal sealed class SelectionIndexSteps
{
    private readonly List<string> _picks = [];
    private bool _ledBack;

    /// <summary>The shown file was opened from the grid.</summary>
    public bool LeadsBack { get; private set; }

    public bool Picking { get; private set; }

    /// <summary>The images to compare, the left one first.</summary>
    public IList<string> Picks => _picks;

    public void Reset()
    {
        LeadsBack = _ledBack = false;
        SetPicking(false);
    }

    public void OpenGrid(bool ledBack = false)
    {
        LeadsBack = false;
        _ledBack = ledBack;
        SetPicking(false);
    }

    public void OpenFile()
    {
        LeadsBack = true;
        SetPicking(false);
    }

    public IndexEscape Escape()
    {
        if (Picking)
        {
            SetPicking(false);
            return IndexEscape.EndPicking;
        }
        return _ledBack ? IndexEscape.ClosePreview : IndexEscape.ShowFile;
    }

    public void SetPicking(bool picking)
    {
        Picking = picking;
        _picks.Clear();
    }

    /// <summary>Chooses an image, or drops it if it was chosen already.</summary>
    /// <returns>Whether there are two of them now.</returns>
    public bool Pick(string path)
    {
        Picking = true;
        if (!_picks.Remove(path))
            _picks.Add(path);
        return _picks.Count == 2;
    }
}
