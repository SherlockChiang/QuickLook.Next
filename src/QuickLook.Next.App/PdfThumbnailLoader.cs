namespace QuickLook.Next.App;

/// <summary>
/// Gets the pictures for a list of pages, one at a time and those in view first. Used on the window's
/// thread only.
/// </summary>
/// <param name="draw">Null when the page cannot be drawn. Throws when nobody could answer.</param>
/// <param name="show">Gets null for a page whose picture is given up.</param>
/// <param name="view">The first and the last page in view.</param>
internal sealed class PdfThumbnailLoader<T>(
    Func<int, CancellationToken, Task<T?>> draw, Action<int, T?> show, Func<(int First, int Last)> view)
    where T : class
{
    /// <summary>Pictures that stay when their pages leave the list.</summary>
    public const int MaxKept = 96;

    private readonly HashSet<int> _wanted = [];
    private readonly HashSet<int> _failed = [];
    private readonly Dictionary<int, long> _kept = [];
    private CancellationTokenSource? _document;
    private bool _isDrawing;
    private long _uses;

    public void Begin()
    {
        End();
        _document = new CancellationTokenSource();
    }

    public void End()
    {
        _document?.Cancel();
        _document?.Dispose();
        _document = null;
        _wanted.Clear();
        _failed.Clear();
        _kept.Clear();
    }

    /// <summary>The page is in the list or near its visible part.</summary>
    public void Want(int page)
    {
        _wanted.Add(page);
        if (_kept.ContainsKey(page))
            _kept[page] = ++_uses;
    }

    public void Release(int page) => _wanted.Remove(page);

    /// <summary>Pictures of another size are needed. Those in the list stay until they are drawn again.</summary>
    public void Redraw()
    {
        foreach (int page in _kept.Keys.Except(_wanted).ToArray())
            show(page, null);
        _kept.Clear();
    }

    /// <summary>Goes on until every wanted page has a picture, or the host does not answer.</summary>
    public async void Update()
    {
        if (_isDrawing)
            return;
        _isDrawing = true;
        try
        {
            while (_document is { } document && Next() is { } page)
            {
                T? picture;
                try
                {
                    picture = await draw(page, document.Token);
                }
                catch (TimeoutException)
                {
                    // The pages that are read took all the time.
                    continue;
                }
                catch (Exception)
                {
                    if (ReferenceEquals(document, _document))
                        return;
                    continue;
                }
                if (!ReferenceEquals(document, _document))
                    continue;
                if (picture is null)
                    _failed.Add(page);
                else
                    Keep(page, picture);
            }
        }
        finally
        {
            _isDrawing = false;
        }
    }

    private void Keep(int page, T picture)
    {
        _kept[page] = ++_uses;
        show(page, picture);
        while (_kept.Count > MaxKept)
        {
            int? oldest = null;
            foreach (var (kept, used) in _kept)
            {
                if (!_wanted.Contains(kept) && (oldest is null || used < _kept[oldest.Value]))
                    oldest = kept;
            }
            if (oldest is not { } given)
                break;
            _kept.Remove(given);
            show(given, null);
        }
    }

    private int? Next()
    {
        (int first, int last) = view();
        int? next = null;
        foreach (int page in _wanted)
        {
            if (!_kept.ContainsKey(page) && !_failed.Contains(page)
                && (next is null || (Distance(page), page).CompareTo((Distance(next.Value), next.Value)) < 0))
            {
                next = page;
            }
        }
        return next;

        int Distance(int page) => page < first ? first - page : Math.Max(0, page - last);
    }
}
