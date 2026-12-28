using System.Text;

namespace QuickLook.Next.App;

/// <summary>A place between two characters of a PDF.</summary>
internal readonly record struct PdfTextPosition(int Page, int Offset) : IComparable<PdfTextPosition>
{
    public int CompareTo(PdfTextPosition other)
        => Page != other.Page ? Page.CompareTo(other.Page) : Offset.CompareTo(other.Offset);
}

/// <summary>
/// Selecting text across the pages of a PDF. Most pages are not known, so a selection can also begin
/// or end at the edge of one.
/// </summary>
/// <param name="pageCount">Pages of the document.</param>
/// <param name="page">The text of a page, or null while it is not known.</param>
/// <param name="findWord">The word around a character of a text.</param>
internal sealed class PdfTextSelector(
    int pageCount, Func<int, PdfPageLines?> page, Func<string, int, (int Start, int End)> findWord)
{
    private const int PageEnd = int.MaxValue;
    private PdfTextPosition? _anchor;
    private PdfTextPosition _end;

    public bool HasSelection => _anchor is { } anchor && anchor != _end;

    /// <summary>Both ends in reading order.</summary>
    public (PdfTextPosition Start, PdfTextPosition End) Range
        => _anchor is not { } anchor ? default : anchor.CompareTo(_end) <= 0 ? (anchor, _end) : (_end, anchor);

    /// <summary>A press lets go of what was selected, unless it moves the end of that.</summary>
    public void Press(int pageIndex, double x, double y, bool extend)
    {
        _end = PositionOf(pageIndex, x, y);
        if (!extend || _anchor is null)
            _anchor = _end;
    }

    public void Drag(int pageIndex, double x, double y) => _end = PositionOf(pageIndex, x, y);

    public void SelectWord(int pageIndex, double x, double y)
        => Select(pageIndex, x, y, (lines, character) => findWord(lines.Text, character));

    public void SelectLine(int pageIndex, double x, double y)
        => Select(pageIndex, x, y, static (lines, character) => lines.LineAt(character));

    public void SelectAll() => (_anchor, _end) = (new PdfTextPosition(0, 0), new PdfTextPosition(pageCount - 1, PageEnd));

    public void Clear() => _anchor = null;

    /// <summary>The part of a page's text that is in a range, which is empty when nothing of it is.</summary>
    public static (int Start, int End) OnPage((PdfTextPosition Start, PdfTextPosition End) range, int pageIndex, int length)
    {
        if (pageIndex < range.Start.Page || pageIndex > range.End.Page)
            return default;
        int first = pageIndex == range.Start.Page ? Math.Min(range.Start.Offset, length) : 0;
        int last = pageIndex == range.End.Page ? Math.Min(range.End.Offset, length) : length;
        return (first, Math.Max(first, last));
    }

    /// <summary>Appends text to copy. Lines lose the spaces that only Word or a browser put at their ends.</summary>
    public static void Append(StringBuilder copied, ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
            return;
        foreach (ReadOnlySpan<char> line in text.EnumerateLines())
        {
            if (copied.Length > 0)
                copied.Append(Environment.NewLine);
            copied.Append(line.TrimEnd(' '));
        }
    }

    private void Select(
        int pageIndex, double x, double y, Func<PdfPageLines, int, (int Start, int End)> around)
    {
        if (page(pageIndex) is not { } lines || lines.CharacterAt(x, y) is not (>= 0 and var character))
            return;
        (int start, int end) = around(lines, character);
        (_anchor, _end) = (new PdfTextPosition(pageIndex, start), new PdfTextPosition(pageIndex, end));
    }

    private PdfTextPosition PositionOf(int pageIndex, double x, double y)
        => new(pageIndex, page(pageIndex)?.OffsetAt(x, y) ?? (_anchor is { } anchor && pageIndex < anchor.Page ? 0 : PageEnd));
}
