using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace QuickLook.Next.App;

/// <summary>Search and manual selection share page text, but own independent marks.</summary>
internal sealed class PdfSearchHighlights
{
    private const int MaxBackgroundBoxes = 1500;
    private readonly PdfTextController _search;
    private readonly PdfPreviewPresenter _presenter;
    private readonly PdfTextSelection _text;
    private readonly Path _all;
    private readonly Path _current;
    private bool _active;
    private bool _pending;
    private object? _drawn;

    public PdfSearchHighlights(PdfTextController search, PdfPreviewPresenter presenter, PdfTextSelection text,
        Path all, Path current)
    {
        (_search, _presenter, _text, _all, _current) = (search, presenter, text, all, current);
        text.LayoutChanged += Refresh;
    }

    public void Clear()
    {
        _active = _pending = false;
        _drawn = null;
        _all.Data = _current.Data = null;
    }

    // Only explicit navigation can scroll. Once the text arrives, subsequent layout
    // notifications repaint in place, so the reader can freely scroll away.
    public bool Navigate()
    {
        _active = _pending = true;
        _drawn = null;
        _text.Prepare();
        Refresh();
        return !_pending;
    }

    private void Refresh()
    {
        if (!_active || _search.CurrentHit is not { } hit || !_presenter.IsVisible)
            return;
        (int first, int last) = _presenter.VisiblePages;
        if (first > last || last >= _presenter.PageCount)
            return;

        Rect origin = _presenter.PlaceOf(first);
        if (_pending && MatchingPage(hit.PageIndex) is { } target)
        {
            var points = Boxes(target, hit, 0).SelectMany(box => box).ToArray();
            if (points.Length > 0)
            {
                double left = points.Min(p => p.X), top = points.Min(p => p.Y);
                var bounds = new Rect(left, top, points.Max(p => p.X) - left, points.Max(p => p.Y) - top);
                _pending = false;
                _presenter.RevealMatch(bounds);
            }
        }

        object stamp = (first, last, origin, _presenter.PlaceOf(last), _text.LoadCount);
        if (stamp.Equals(_drawn))
            return;
        _drawn = stamp;
        Canvas.SetTop(_current, origin.Y);
        Canvas.SetTop(_all, origin.Y);
        _current.Data = hit.PageIndex >= first && hit.PageIndex <= last && MatchingPage(hit.PageIndex) is { } page
            ? ImageTextLayer.ToGeometry(Boxes(page, hit, origin.Y)) : null;
        _all.Data = ImageTextLayer.ToGeometry(VisibleBoxes().Take(MaxBackgroundBoxes));

        IEnumerable<(double X, double Y)[]> VisibleBoxes()
        {
            for (int index = first; index <= last; index++)
            {
                if (MatchingPage(index) is not { } lines)
                    continue;
                foreach (var other in _search.HitsOnPage(index))
                {
                    if (other == hit)
                        continue;
                    foreach (var box in Boxes(lines, other, origin.Y))
                        yield return box;
                }
            }
        }
    }

    private PdfPageLines? MatchingPage(int index)
        => _text.TextOf(index) is { } page && PdfSearchPosition.Corresponds(_search.GetPageText(index), page.Text)
            ? page : null;

    private IEnumerable<(double X, double Y)[]> Boxes(PdfPageLines page, PdfSearchHit hit, double top)
    {
        if (hit.End > page.Text.Length)
            yield break;
        Rect place = _presenter.PlaceOf(hit.PageIndex);
        double scale = PdfTextSelection.ScaleOf(page, place);
        foreach (var corners in page.Boxes(hit.Start, hit.End))
            yield return Array.ConvertAll(corners, p => (place.X + p.X * scale, place.Y - top + p.Y * scale));
    }
}
