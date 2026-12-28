using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Which titles of a table of contents are seen, and which one belongs to the shown page.</summary>
internal sealed class PdfOutlineTree
{
    private readonly PdfOutlineItem[] _items;
    private readonly int[] _ends;
    private readonly bool[] _isOpen;
    private readonly List<int> _rows = [];

    public PdfOutlineTree(PdfOutlineItem[] items)
    {
        _items = items;
        _ends = new int[items.Length];
        _isOpen = new bool[items.Length];
        var above = new Stack<int>();
        for (int index = 0; index <= items.Length; index++)
        {
            while (above.Count > 0 && (index == items.Length || items[index].Level <= items[above.Peek()].Level))
                _ends[above.Pop()] = index;
            if (index < items.Length)
                above.Push(index);
        }
        // A single title at the top is mostly the name of the document.
        bool hasSingleRoot = items.Length > 0 && _ends[0] == items.Length;
        for (int index = 0; index < items.Length; index++)
            _isOpen[index] = items[index].IsOpen || (hasSingleRoot && index == 0);
        AddRows(0, items.Length);
    }

    /// <summary>The titles that are seen, as positions in the table of contents.</summary>
    public IReadOnlyList<int> Rows => _rows;

    public PdfOutlineItem this[int item] => _items[item];

    public bool HasChildren(int item) => _ends[item] > item + 1;

    public bool IsOpen(int item) => _isOpen[item];

    /// <summary>
    /// Shows or hides the titles below one. Returns the first row that comes or goes and how many
    /// there are, which is less than zero for rows that go.
    /// </summary>
    public (int Row, int Count) Toggle(int item)
    {
        int row = _rows.BinarySearch(item);
        if (row < 0 || !HasChildren(item))
            return default;
        _isOpen[item] = !_isOpen[item];
        if (_isOpen[item])
        {
            List<int> later = _rows[(row + 1)..];
            _rows.RemoveRange(row + 1, later.Count);
            AddRows(item + 1, _ends[item]);
            int added = _rows.Count - row - 1;
            _rows.AddRange(later);
            return (row + 1, added);
        }
        int end = _rows.BinarySearch(_ends[item]);
        int removed = (end < 0 ? ~end : end) - row - 1;
        _rows.RemoveRange(row + 1, removed);
        return (row + 1, -removed);
    }

    /// <summary>
    /// The row of the last title that begins above a place. Titles that are not seen count for the one
    /// they are below. -1 before the first title.
    /// </summary>
    /// <param name="page">The page at the top of the view.</param>
    /// <param name="top">How far down that page, in points.</param>
    public int RowAt(int page, double top)
    {
        int found = -1;
        (int Page, double Top) best = (-1, 0);
        for (int index = 0; index < _items.Length; index++)
        {
            if (_items[index].PageIndex is not { } itemPage)
                continue;
            (int Page, double Top) place = (itemPage, _items[index].Top ?? 0);
            // Some tables of contents are not in the order of the pages.
            if ((place.Page < page || (place.Page == page && place.Top <= top)) && place.CompareTo(best) >= 0)
                (found, best) = (index, place);
        }
        return found < 0 ? -1 : RowOf(found);
    }

    /// <summary>The row of a title, or of the one it is below when it is not seen.</summary>
    public int RowOf(int item)
    {
        int row = _rows.BinarySearch(item);
        return row >= 0 ? row : ~row - 1;
    }

    private void AddRows(int first, int end)
    {
        for (int index = first; index < end; index = _isOpen[index] ? index + 1 : _ends[index])
            _rows.Add(index);
    }
}
