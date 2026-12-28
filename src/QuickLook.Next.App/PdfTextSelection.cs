using System.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Text;
using Windows.Foundation;
using Windows.System;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace QuickLook.Next.App;

/// <summary>
/// Selecting and copying the text of the shown PDF. Its places are read once the mouse moves over the
/// pages, and only for those in view.
/// </summary>
internal sealed class PdfTextSelection
{
    private const int MaxCopiedChars = 4_000_000;
    // Copying more pages than this may take a moment.
    private const int ManyPages = 200;
    // A page that is shown in another shape than its text describes would be marked in the wrong places.
    private const double ShapeTolerance = 0.02;
    private const double MaxScrollStep = 60;
    private static readonly TimeSpan ScrollInterval = TimeSpan.FromMilliseconds(16);

    private readonly PdfDocumentSource _document;
    private readonly PdfPreviewPresenter _presenter;
    private readonly ScrollViewer _viewer;
    private readonly PdfPagesView _pages;
    private readonly Path _mark;
    private readonly Action<string> _showStatus;
    private readonly Action<string> _setClipboard;
    private readonly DispatcherQueueTimer _scrolling;
    private readonly Dictionary<string, WordsSegmenter> _words = [];
    private PdfTextSelector? _selector;
    private Point _pointer;
    private bool _isSelecting;
    private bool _isWanted;
    private bool _isLoading;
    private bool _isCopying;
    private int _loads;
    private int _version;
    private object? _marked;

    /// <param name="mark">Drawn above the pages, whose pictures would cover it.</param>
    public PdfTextSelection(
        PdfDocumentSource document, PdfPreviewPresenter presenter, ScrollViewer viewer, PdfPagesView pages, Path mark,
        DispatcherQueue dispatcherQueue, Action<string> showStatus)
    {
        (_document, _presenter, _viewer, _pages, _mark, _showStatus) = (document, presenter, viewer, pages, mark, showStatus);
        _setClipboard = static text =>
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        };
        _scrolling = dispatcherQueue.CreateTimer();
        _scrolling.Interval = ScrollInterval;
        _scrolling.Tick += (_, _) => ScrollTowardsPointer();
        presenter.ViewUpdated += FollowView;
    }

    public int LoadCount => _loads;
    public event Action? LayoutChanged;

    public bool HasSelection => _selector?.HasSelection == true;

    /// <summary>Whether there may be text to select.</summary>
    public bool IsAvailable => _presenter.IsVisible && (_document.IsAvailable || _document.Info is not null);

    /// <summary>Reads the text of the pages in view, from now on also of those that come into view.</summary>
    public void Prepare()
    {
        if (_isWanted || !IsAvailable)
            return;
        _isWanted = true;
        _ = LoadAsync();
    }

    /// <summary>The mouse moved without a button pressed.</summary>
    public void Hover(Point viewerPoint)
    {
        Prepare();
        _pointer = viewerPoint;
        ShowCursor();
    }

    /// <summary>Whether a press begins a selection. It does so on text only.</summary>
    /// <param name="clicks">Two select a word and three a line.</param>
    public bool TryPress(Point viewerPoint, int clicks, bool extend)
    {
        Prepare();
        (int page, double x, double y) = Locate(viewerPoint);
        extend &= HasSelection;
        if (TextOf(page) is not { } lines || !(extend || lines.IsOver(x, y)))
            return false;
        _selector ??= new PdfTextSelector(_presenter.PageCount, TextOf, FindWord);
        if (clicks == 2)
            _selector.SelectWord(page, x, y);
        else if (clicks == 3)
            _selector.SelectLine(page, x, y);
        else
            _selector.Press(page, x, y, extend);
        _isSelecting = true;
        // Ctrl+C would still belong to the search box.
        if (FocusManager.GetFocusedElement(_viewer.XamlRoot) is TextBox)
            _presenter.FocusContent();
        Show();
        return true;
    }

    /// <summary>The mouse moved after a press that began a selection.</summary>
    public void Drag(Point viewerPoint)
    {
        if (!_isSelecting)
            return;
        _pointer = viewerPoint;
        DragToPointer();
        if (ScrollStep() == default)
            _scrolling.Stop();
        else if (!_scrolling.IsRunning)
            _scrolling.Start();
    }

    public void Release()
    {
        _isSelecting = false;
        _scrolling.Stop();
    }

    public bool TryClear()
    {
        if (!HasSelection)
            return false;
        Release();
        _selector!.Clear();
        Show();
        return true;
    }

    /// <summary>Another file is shown.</summary>
    public void End()
    {
        Release();
        _version++;
        (_selector, _isWanted, _marked) = (null, false, null);
        _mark.Data = null;
        _pages.ShowCursor(overText: false);
    }

    public bool TryHandleKey(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
    {
        if (!controlDown || shiftDown || !IsAvailable)
            return false;
        switch (key)
        {
            case VirtualKey.C when HasSelection:
                if (!repeat)
                    Copy();
                return true;
            case VirtualKey.A:
                if (!repeat)
                    SelectAll();
                return true;
            default:
                return false;
        }
    }

    public async void SelectAll()
    {
        int version = _version;
        if (await _document.OpenAsync() is null)
        {
            if (version == _version)
                _showStatus(UiStrings.Get("PdfTextUnavailable"));
            return;
        }
        if (version != _version)
            return;
        _isWanted = true;
        _selector ??= new PdfTextSelector(_presenter.PageCount, TextOf, FindWord);
        _selector.SelectAll();
        Show();
        await LoadAsync();
        // Nothing would show that there is nothing.
        (int first, int last) = _presenter.VisiblePages;
        if (version == _version && first <= last
            && Enumerable.Range(first, last - first + 1).All(page => _document.Page(page) is { Text.Length: 0 }))
        {
            _showStatus(UiStrings.Get("PdfTextNone"));
        }
    }

    public async void Copy()
    {
        if (_isCopying || _selector is not { HasSelection: true } selector)
            return;
        int version = _version;
        _isCopying = true;
        try
        {
            (string text, bool complete) = await ReadAsync(selector.Range);
            if (version != _version)
                return;
            if (text.Length == 0)
            {
                _showStatus(UiStrings.Get(complete ? "PdfTextNone" : "PdfTextUnavailable"));
                return;
            }
            _setClipboard(text);
            _showStatus(UiStrings.Format(
                UiStrings.Get(complete ? "ImageTextCopiedFormat" : "PdfTextPartialCopiedFormat"),
                text.Count(static character => !char.IsWhiteSpace(character))));
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "copy PDF text failed: " + ex.GetType().Name);
            _showStatus(UiStrings.Get("PdfTextUnavailable"));
        }
        finally
        {
            _isCopying = false;
        }
    }

    // The selection may change meanwhile, but not what was asked for.
    private async Task<(string Text, bool Complete)> ReadAsync((PdfTextPosition Start, PdfTextPosition End) range)
    {
        int version = _version;
        int last = Math.Min(range.End.Page, _presenter.PageCount - 1);
        if (last - range.Start.Page > ManyPages)
            _showStatus(UiStrings.Get("PdfTextCopying"));
        bool complete = true;
        var copied = new StringBuilder();
        for (int page = range.Start.Page; page <= last; page++)
        {
            PdfPageLines? lines = await _document.ReadAsync(page, last);
            if (version != _version)
                return ("", false);
            if (lines is null)
                return (copied.ToString(), false);
            complete &= !lines.Page.Truncated && !lines.Page.Failed;
            (int start, int end) = PdfTextSelector.OnPage(range, page, lines.Text.Length);
            if (end - start > MaxCopiedChars - copied.Length)
                return (copied.ToString(), false);
            PdfTextSelector.Append(copied, lines.Text.AsSpan(start, end - start));
        }
        return (copied.ToString(), complete);
    }

    private async Task LoadAsync()
    {
        if (_isLoading)
            return;
        _isLoading = true;
        int version = _version;
        while (_isWanted)
        {
            (int first, int last) = _presenter.VisiblePages;
            last = Math.Min(last + 1, _presenter.PageCount - 1);
            while (first <= last && _document.Page(first) is not null)
                first++;
            if (first > last)
                break;
            PdfPageLines? read = await _document.ReadAsync(first, last);
            if (version != _version)
            {
                // The next file may have been wanted while the last one still kept this busy.
                version = _version;
                continue;
            }
            if (read is null)
                break;
            _loads++;
            if (_isSelecting)
                DragToPointer();
            Show();
            ShowCursor();
            LayoutChanged?.Invoke();
        }
        _isLoading = false;
    }

    private void FollowView()
    {
        if (!_isWanted)
            return;
        // The pages move below the mouse.
        if (_isSelecting && _scrolling.IsRunning)
            DragToPointer();
        Show();
        LayoutChanged?.Invoke();
        _ = LoadAsync();
    }

    private void DragToPointer()
    {
        (int page, double x, double y) = Locate(_pointer);
        _selector!.Drag(page, x, y);
        Show();
    }

    private void ShowCursor()
    {
        if (_isSelecting)
            return;
        (int page, double x, double y) = Locate(_pointer);
        _pages.ShowCursor(TextOf(page)?.IsOver(x, y) == true);
    }

    private void ScrollTowardsPointer()
    {
        (double x, double y) = ScrollStep();
        if (!_isSelecting || (x == 0 && y == 0))
        {
            _scrolling.Stop();
            return;
        }
        _viewer.ChangeView(_viewer.HorizontalOffset + x, _viewer.VerticalOffset + y, null, disableAnimation: true);
    }

    // The further the mouse is outside the viewer, the faster.
    private (double X, double Y) ScrollStep()
    {
        return (Step(_pointer.X, _viewer.ViewportWidth), Step(_pointer.Y, _viewer.ViewportHeight));

        static double Step(double at, double size)
        {
            double beyond = at < 0 ? at : Math.Max(0, at - size);
            return beyond == 0 ? 0 : Math.Clamp(beyond * 0.4 + Math.Sign(beyond) * 2, -MaxScrollStep, MaxScrollStep);
        }
    }

    /// <summary>The page at or beside a point of the viewer, and where that is in the text of the page.</summary>
    private (int Page, double X, double Y) Locate(Point viewerPoint)
    {
        Point point = _viewer.TransformToVisual(_pages).TransformPoint(viewerPoint);
        int page = _presenter.PageAt(point.Y);
        if (page >= _presenter.PageCount)
            return (page, 0, 0);
        Rect place = _presenter.PlaceOf(page);
        double scale = _document.Page(page) is { } lines ? ScaleOf(lines, place) : 1;
        return (page, (point.X - place.X) / scale, (point.Y - place.Y) / scale);
    }

    internal static double ScaleOf(PdfPageLines lines, Rect place)
        => place.Width / (lines.Page.Width * PdfDocumentJson.UnitsPerPoint);

    /// <summary>The text of a page if it is known and fits what is shown.</summary>
    internal PdfPageLines? TextOf(int page)
    {
        if (page < 0 || page >= _presenter.PageCount || _document.Page(page) is not { } lines)
            return null;
        Rect place = _presenter.PlaceOf(page);
        double shape = place.Width * lines.Page.Height / (place.Height * lines.Page.Width);
        return Math.Abs(shape - 1) <= ShapeTolerance ? lines : null;
    }

    private void Show()
    {
        if (!HasSelection)
        {
            (_mark.Data, _marked) = (null, null);
            return;
        }
        (int first, int last) = _presenter.VisiblePages;
        (first, last) = (Math.Max(0, first - 1), Math.Min(last + 1, _presenter.PageCount - 1));
        if (first > last)
            return;
        Rect origin = _presenter.PlaceOf(first);
        object marked = (_selector!.Range, first, last, origin, _presenter.PlaceOf(last), _loads);
        if (marked.Equals(_marked))
            return;
        _marked = marked;
        // Places near the end of a long document are too large for the precision of a drawing.
        Canvas.SetTop(_mark, origin.Y);
        _mark.Data = ImageTextLayer.ToGeometry(Enumerable.Range(first, last - first + 1).SelectMany(Boxes));

        IEnumerable<(double X, double Y)[]> Boxes(int page)
        {
            if (TextOf(page) is not { } lines)
                return [];
            Rect place = _presenter.PlaceOf(page);
            double scale = ScaleOf(lines, place);
            (int start, int end) = PdfTextSelector.OnPage(_selector.Range, page, lines.Text.Length);
            return lines.Boxes(start, end).Select(corners => Array.ConvertAll(
                corners, corner => (place.X + corner.X * scale, place.Y - origin.Y + corner.Y * scale)));
        }
    }

    // Windows also knows the words of Chinese, which has no spaces between them.
    private (int Start, int End) FindWord(string text, int character)
    {
        int first = character > 0 ? text.LastIndexOf('\n', character - 1) + 1 : 0;
        int end = text.IndexOf('\n', character);
        string line = text[first..(end < 0 ? text.Length : end)];
        string language = text[character] >= '\u2E80' ? "zh-CN" : "und";
        try
        {
            if (!_words.TryGetValue(language, out WordsSegmenter? words))
                _words[language] = words = new WordsSegmenter(language);
            TextSegment word = words.GetTokenAt(line, (uint)(character - first)).SourceTextSegment;
            (int from, int to) = (first + (int)word.StartPosition, first + (int)(word.StartPosition + word.Length));
            if (from <= character && character < to)
                return (from, to);
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "word lookup failed: " + ex.GetType().Name);
        }
        return (character, character + 1);
    }
}
