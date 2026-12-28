using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Windows.System;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace QuickLook.Next.App;

internal sealed class PdfPreviewPresenter : IPagedPreview
{
    public event Action<int>? CurrentPageChanged;

    /// <summary>The pages in view, or the places and sizes of pages, may have changed.</summary>
    public event Action? ViewUpdated;

    /// <summary>The number of pages of a new document is known. Something may still take room beside them.</summary>
    public event Action? Opening;

    public bool IsVisible => _scrollViewer.Visibility == Visibility.Visible;
    public bool CanTurnPages => IsVisible;
    public void FocusContent()
    {
        // A scroll viewer takes the focus only while it is a tab stop, and keeps it afterwards.
        _scrollViewer.IsTabStop = true;
        _scrollViewer.Focus(FocusState.Programmatic);
        _scrollViewer.IsTabStop = false;
    }

    private enum PdfPageState
    {
        Requested,
        Rendering,
        Rendered,
        Released,
        Failed,
    }

    private const double PageSpacing = 16;
    private const double PagePanelTopPadding = 16;
    // The rounded border of the viewer, and a little room beside pages that fill it.
    private const double ViewerBorder = 2;
    private const double ViewerSideRoom = 4;
    private const double MinViewerWidth = 160;
    private const double WindowSizeTolerance = 12;
    // The title bar, and the margin and border of the viewer.
    private const double WindowChromeHeight = 52 + PreviewWindowBounds.ContentMargin + ViewerBorder;
    private const double PanStep = 48;
    // The render host measures pages in DIPs.
    private const double UnitsPerPoint = 96 / 72.0;
    // The pager bar covers the top of the view, so a place that was gone to is shown below it.
    private const double PlaceMargin = 76;
    private const double ReadingShare = 0.25;
    private const double MaxAnimatedViews = 5;
    private const VirtualKey OemPlus = (VirtualKey)0xBB;
    private const VirtualKey OemMinus = (VirtualKey)0xBD;
    private static readonly TimeSpan SharpenDelay = TimeSpan.FromMilliseconds(120);
    private const int OffscreenSurfaceCachePages = 5;
    private const int MaxActivePageHosts = 64;
    private const int PageHostOverscan = 4;

    private static readonly SolidColorBrush PageBackground = new(Microsoft.UI.Colors.White);
    private static readonly SolidColorBrush PageFailureForeground = new(Microsoft.UI.Colors.Black);

    private readonly ScrollViewer _scrollViewer;
    private readonly StackPanel _pagesPanel;
    private readonly PreviewPagerBar _pager;
    private readonly Border _documentStatePanel;
    private readonly TextBlock _documentStateText;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Func<Compositor?> _compositorProvider;
    private readonly Func<RasterHostSupervisor?> _supervisorProvider;
    private readonly PdfViewportUpdateScheduler _viewportUpdates;
    private readonly DispatcherQueueTimer _sharpenTimer;
    private readonly PdfPageLayout _layout = new(PageSpacing);

    private readonly Dictionary<int, Border> _pageHosts = new();
    private readonly HashSet<int> _requestedPages = new();
    private readonly Dictionary<int, PdfPageState> _pageStates = new();
    private readonly Dictionary<int, long> _pageGenerations = new();
    private readonly Dictionary<int, long> _pageLastTouched = new();
    private readonly HashSet<int> _failedPages = new();
    private readonly Dictionary<int, (int Width, int Height)> _requestedSizes = new();
    private readonly Dictionary<int, ShownPage> _shownPages = new();
    private readonly PageTurnTarget _turn = new();

    // The picture on a page. It stays until the page has been drawn again for another size.
    private readonly record struct ShownPage(long Generation, uint Width, uint Height);

    private string? _requestId;
    private long _touchTick;
    private int _currentPageIndex;
    private int _pageCount;
    private Border? _topSpacer;
    private Border? _bottomSpacer;
    private int _firstHostedPage;
    private int _lastHostedPage;
    private double _lastScrollOffset;
    private double _zoom = PageZoom.Fit;
    private double? _zoomTarget;
    private bool _isViewMoving;
    private bool _isResizing;
    private bool _startAtTop;
    private double? _awaitedWidth;
    private int _renderVersion;
    private long _nextPageGeneration;

    public PdfPreviewPresenter(
        ScrollViewer scrollViewer,
        StackPanel pagesPanel,
        PreviewPagerBar pager,
        Border documentStatePanel,
        TextBlock documentStateText,
        DispatcherQueue dispatcherQueue,
        Func<Compositor?> compositorProvider,
        Func<RasterHostSupervisor?> supervisorProvider)
    {
        _scrollViewer = scrollViewer;
        _pagesPanel = pagesPanel;
        _pager = pager;
        _documentStatePanel = documentStatePanel;
        _documentStateText = documentStateText;
        _dispatcherQueue = dispatcherQueue;
        _compositorProvider = compositorProvider;
        _supervisorProvider = supervisorProvider;
        _viewportUpdates = new PdfViewportUpdateScheduler(
            callback => _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () => callback()),
            RequestVisiblePages);
        _sharpenTimer = dispatcherQueue.CreateTimer();
        _sharpenTimer.Interval = SharpenDelay;
        _sharpenTimer.IsRepeating = false;
        _sharpenTimer.Tick += (_, _) =>
        {
            _isResizing = false;
            QueueVisiblePageRequest();
        };
        _pagesPanel.Spacing = 0;
        _scrollViewer.MinZoomFactor = (float)PageZoom.Min;
        _scrollViewer.MaxZoomFactor = (float)PageZoom.Max;
        _scrollViewer.ViewChanged += (_, args) =>
        {
            _turn.OnViewChanged(args.IsIntermediate);
            QueueVisiblePageRequest();
            _isViewMoving = args.IsIntermediate;
            FollowZoom();
        };
        _scrollViewer.SizeChanged += (_, _) => QueueVisiblePageRequest();
    }

    public int PageCount => _pageCount;

    public string? RequestId => _requestId;

    /// <summary>Whether a page is on screen, or known to have no picture.</summary>
    public bool HasShownPage => _shownPages.Count > 0 || _failedPages.Count > 0;

    /// <summary>The printed size of a page, in the units of the render host.</summary>
    public (double Width, double Height) PageSize(int pageIndex)
        => (_layout.PageWidth(pageIndex), _layout.PageHeight(pageIndex));

    /// <summary>The first and the last page in view. The last one is before the first when there is none.</summary>
    public (int First, int Last) VisiblePages { get; private set; } = (0, -1);

    /// <summary>How far the pages are scrolled.</summary>
    public double Offset => ScrollOffset;

    /// <summary>Width of the window that something beside the pages takes.</summary>
    public double SideRoom { private get; set; }

    private double PixelsPerDip => _scrollViewer.XamlRoot?.RasterizationScale is > 0 and var scale ? scale : 1;
    // The viewer still reports the previous file's position until its next layout.
    private double ScrollOffset => _startAtTop ? 0 : _scrollViewer.VerticalOffset;
    private double Zoom => _startAtTop ? PageZoom.Fit : _scrollViewer.ZoomFactor;

    public PreviewRenderResult Render(string requestId, PreviewReady ready, (double Width, double Height) maxContent)
    {
        Clear();
        _requestId = requestId;
        _currentPageIndex = 0;
        int version = _renderVersion;

        _pageCount = Math.Max(0, ready.PageCount);
        if (_pageCount == 0)
        {
            Opening?.Invoke();
            // Host responses are untrusted; Windows.Data.Pdf normally rejects zero-page inputs
            // before RasterHost can publish a ready result, but the App must not invent page one.
            _scrollViewer.ChangeView(0, 0, (float)PageZoom.Fit, disableAnimation: true);
            _pager.IsVisible = false;
            UpdatePager();
            UpdateDocumentState();
            return new PreviewRenderResult(
                UiStrings.PdfDocumentEmptyStatus,
                Math.Min(maxContent.Width, 640),
                Math.Min(maxContent.Height, 420));
        }

        double pageWidth = Math.Max(1, ready.PageWidth > 0 ? ready.PageWidth : ready.PreferredWidth);
        double pageHeight = Math.Max(1, ready.PageHeight > 0 ? ready.PageHeight : ready.PreferredHeight);
        _layout.Reset(_pageCount, pageWidth, pageHeight, ready.PdfPageGeometries);
        Opening?.Invoke();
        double targetPageWidth = Math.Max(320, maxContent.Width - 32 - SideRoom);
        _layout.Arrange(targetPageWidth, maxContent.Height - WindowChromeHeight, PixelsPerDip);
        _pagesPanel.Width = _layout.ContentWidth;
        UpdatePageHosts(0, Math.Min(_pageCount - 1, MaxActivePageHosts - 1));

        _startAtTop = true;
        _scrollViewer.ChangeView(0, 0, (float)PageZoom.Fit, disableAnimation: true);
        _pager.IsVisible = true;
        _pager.ShowsZoom = true;
        UpdatePager();
        UpdateDocumentState();
        var result = new PreviewRenderResult(
            UiStrings.BuildPreviewStatus(ready.Kind, ready.Title),
            Math.Min(maxContent.Width, _layout.Width(0) + 64 + SideRoom),
            Math.Min(maxContent.Height, _layout.Height(0) + 96));
        _awaitedWidth = result.Width - SideRoom;
        QueueVisiblePageRequest();
        // A full-screen window keeps its size.
        Task.Delay(100).ContinueWith(_ => _dispatcherQueue.TryEnqueue(() =>
        {
            if (version != _renderVersion)
                return;
            _awaitedWidth = null;
            RequestVisiblePages();
        }));
        return result;
    }

    public bool AttachSurface(PreviewSurface surface, out string? error)
    {
        error = null;
        if (!PreviewSurfaceFormats.IsKnown(surface.Format)
            || surface.Width == 0
            || surface.Height == 0
            || (surface.IsHdr is { } declaredHdr
                && declaredHdr != PreviewSurfaceFormats.IsHdr(surface.Format)))
        {
            CompositionInterop.CloseSharedHandle((nint)surface.SharedHandle);
            error = "surface format is unsupported or inconsistent";
            return false;
        }

        Compositor? compositor = _compositorProvider();
        if (compositor is null || !_pageHosts.TryGetValue(surface.PageIndex, out var pageHost))
        {
            CompositionInterop.CloseSharedHandle((nint)surface.SharedHandle);
            return true;
        }
        if (surface.PageGeneration <= 0
            || !_pageGenerations.TryGetValue(surface.PageIndex, out long currentGeneration)
            || currentGeneration != surface.PageGeneration)
        {
            CompositionInterop.CloseSharedHandle((nint)surface.SharedHandle);
            return true;
        }
        if (!_pageStates.TryGetValue(surface.PageIndex, out PdfPageState state)
            || state is not (PdfPageState.Requested or PdfPageState.Rendering))
        {
            CompositionInterop.CloseSharedHandle((nint)surface.SharedHandle);
            return true;
        }

        var (compSurface, hr) = CompositionInterop.CreateSurfaceForHandle(compositor, (nint)surface.SharedHandle);
        if (hr < 0 || compSurface is null)
        {
            error = $"pdf page failed 0x{hr:X8}";
            MarkPageFailed(pageHost, surface.PageIndex, timedOut: false);
            return false;
        }

        TouchPage(surface.PageIndex);
        SetPageState(surface.PageIndex, PdfPageState.Rendered);
        _failedPages.Remove(surface.PageIndex);
        ClearPageVisualState(pageHost);
        UpdateDocumentState();
        CloseShownPage(surface.PageIndex);

        var brush = compositor.CreateSurfaceBrush(compSurface);
        brush.Stretch = CompositionStretch.Fill;
        var sprite = compositor.CreateSpriteVisual();
        sprite.Size = new Vector2(surface.Width, surface.Height);
        sprite.Brush = brush;
        ElementCompositionPreview.SetElementChildVisual(pageHost, sprite);
        _shownPages[surface.PageIndex] = new(surface.PageGeneration, surface.Width, surface.Height);
        PlaceSurface(surface.PageIndex);
        _dispatcherQueue.TryEnqueue(() => pageHost.InvalidateArrange());
        // The view may have changed again while the page was drawn.
        QueueVisiblePageRequest();
        return true;
    }

    public bool HandlePageError(PreviewPageError error)
    {
        if (!string.Equals(_requestId, error.RequestId, StringComparison.Ordinal)
            || !_pageGenerations.TryGetValue(error.PageIndex, out long currentGeneration)
            || currentGeneration != error.PageGeneration
            || !_pageStates.TryGetValue(error.PageIndex, out PdfPageState state)
            || state is not (PdfPageState.Requested or PdfPageState.Rendering)
            || !_pageHosts.TryGetValue(error.PageIndex, out Border? pageHost))
            return false;

        if (_shownPages.ContainsKey(error.PageIndex))
        {
            // Only a sharper picture is missing.
            SetPageState(error.PageIndex, PdfPageState.Rendered);
            return false;
        }

        MarkPageFailed(pageHost, error.PageIndex, error.TimedOut);
        return true;
    }

    /// <summary>
    /// A new host serves this document. The lost one never answers its requests, so they are made again.
    /// Pages keep the picture they show, and a page that failed stays failed: it may be what ended the host.
    /// </summary>
    public void OnHostReplaced(string requestId)
    {
        if (!string.Equals(_requestId, requestId, StringComparison.Ordinal))
            return;
        foreach (int pageIndex in _requestedPages.ToArray())
        {
            if (_pageStates[pageIndex] is not (PdfPageState.Requested or PdfPageState.Rendering))
                continue;
            if (_shownPages.TryGetValue(pageIndex, out ShownPage shown))
            {
                _requestedSizes[pageIndex] = ((int)shown.Width, (int)shown.Height);
                SetPageState(pageIndex, PdfPageState.Rendered);
            }
            else
            {
                _requestedPages.Remove(pageIndex);
            }
        }
        QueueVisiblePageRequest();
    }

    /// <summary>The window moved to a display with another scale, or the scale of its display changed.</summary>
    public void FollowDisplay() => QueueVisiblePageRequest();

    public void RequestVisiblePages()
    {
        _viewportUpdates.Reset();
        RasterHostSupervisor? supervisor = _supervisorProvider();
        if (supervisor is null || _requestId is null || _scrollViewer.Visibility != Visibility.Visible)
            return;

        if (_pageCount == 0)
            return;

        if (IsAwaitingWindow())
            return;
        FollowViewer();
        double zoom = Zoom;
        double viewportHeight = Math.Max(1, _scrollViewer.ViewportHeight) / zoom;
        double scrollOffset = ScrollOffset;
        bool scrollingDown = scrollOffset >= _lastScrollOffset;
        _lastScrollOffset = scrollOffset;
        double top = scrollOffset / zoom - PagePanelTopPadding;
        int firstVisible = _layout.PageAt(top);
        int lastVisible = _layout.PageAt(top + viewportHeight);
        int centered = _layout.CurrentPage(top, viewportHeight);
        SetCurrentPage(_turn.Follow(scrollOffset, ScrollOffsetOf) ?? centered);

        int renderFirst = Math.Max(0, firstVisible - 1);
        int renderLast = Math.Min(_pageCount - 1, lastVisible + 2);
        UpdatePageHosts(renderFirst, renderLast);
        double pixelsPerUnit = zoom * PixelsPerDip;
        long hiddenPixels = PdfPageRaster.HiddenPagePixels(
            Enumerable.Range(firstVisible, lastVisible - firstVisible + 1).Sum(index =>
            {
                var size = PdfPageRaster.Target(_layout.Width(index), _layout.Height(index), pixelsPerUnit);
                return (long)size.Width * size.Height;
            }),
            hiddenPages: renderLast - renderFirst - (lastVisible - firstVisible));
        foreach (int index in PrioritizePageRequests(renderFirst, renderLast, _currentPageIndex, scrollingDown))
        {
            bool isVisible = index >= firstVisible && index <= lastVisible;
            var size = PdfPageRaster.Target(
                _layout.Width(index),
                _layout.Height(index),
                pixelsPerUnit,
                isVisible ? PdfRenderBudget.MaxPixels : hiddenPixels);
            if (!_requestedPages.Contains(index) || NeedsAnotherSize(index, size.Width, isVisible))
                RequestPage(supervisor, _requestId, index, size);
            TouchPage(index);
        }

        if (!_isViewMoving && !_isResizing)
        {
            for (int index = firstVisible; index <= lastVisible; index++)
                PlaceSurface(index);
        }
        CancelFarPageRequests(renderFirst, renderLast);
        TrimSurfaceCache(renderFirst, renderLast);
        FinishStartAtTop();
        VisiblePages = (firstVisible, lastVisible);
        ViewUpdated?.Invoke();
    }

    // While the size still changes, pages show the picture they have.
    private bool NeedsAnotherSize(int pageIndex, int width, bool isVisible)
        => !_isResizing
            && _pageStates.TryGetValue(pageIndex, out PdfPageState state)
            && state == PdfPageState.Rendered
            && PdfPageRaster.NeedsRender(_requestedSizes[pageIndex].Width, width, isVisible);

    private void RequestPage(
        RasterHostSupervisor supervisor, string requestId, int pageIndex, (int Width, int Height) size)
    {
        long pageGeneration = checked(++_nextPageGeneration);
        _pageGenerations[pageIndex] = pageGeneration;
        _requestedPages.Add(pageIndex);
        _requestedSizes[pageIndex] = size;
        SetPageState(pageIndex, PdfPageState.Requested);
        _ = RenderPageAsync(supervisor, requestId, pageIndex, pageGeneration, size.Width / _layout.PageWidth(pageIndex));
    }

    // A new file starts at its first page and fits the window, whatever the previous one was left at.
    private void FinishStartAtTop()
    {
        if (!_startAtTop)
            return;
        _pagesPanel.UpdateLayout();
        if (_scrollViewer.VerticalOffset > 0 || !PageZoom.IsFit(_scrollViewer.ZoomFactor))
            _scrollViewer.ChangeView(0, 0, (float)PageZoom.Fit, disableAnimation: true);
        else
            _startAtTop = false;
    }

    // The window takes the size for a new file a moment later. Pages drawn before would be drawn twice.
    private bool IsAwaitingWindow()
    {
        if (_awaitedWidth is not { } width)
            return false;
        _scrollViewer.UpdateLayout();
        if (Math.Abs(_scrollViewer.ActualWidth - width) > WindowSizeTolerance)
            return true;
        _awaitedWidth = null;
        return false;
    }

    // Pages keep fitting the window, with the same place of the document at the top of the view.
    private void FollowViewer()
    {
        if (_scrollViewer.ActualWidth <= 0 || _scrollViewer.ActualHeight <= 0)
            return;
        double zoom = Zoom;
        double top = ScrollOffset / zoom - PagePanelTopPadding;
        int page = _layout.PageAt(top);
        // The room above the first page keeps its height.
        double above = Math.Min(0, top);
        double within = Math.Max(0, top - _layout.Top(page)) / _layout.Height(page);
        if (!_layout.Arrange(
            Math.Max(MinViewerWidth, _scrollViewer.ActualWidth - ViewerSideRoom),
            _scrollViewer.ActualHeight - ViewerBorder,
            PixelsPerDip))
        {
            return;
        }

        WaitToSharpen();
        _pagesPanel.Width = _layout.ContentWidth;
        foreach (var (pageIndex, host) in _pageHosts)
        {
            host.Width = _layout.Width(pageIndex);
            host.Height = _layout.Height(pageIndex);
            PlaceSurface(pageIndex);
        }
        SizeSpacers();
        ShowZoom();
        if (_startAtTop)
            return;
        _pagesPanel.UpdateLayout();
        double place = _turn.Page is { } target
            ? ScrollOffsetOf(target)
            : (PagePanelTopPadding + above + _layout.Top(page) + within * _layout.Height(page)) * zoom;
        _scrollViewer.ChangeView(null, place, null, disableAnimation: true);
    }

    private void FollowZoom()
    {
        if (!_isViewMoving)
            _zoomTarget = null;
        double zoom = Zoom;
        if (zoom == _zoom)
            return;
        _zoom = zoom;
        WaitToSharpen();
        ShowZoom();
    }

    // Pages are drawn again only once the reader has stopped zooming or resizing the window.
    private void WaitToSharpen()
    {
        _isResizing = true;
        _sharpenTimer.Stop();
        _sharpenTimer.Start();
    }

    private void ShowZoom()
        => _pager.UpdateZoom(PageZoom.IsFit(_zoom) || _layout.Count == 0
            ? null
            : _layout.ScaleOf(_currentPageIndex) * _zoom);

    /// <summary>Zooms around a point of the viewer, or around its middle.</summary>
    public bool ZoomBy(double factor, Windows.Foundation.Point? point = null)
        => ZoomTo(PageZoom.By(_zoomTarget ?? Zoom, factor), point);

    public bool ResetZoom() => ZoomTo(PageZoom.Fit, null);

    private bool ZoomTo(double target, Windows.Foundation.Point? point)
    {
        if (!IsVisible || _pageCount == 0)
            return false;
        _startAtTop = false;
        _turn.Clear();
        _zoomTarget = target;
        double width = _scrollViewer.ViewportWidth;
        double height = _scrollViewer.ViewportHeight;
        double zoom = _scrollViewer.ZoomFactor;
        var (x, y) = point is { } at ? (at.X, at.Y) : (width / 2, height / 2);
        _scrollViewer.ChangeView(
            PageZoom.Offset(_scrollViewer.HorizontalOffset, x, _layout.ContentWidth, width, zoom, target, isCentered: true),
            PageZoom.Offset(_scrollViewer.VerticalOffset, y, 0, height, zoom, target, isCentered: false),
            (float)target,
            disableAnimation: false);
        return true;
    }

    public bool TryHandleKey(VirtualKey key, bool controlDown, bool shiftDown)
    {
        if (!IsVisible)
            return false;
        if (controlDown)
        {
            return key switch
            {
                VirtualKey.Add or OemPlus => ZoomBy(PageZoom.Step),
                VirtualKey.Subtract or OemMinus => ZoomBy(1 / PageZoom.Step),
                VirtualKey.Number0 or VirtualKey.NumberPad0 => ResetZoom(),
                _ => false,
            };
        }
        return shiftDown && key switch
        {
            VirtualKey.Left => PanBy(-PanStep, 0),
            VirtualKey.Right => PanBy(PanStep, 0),
            VirtualKey.Up => PanBy(0, -PanStep),
            VirtualKey.Down => PanBy(0, PanStep),
            _ => false,
        };
    }

    private bool PanBy(double x, double y)
    {
        _scrollViewer.ChangeView(
            _scrollViewer.HorizontalOffset + x, _scrollViewer.VerticalOffset + y, null, disableAnimation: true);
        return true;
    }

    // A shared surface always draws at its own size, so the visual is scaled to the page.
    private void PlaceSurface(int pageIndex)
    {
        if (!_shownPages.TryGetValue(pageIndex, out ShownPage shown)
            || !_pageHosts.TryGetValue(pageIndex, out Border? host)
            || ElementCompositionPreview.GetElementChildVisual(host) is not SpriteVisual sprite)
        {
            return;
        }

        double pixelsPerDip = PixelsPerDip;
        double pixelsPerUnit = pixelsPerDip * Zoom;
        var (scale, x, y) = PdfPageRaster.Place(host.Width, host.Height, shown.Width, shown.Height, pixelsPerUnit);
        if (!_isViewMoving && !_isResizing && !_startAtTop && host.IsLoaded)
        {
            // A zoomed page starts anywhere between two pixels, which would blur its text.
            var corner = host.TransformToVisual(_scrollViewer).TransformPoint(new Windows.Foundation.Point(x, y));
            x += PdfPageRaster.SnapToPixel(corner.X, pixelsPerDip, pixelsPerUnit);
            y += PdfPageRaster.SnapToPixel(corner.Y, pixelsPerDip, pixelsPerUnit);
        }
        sprite.Scale = new Vector3((float)scale, (float)scale, 1);
        sprite.Offset = new Vector3((float)x, (float)y, 0);
    }

    public bool GoToPreviousPage()
        => ScrollToPage(_currentPageIndex - 1);

    public bool GoToNextPage()
        => ScrollToPage(_currentPageIndex + 1);

    public bool GoToPage(int pageIndex)
        => ScrollToPage(pageIndex);

    public bool GoToPage(int pageIndex, bool animate)
        => ScrollToPage(pageIndex, animate);

    public void RevealMatch(Windows.Foundation.Rect bounds)
    {
        double zoom = Zoom;
        double x = PdfSearchPosition.Offset(bounds.Left * zoom, bounds.Right * zoom,
            _scrollViewer.HorizontalOffset, _scrollViewer.ViewportWidth, _scrollViewer.ScrollableWidth, 8);
        double y = PdfSearchPosition.Offset(bounds.Top * zoom, bounds.Bottom * zoom,
            ScrollOffset, _scrollViewer.ViewportHeight, _scrollViewer.ScrollableHeight, 8);
        if (x == _scrollViewer.HorizontalOffset && y == ScrollOffset && _turn.Page is null)
            return;

        _startAtTop = false;
        _turn.Clear();
        _scrollViewer.ChangeView(x, y, null, disableAnimation: true);
    }

    public int CurrentPageIndex => _currentPageIndex;

    /// <summary>The page at a height of the panel of pages. The gap below a page belongs to it.</summary>
    public int PageAt(double y) => _layout.PageAt(y - PagePanelTopPadding);

    /// <summary>Where a page is in the panel of pages, before the reader's zoom.</summary>
    public Windows.Foundation.Rect PlaceOf(int pageIndex) => new(
        (_layout.ContentWidth - _layout.Width(pageIndex)) / 2,
        PagePanelTopPadding + _layout.Top(pageIndex),
        _layout.Width(pageIndex),
        _layout.Height(pageIndex));

    /// <summary>
    /// The page that is read, from the last title above the upper part of the view on, and how many points
    /// that part reaches below the top of the page.
    /// </summary>
    public (int Page, double Top) ReadingPlace()
    {
        double down = Math.Max(PlaceMargin + 24, _scrollViewer.ViewportHeight * ReadingShare);
        double offset = (ScrollOffset + down) / Zoom - PagePanelTopPadding;
        int page = _layout.PageAt(offset);
        return (page, (offset - _layout.Top(page)) / (_layout.ScaleOf(page) * UnitsPerPoint));
    }

    /// <summary>Scrolls to a place that is some points below the top of a page.</summary>
    /// <returns>How far the pages will be scrolled then, or null when there is no such page.</returns>
    public double? GoToPlace(int pageIndex, double top)
    {
        if (pageIndex < 0 || pageIndex >= _pageCount)
            return null;
        double within = Math.Clamp(top * UnitsPerPoint * _layout.ScaleOf(pageIndex), 0, _layout.Height(pageIndex));
        double offset = within == 0
            ? ScrollOffsetOf(pageIndex)
            : Math.Clamp(
                (PagePanelTopPadding + _layout.Top(pageIndex) + within) * Zoom - PlaceMargin,
                0,
                _scrollViewer.ScrollableHeight);
        _startAtTop = false;
        _turn.Clear();
        ScrollTo(offset);
        return offset;
    }

    // Scrolling through hundreds of pages would draw many of them before the one that is wanted.
    private void ScrollTo(double offset)
        => _scrollViewer.ChangeView(
            null, offset, null,
            disableAnimation: Math.Abs(offset - _scrollViewer.VerticalOffset) > MaxAnimatedViews * _scrollViewer.ViewportHeight);

    public void Clear()
    {
        _viewportUpdates.Reset();
        string? requestId = _requestId;
        RasterHostSupervisor? supervisor = requestId is null ? null : _supervisorProvider();
        foreach (int pageIndex in _requestedPages.ToArray())
            if (_pageGenerations.TryGetValue(pageIndex, out long pageGeneration))
                _ = supervisor?.ClosePageAsync(requestId!, pageIndex, pageGeneration);
        foreach (int pageIndex in _shownPages.Keys.ToArray())
            CloseShownPage(pageIndex);

        foreach (var host in _pageHosts.Values)
            ClearPageVisualState(host);
        _pagesPanel.Children.Clear();
        _pageHosts.Clear();
        _requestedPages.Clear();
        _pageStates.Clear();
        _pageGenerations.Clear();
        _pageLastTouched.Clear();
        _requestedSizes.Clear();
        _shownPages.Clear();
        _failedPages.Clear();
        _currentPageIndex = 0;
        _pageCount = 0;
        VisiblePages = (0, -1);
        _layout.Reset(0, 1, 1, null);
        _topSpacer = _bottomSpacer = null;
        ForgetView();
        _requestId = null;
        _renderVersion++;
        _pager.IsVisible = false;
        _pager.ShowsZoom = false;
        ShowZoom();
        UpdatePager();
        UpdateDocumentState();
    }

    private void ForgetView()
    {
        _sharpenTimer.Stop();
        _turn.Clear();
        _touchTick = 0;
        _isResizing = false;
        _isViewMoving = false;
        _startAtTop = false;
        _awaitedWidth = null;
        _zoom = PageZoom.Fit;
        _zoomTarget = null;
        _lastScrollOffset = 0;
    }

    private bool ScrollToPage(int pageIndex, bool animate = true)
    {
        if (_pageCount == 0 || pageIndex < 0 || pageIndex >= _pageCount)
            return false;

        _startAtTop = false;
        _turn.TurnTo(pageIndex);
        SetCurrentPage(pageIndex);
        if (animate)
            ScrollTo(ScrollOffsetOf(pageIndex));
        else
            _scrollViewer.ChangeView(null, ScrollOffsetOf(pageIndex), null, disableAnimation: true);
        RequestVisiblePages();
        return true;
    }

    // Brings a page to the top, as far as the document can be scrolled.
    private double ScrollOffsetOf(int pageIndex)
        => Math.Min((PagePanelTopPadding + _layout.Top(pageIndex)) * Zoom, _scrollViewer.ScrollableHeight);

    private void QueueVisiblePageRequest()
    {
        if (_requestId is not null)
            _viewportUpdates.Queue();
    }

    private void SetCurrentPage(int pageIndex)
    {
        if (_pageCount == 0)
        {
            _currentPageIndex = 0;
            UpdatePager();
            return;
        }

        pageIndex = Math.Clamp(pageIndex, 0, _pageCount - 1);
        if (_currentPageIndex == pageIndex)
        {
            UpdatePager();
            return;
        }

        _currentPageIndex = pageIndex;
        UpdatePager();
        ShowZoom();
        CurrentPageChanged?.Invoke(pageIndex);
    }

    private void UpdatePager() => _pager.Update(_currentPageIndex, _pageCount, GoToPage);

    private void TouchPage(int pageIndex)
    {
        _pageLastTouched[pageIndex] = ++_touchTick;
    }

    private void UpdatePageHosts(int renderFirst, int renderLast)
    {
        if (_pageCount == 0)
            return;

        int first = Math.Max(0, renderFirst - PageHostOverscan);
        int last = Math.Min(_pageCount - 1, renderLast + PageHostOverscan);
        if (last - first + 1 > MaxActivePageHosts)
        {
            // Around the pages in view: the current page may be one that is still being scrolled to.
            int middle = (renderFirst + renderLast) / 2;
            first = Math.Clamp(middle - MaxActivePageHosts / 2, 0, _pageCount - MaxActivePageHosts);
            last = first + MaxActivePageHosts - 1;
        }

        if (_pageHosts.Count == last - first + 1
            && _pageHosts.ContainsKey(first)
            && _pageHosts.ContainsKey(last))
        {
            return;
        }

        foreach (int pageIndex in _pageHosts.Keys.ToArray())
        {
            if (pageIndex < first || pageIndex > last)
            {
                ReleasePageSurface(pageIndex);
                _pageHosts.Remove(pageIndex);
            }
        }

        for (int pageIndex = first; pageIndex <= last; pageIndex++)
        {
            if (_pageHosts.ContainsKey(pageIndex))
                continue;

            var host = new Border
            {
                Width = _layout.Width(pageIndex),
                Height = _layout.Height(pageIndex),
                Margin = new Thickness(0, 0, 0, pageIndex < _pageCount - 1 ? PageSpacing : 0),
                Background = PageBackground,
            };
            AutomationProperties.SetName(
                host,
                UiStrings.Format(UiStrings.PdfPageAccessibleNameFormat, pageIndex + 1, _pageCount));
            AutomationProperties.SetPositionInSet(host, pageIndex + 1);
            AutomationProperties.SetSizeOfSet(host, _pageCount);
            _pageHosts[pageIndex] = host;
        }

        _firstHostedPage = first;
        _lastHostedPage = last;
        _topSpacer ??= new Border();
        _bottomSpacer ??= new Border();
        SizeSpacers();
        _pagesPanel.Children.Clear();
        _pagesPanel.Children.Add(_topSpacer);
        for (int pageIndex = first; pageIndex <= last; pageIndex++)
            _pagesPanel.Children.Add(_pageHosts[pageIndex]);
        _pagesPanel.Children.Add(_bottomSpacer);
    }

    // Stand in for the pages that do not exist as controls.
    private void SizeSpacers()
    {
        if (_topSpacer is null || _bottomSpacer is null)
            return;
        double hostedEnd = _layout.Top(_lastHostedPage) + _layout.Height(_lastHostedPage)
            + (_lastHostedPage < _pageCount - 1 ? PageSpacing : 0);
        _topSpacer.Height = _layout.Top(_firstHostedPage);
        _bottomSpacer.Height = Math.Max(0, _layout.TotalHeight - hostedEnd);
    }

    private void TrimSurfaceCache(int protectedFirst, int protectedLast)
    {
        if (_requestId is null)
            return;

        int protectedCount = Math.Max(0, protectedLast - protectedFirst + 1);
        int maxSurfaces = protectedCount + OffscreenSurfaceCachePages;
        while (_requestedPages.Count > maxSurfaces
            || _requestedPages.Sum(index => (long)_requestedSizes[index].Width * _requestedSizes[index].Height)
                > PdfPageRaster.MaxHeldPixels)
        {
            int oldestIndex = -1;
            long oldestTick = long.MaxValue;
            foreach (int index in _requestedPages)
            {
                if (index >= protectedFirst && index <= protectedLast)
                    continue;

                long tick = _pageLastTouched.TryGetValue(index, out long value) ? value : 0;
                if (tick < oldestTick)
                {
                    oldestTick = tick;
                    oldestIndex = index;
                }
            }

            if (oldestIndex < 0)
                break;

            ReleasePageSurface(oldestIndex);
        }
    }

    private void CancelFarPageRequests(int protectedFirst, int protectedLast)
    {
        foreach (int index in _requestedPages.ToArray())
        {
            if (index >= protectedFirst && index <= protectedLast)
                continue;

            if (_pageStates.TryGetValue(index, out PdfPageState state)
                && state is PdfPageState.Requested or PdfPageState.Rendering)
            {
                ReleasePageSurface(index);
            }
        }
    }

    private void ReleasePageSurface(int pageIndex)
    {
        _requestedPages.Remove(pageIndex);
        _pageLastTouched.Remove(pageIndex);
        if (_pageHosts.TryGetValue(pageIndex, out var host))
            ClearPageVisualState(host);

        if (_requestId is not null && _pageGenerations.TryGetValue(pageIndex, out long pageGeneration))
            _ = _supervisorProvider()?.ClosePageAsync(_requestId, pageIndex, pageGeneration);
        CloseShownPage(pageIndex);
        SetPageState(pageIndex, PdfPageState.Released);
    }

    // The page was drawn again or given up, so the host can free the picture it showed until now.
    private void CloseShownPage(int pageIndex)
    {
        if (_shownPages.Remove(pageIndex, out ShownPage shown)
            && _requestId is not null
            && _pageGenerations.TryGetValue(pageIndex, out long pageGeneration)
            && pageGeneration != shown.Generation)
        {
            _ = _supervisorProvider()?.ClosePageAsync(_requestId, pageIndex, shown.Generation);
        }
    }

    private async Task RenderPageAsync(
        RasterHostSupervisor supervisor,
        string requestId,
        int pageIndex,
        long pageGeneration,
        double scale)
    {
        if (!string.Equals(_requestId, requestId, StringComparison.Ordinal)
            || !_pageGenerations.TryGetValue(pageIndex, out long currentGeneration)
            || currentGeneration != pageGeneration)
            return;

        SetPageState(pageIndex, PdfPageState.Rendering);
        try
        {
            await supervisor.RenderPageAsync(requestId, pageIndex, pageGeneration, scale);
        }
        catch
        {
            if (string.Equals(_requestId, requestId, StringComparison.Ordinal)
                && _pageGenerations.TryGetValue(pageIndex, out currentGeneration)
                && currentGeneration == pageGeneration
                && _pageStates.TryGetValue(pageIndex, out PdfPageState state)
                && state == PdfPageState.Rendering)
            {
                SetPageState(pageIndex, PdfPageState.Requested);
            }
        }
    }

    private void SetPageState(int pageIndex, PdfPageState state)
    {
        _pageStates[pageIndex] = state;
    }

    private void MarkPageFailed(Border host, int pageIndex, bool timedOut)
    {
        SetPageState(pageIndex, PdfPageState.Failed);
        _failedPages.Add(pageIndex);
        ShowPageFailure(host, pageIndex, timedOut);
        UpdateDocumentState();
    }

    private void UpdateDocumentState()
    {
        PdfDocumentNotice state = _requestId is null
            ? new(PdfDocumentNoticeKind.None, 0, 0)
            : PdfDocumentStatePolicy.Evaluate(_pageCount, _failedPages.Count);
        string message = state.Kind switch
        {
            PdfDocumentNoticeKind.Empty => UiStrings.PdfDocumentEmptyStatus,
            PdfDocumentNoticeKind.Partial => UiStrings.Format(
                UiStrings.PdfDocumentPartialStatusFormat,
                state.FailedPages,
                state.PageCount),
            PdfDocumentNoticeKind.Failed => UiStrings.PdfDocumentFailedStatus,
            _ => "",
        };
        _documentStateText.Text = message;
        AutomationProperties.SetName(_documentStateText, message);
        AutomationProperties.SetHelpText(_documentStatePanel, message);
        _documentStatePanel.VerticalAlignment = state.Kind == PdfDocumentNoticeKind.Empty
            ? VerticalAlignment.Center
            : VerticalAlignment.Top;
        _documentStatePanel.Margin = state.Kind == PdfDocumentNoticeKind.Empty
            ? new Thickness(24)
            : new Thickness(24, 72, 24, 0);
        _documentStatePanel.Visibility = string.IsNullOrEmpty(message)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private static void ShowPageFailure(Border host, int pageIndex, bool timedOut)
    {
        ClearPageVisualState(host);
        string message = timedOut
            ? UiStrings.Format(UiStrings.PdfPageTimedOutStatusFormat, pageIndex + 1)
            : UiStrings.Format(UiStrings.PdfPageFailedStatusFormat, pageIndex + 1);
        var label = new TextBlock
        {
            Text = message,
            Margin = new Thickness(32),
            MaxWidth = 420,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Foreground = PageFailureForeground,
        };
        AutomationProperties.SetName(label, message);
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
        AutomationProperties.SetHelpText(host, message);
        host.Child = label;
    }

    private static void ClearPageVisualState(Border host)
    {
        DisposePageVisual(host);
        host.Child = null;
        AutomationProperties.SetHelpText(host, "");
    }

    private static void DisposePageVisual(Border host)
    {
        var oldChild = ElementCompositionPreview.GetElementChildVisual(host);
        ElementCompositionPreview.SetElementChildVisual(host, null);
        if (oldChild is not SpriteVisual oldSprite)
            return;

        try { (oldSprite.Brush as IDisposable)?.Dispose(); } catch { }
        try { oldSprite.Dispose(); } catch { }
    }

    private static IEnumerable<int> PrioritizePageRequests(int first, int last, int current, bool scrollingDown)
    {
        return Enumerable.Range(first, last - first + 1)
            .OrderBy(index => Math.Abs(index - current))
            .ThenBy(index => scrollingDown ? index < current : index > current)
            .ThenBy(index => scrollingDown ? index : -index);
    }
}
