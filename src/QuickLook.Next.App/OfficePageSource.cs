using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>A page together with the layout that holds the artwork it shares with others.</summary>
internal sealed record OfficeLoadedPage(OfficeLayout Layout, OfficePage Page);

/// <summary>
/// The pages of the open Office preview. The parser sends the first ones; this asks for the others as
/// they come near the viewport, one request at a time, and lets go of those far away. All members
/// belong to the UI thread.
/// </summary>
internal sealed class OfficePageSource(
    Func<string, int, int, CancellationToken, Task<OfficeLayout?>>? loadPages,
    Action changed,
    TimeSpan? settleDelay = null)
{
    internal const int PagesPerRequest = 16;
    internal const int PagesAhead = 8;
    internal const int PagesBehind = 4;
    internal const int MaxLoadedPages = 96;
    private const int FailureMemoryPages = 24;

    // Dragging the scroll bar passes many pages that nobody wants to see.
    private readonly TimeSpan _settleDelay = settleDelay ?? TimeSpan.FromMilliseconds(40);
    private readonly Dictionary<int, OfficeLoadedPage> _pages = [];
    // A failed batch tells us nothing about each page. Ask for it alone when it is visible.
    private readonly HashSet<int> _deferredPages = [];
    private readonly HashSet<int> _failedPages = [];
    private OfficeLayout? _layout;
    private (double Width, double Height)[] _sizes = [];
    private string? _parentPreviewRequestId;
    private (int First, int Last) _wanted;
    private bool _scrollingBack;
    private PageRequest? _request;
    private bool _wantsExactCount;
    private int _pagesPerAnswer = PagesPerRequest;

    /// <summary>Pages that can be shown.</summary>
    public int PageCount { get; private set; }
    /// <summary>Pages of the file, which may be more than can be shown.</summary>
    public int TotalPageCount { get; private set; }
    // An estimate provides scroll extent only. Never announce it as a file property.
    public bool TotalIsEstimate { get; private set; }
    public event Action<string, int>? PageCountResolved;

    public void Start(string? parentPreviewRequestId, OfficeLayout layout)
    {
        Clear();
        _layout = layout with { Pages = [] };
        TotalIsEstimate = layout.TotalIsEstimate;
        int count = Math.Min(layout.Pages.Length, NativeAbi.MaxOfficePages);
        for (int index = 0; index < count; index++)
            _pages.Add(index, new OfficeLoadedPage(_layout, layout.Pages[index]));

        // Without a parent there is nobody to ask, and only the pages that came along can be shown.
        bool hasMore = loadPages is not null
            && !string.IsNullOrWhiteSpace(parentPreviewRequestId)
            && layout.LayoutKind is "document" or "presentation"
            && layout.RepresentedPageCount > layout.Pages.Length;
        if (hasMore)
        {
            _parentPreviewRequestId = parentPreviewRequestId;
            _wantsExactCount = layout.TotalIsEstimate;
            count = layout.TotalIsEstimate
                ? Math.Max(layout.RepresentedPageCount, layout.TotalPageCount)
                : layout.RepresentedPageCount;
        }
        SetPageCount(count, layout.TotalPageCount);
        ReadSizes(layout);
    }

    public void Clear()
    {
        CancelRequest();
        _pages.Clear();
        _deferredPages.Clear();
        _failedPages.Clear();
        _layout = null;
        _sizes = [];
        _parentPreviewRequestId = null;
        _wanted = default;
        _scrollingBack = false;
        _wantsExactCount = false;
        _pagesPerAnswer = PagesPerRequest;
        PageCount = 0;
        TotalPageCount = 0;
        TotalIsEstimate = false;
    }

    public OfficeLoadedPage? PageOrNull(int index) => _pages.GetValueOrDefault(index);

    public bool HasFailed(int index) => _failedPages.Contains(index);

    /// <summary>A page's size before scaling. It is a guess until the page has arrived.</summary>
    public (double Width, double Height) SizeOf(int index)
    {
        var (width, height) = index < _sizes.Length
            ? _sizes[index]
            : _sizes.Length > 0 ? _sizes[^1] : (_layout?.Width ?? 0, _layout?.Height ?? 0);
        if (_pages.TryGetValue(index, out OfficeLoadedPage? loaded))
        {
            width = loaded.Page.Width > 0 ? loaded.Page.Width : width;
            height = loaded.Page.Height > 0 ? loaded.Page.Height : height;
        }
        return (PageEdge(width), PageEdge(height));
    }

    /// <summary>Asks for what is missing around the pages in the viewport, first those in it.</summary>
    public void Want(int first, int last)
    {
        if (_parentPreviewRequestId is null || PageCount == 0)
            return;
        first = Math.Clamp(first, 0, PageCount - 1);
        if (first != _wanted.First)
            _scrollingBack = first < _wanted.First;
        _wanted = (first, Math.Clamp(last, first, PageCount - 1));
        // Coming back to a page that could not be loaded tries it again.
        bool FarAway(int index) =>
            index < _wanted.First - FailureMemoryPages || index > _wanted.Last + FailureMemoryPages;
        _failedPages.RemoveWhere(FarAway);
        _deferredPages.RemoveWhere(FarAway);
        TrimPages();
        RequestNext();
    }

    private void RequestNext()
    {
        if (_request is { } running)
        {
            int? missing = FirstMissing(_wanted.First, _wanted.Last);
            // Starting over for a page that is already on its way would leave it blank for as long as
            // someone keeps scrolling. If the answer ends before it, the next request starts with it.
            if (missing is not { } index || running.Contains(index))
                return;
            CancelRequest();
        }
        if (_parentPreviewRequestId is not { } parent || NextRange() is not var (first, count))
            return;
        _request = new PageRequest(first, count, isPrefetch: !IsVisible(first));
        _ = LoadAsync(_request, parent);
    }

    private (int First, int Count)? NextRange()
    {
        int? Before() => FirstMissing(_wanted.First - PagesBehind, _wanted.First - 1);
        int? After() => FirstMissing(_wanted.Last + 1, _wanted.Last + PagesAhead);

        int? start = FirstMissing(_wanted.First, _wanted.Last)
            ?? (_scrollingBack ? Before() ?? After() : After() ?? Before())
            // Any later page brings the exact page count along.
            ?? (_wantsExactCount ? FirstMissing(0, PageCount - 1) : null);
        if (start is not { } first)
            return null;
        if (_deferredPages.Contains(first))
            return (first, 1);
        int last = first;
        while (last - first + 1 < PagesPerRequest && IsMissing(last + 1))
            last++;
        // Presentations open the file for every request, so scrolling back also reads whole batches. They
        // end next to the viewport and hold no more than an answer can carry: it drops their end.
        if (last < _wanted.First)
        {
            while (last - first + 1 < _pagesPerAnswer && IsMissing(first - 1))
                first--;
            first = Math.Max(first, last - _pagesPerAnswer + 1);
        }
        return (first, last - first + 1);
    }

    private int? FirstMissing(int first, int last)
    {
        for (int index = Math.Max(0, first); index <= Math.Min(last, PageCount - 1); index++)
            if (IsMissing(index) || (IsVisible(index) && _deferredPages.Contains(index)))
                return index;
        return null;
    }

    private bool IsVisible(int index) => index >= _wanted.First && index <= _wanted.Last;

    private bool IsMissing(int index)
        => index >= 0 && index < PageCount && !_pages.ContainsKey(index)
            && !_failedPages.Contains(index) && !_deferredPages.Contains(index);

    private async Task LoadAsync(PageRequest request, string parent)
    {
        OfficeLayout? layout = null;
        bool declined = false;
        try
        {
            if (_settleDelay > TimeSpan.Zero)
                await Task.Delay(_settleDelay, request.Token);
            layout = await loadPages!(parent, request.First + 1, request.Count, request.Token);
            declined = layout is null;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagLog.Write("App", "Office page load failed: " + ex.Message);
        }
        request.Dispose();
        // Another file or a jump to other pages has taken over.
        if (!ReferenceEquals(_request, request))
            return;
        _request = null;
        bool wasEstimate = TotalIsEstimate;
        int previousTotal = TotalPageCount;
        if (!Accept(request, layout))
        {
            _wantsExactCount = false;
            for (int index = request.First; index < request.First + request.Count; index++)
            {
                // Never loop on a visible single-page failure or immediately replay a
                // malformed answer or transport exception. A prefetch may now be in view.
                if ((request.Count > 1 || request.IsPrefetch) && (declined || !IsVisible(index)))
                    _deferredPages.Add(index);
                else
                {
                    _deferredPages.Remove(index);
                    _failedPages.Add(index);
                }
            }
        }
        else if (!TotalIsEstimate && (wasEstimate || previousTotal != TotalPageCount))
        {
            PageCountResolved?.Invoke(parent, TotalPageCount);
        }
        changed();
        RequestNext();
    }

    private bool Accept(PageRequest request, OfficeLayout? layout)
    {
        if (layout is null
            || layout.LayoutKind != _layout?.LayoutKind
            || !OfficePagesJson.IsValid(layout, request.First + 1, request.Count))
        {
            return false;
        }
        _wantsExactCount = false;
        TotalIsEstimate = layout.TotalIsEstimate;
        SetPageCount(layout.RepresentedPageCount, layout.TotalPageCount);
        ReadSizes(layout);
        // Pages with a lot on them come a few at a time.
        _pagesPerAnswer = layout.Pages.Length < Math.Min(request.Count, PageCount - request.First)
            ? Math.Max(1, layout.Pages.Length)
            : Math.Min(PagesPerRequest, _pagesPerAnswer * 2);
        OfficeLayout shared = layout with { Pages = [] };
        for (int offset = 0; offset < layout.Pages.Length; offset++)
        {
            _deferredPages.Remove(request.First + offset);
            _pages[request.First + offset] = new OfficeLoadedPage(shared, layout.Pages[offset]);
        }
        TrimPages();
        return true;
    }

    private void SetPageCount(int shown, int total)
    {
        PageCount = Math.Clamp(shown, 0, NativeAbi.MaxOfficePages);
        TotalPageCount = Math.Max(total, PageCount);
        foreach (int index in _pages.Keys.Where(index => index >= PageCount).ToArray())
            _pages.Remove(index);
        if (PageCount > 0)
            _wanted = (Math.Min(_wanted.First, PageCount - 1), Math.Min(_wanted.Last, PageCount - 1));
    }

    private void ReadSizes(OfficeLayout layout)
    {
        var sizes = new List<(double, double)>();
        foreach (OfficePageSize run in layout.PageSizes ?? [])
        {
            int count = Math.Clamp(run.Count, 0, PageCount - sizes.Count);
            sizes.AddRange(Enumerable.Repeat((run.Width, run.Height), count));
        }
        _sizes = [.. sizes];
    }

    private void TrimPages()
    {
        // A preview that cannot ask again keeps everything it has.
        if (_parentPreviewRequestId is null || _pages.Count <= MaxLoadedPages)
            return;
        foreach (int index in _pages.Keys
                     .OrderByDescending(index => Math.Max(_wanted.First - index, index - _wanted.Last))
                     .Take(_pages.Count - MaxLoadedPages)
                     .ToArray())
        {
            _pages.Remove(index);
        }
    }

    private void CancelRequest()
    {
        PageRequest? request = _request;
        _request = null;
        request?.Cancel();
    }

    private static double PageEdge(double value) => double.IsFinite(value) ? Math.Clamp(value, 96, 10_000) : 96;

    private sealed class PageRequest(int first, int count, bool isPrefetch) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();

        public int First { get; } = first;
        public int Count { get; } = count;
        public bool IsPrefetch { get; } = isPrefetch;
        public CancellationToken Token => _cancellation.Token;

        public bool Contains(int index) => index >= First && index < First + Count;

        public void Cancel() => _cancellation.Cancel();

        public void Dispose() => _cancellation.Dispose();
    }
}
