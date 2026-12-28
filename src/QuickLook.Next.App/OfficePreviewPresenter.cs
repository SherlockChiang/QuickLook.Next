using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// Office preview is intentionally an approximate native layout renderer. It draws the structured
// Office model from Rust into WinUI controls; it is not expected to match the Office rendering engine.
internal sealed class OfficePreviewPresenter : IPagedPreview
{
    private const int MaxCellsPerPage = 2048;
    private const int MaxLayoutItemsPerPage = 2048;
    private const int MaxPresentedPages = NativeAbi.MaxOfficePages;
    private const int MaxActivePageHosts = 64;
    private const double PageSpacing = 18;
    // What surrounds a page inside the preview: margins, padding, borders and its caption.
    private const double HorizontalChrome = 72;
    private const double VerticalChrome = 58;
    // The room above the pages: free, under the coverage note, or under the page bar.
    private const double PlainTop = 20;
    private const double TopBelowCoverage = 58;
    private const double TopBelowPager = 70;
    private const double PageCaptionHeight = 24;
    private const double CoverageLeft = 26;
    private const double CoverageGap = 4;
    private const double PageOutline = 1;
    private const double WorkbookRowHeaderWidth = 42;
    private const double WorkbookColumnHeaderHeight = 24;
    private static readonly SolidColorBrush OfficeWhiteBrush = new(Colors.White);
    private static readonly SolidColorBrush OfficeBlackBrush = new(Colors.Black);
    private static readonly SolidColorBrush UiGrayBrush = new(Colors.Gray);
    private static readonly SolidColorBrush OfficeBorderBrush = new(ColorHelper.FromArgb(255, 210, 210, 210));
    private static readonly SolidColorBrush OfficeCellBorderBrush = new(ColorHelper.FromArgb(255, 225, 225, 225));
    private static readonly SolidColorBrush OfficeHeaderBrush = new(ColorHelper.FromArgb(255, 246, 247, 249));
    private static readonly SolidColorBrush OfficeHeaderTextBrush = new(ColorHelper.FromArgb(255, 86, 92, 104));
    private static readonly SolidColorBrush OfficeFreezeBrush = new(ColorHelper.FromArgb(255, 0, 120, 212));

    private readonly ScrollViewer _scrollViewer;
    private readonly StackPanel _pagesPanel;
    private readonly Border _coveragePanel;
    private readonly TextBlock _coverageText;
    private readonly Func<(bool Enabled, Windows.UI.Color Background, Windows.UI.Color Foreground)> _getHighContrast;
    private readonly PreviewPagerBar _pager;
    private readonly OfficeImageLoader _images;
    private readonly OfficePageSource _pages;
    private readonly PageStack _stack = new(PageSpacing);
    // Only pages near the viewport have a host. The spacers stand for all the others.
    private readonly SortedDictionary<int, PageSlot> _pageSlots = [];
    private readonly Border _topSpacer = new();
    private readonly Border _bottomSpacer = new();
    // Pages keep the height that their drawn text needed while they are not built.
    private readonly Dictionary<int, double> _drawnHeights = [];
    private readonly PageTurnTarget _turn = new();
    private OfficeLayout? _layout;
    private OfficeCoverage _coverage;
    private (double Width, double Height) _available;
    private double _documentScale = 1;
    private int _currentPage;
    private bool _pagesChanged;
    private bool _virtualUpdateQueued;
    private bool _startAtTop;

    public OfficePreviewPresenter(
        ScrollViewer scrollViewer,
        StackPanel pagesPanel,
        Border coveragePanel,
        TextBlock coverageText,
        PreviewPagerBar pager,
        Func<(bool Enabled, Windows.UI.Color Background, Windows.UI.Color Foreground)> getHighContrast,
        Func<string, string, int, int, CancellationToken, Task<NativeRasterImage?>>? loadOfficeImage = null,
        Func<string, int, int, CancellationToken, Task<OfficeLayout?>>? loadOfficePages = null)
    {
        _scrollViewer = scrollViewer;
        _pagesPanel = pagesPanel;
        _coveragePanel = coveragePanel;
        _coverageText = coverageText;
        _pager = pager;
        _getHighContrast = getHighContrast;
        _images = new OfficeImageLoader(pagesPanel.DispatcherQueue, loadOfficeImage);
        _pages = new OfficePageSource(loadOfficePages, OnPagesChanged);
        _pagesPanel.Spacing = 0;
        _scrollViewer.ViewChanging += (_, args)
            => _turn.OnViewChanging(args.FinalView.VerticalOffset, _scrollViewer.ScrollableHeight);
        _scrollViewer.ViewChanged += (_, args) => OnViewChanged(args.IsIntermediate);
        _scrollViewer.SizeChanged += (_, _) => QueueVirtualPageUpdate();
    }

    public event Action<string, int>? PageCountResolved
    {
        add => _pages.PageCountResolved += value;
        remove => _pages.PageCountResolved -= value;
    }

    public bool CanTurnPages
        => _scrollViewer.Visibility == Visibility.Visible && _layout is { } layout && HasPageBar(layout);

    public bool GoToPreviousPage() => GoToPage(_currentPage - 1);

    public bool GoToNextPage() => GoToPage(_currentPage + 1);

    public PreviewRenderResult Render(PreviewReady ready, (double Width, double Height) maxContent)
    {
        OfficeLayout layout = ready.OfficeLayout!;
        _images.Start(ready.RequestId);
        _pages.Start(ready.RequestId, layout);
        _layout = layout;
        ResetPages();
        // The viewer still reports the previous file's offset until its next layout.
        _startAtTop = true;
        _scrollViewer.ChangeView(0, 0, null, true);

        UpdatePageCount(layout);
        double verticalChrome = VerticalChrome + _scrollViewer.Padding.Top;
        var firstSize = _pages.SizeOf(0);
        // The window opens with documents at their real size; making it wider makes them larger.
        double availableWidth = Math.Max(360, maxContent.Width - HorizontalChrome);
        SetAvailable(
            IsDocument(layout) ? Math.Min(availableWidth, firstSize.Width) : availableWidth,
            Math.Max(200, maxContent.Height - verticalChrome));
        MeasurePages(layout);
        HostPages(layout, 0, Math.Min(1, _pages.PageCount - 1));
        foreach (PageSlot slot in _pageSlots.Values)
            Materialize(slot);
        QueueVirtualPageUpdate();

        double scale = LayoutScale(layout, firstSize.Width, firstSize.Height);
        bool isWorkbook = IsWorkbook(layout);
        double headerWidth = isWorkbook ? WorkbookRowHeaderWidth : 0;
        double headerHeight = isWorkbook ? WorkbookColumnHeaderHeight : 0;
        double contentWidth = Math.Min(maxContent.Width, firstSize.Width * scale + headerWidth + HorizontalChrome);
        double contentHeight = Math.Min(maxContent.Height, firstSize.Height * scale + headerHeight + verticalChrome);
        return new PreviewRenderResult(UiStrings.BuildPreviewStatus(ready.Kind, ready.Title), contentWidth, contentHeight);
    }

    public void RefreshPalette()
    {
        foreach (PageSlot slot in _pageSlots.Values)
        {
            Unload(slot);
            Materialize(slot);
        }
    }

    public void Clear()
    {
        _images.Cancel();
        _pages.Clear();
        if (_layout is not null)
            _pager.IsVisible = false;
        _layout = null;
        _available = default;
        _virtualUpdateQueued = false;
        _startAtTop = false;
        ResetPages();
        HideCoverage();
    }

    private void ResetPages()
    {
        _currentPage = 0;
        _turn.Clear();
        _pagesChanged = false;
        _drawnHeights.Clear();
        _pageSlots.Clear();
        _topSpacer.Height = 0;
        _bottomSpacer.Height = 0;
        _pagesPanel.Children.Clear();
        _pagesPanel.Children.Add(_topSpacer);
        _pagesPanel.Children.Add(_bottomSpacer);
    }

    // The page bar and the coverage note follow the page count, which is an estimate at first for
    // long documents.
    private void UpdatePageCount(OfficeLayout layout)
    {
        _coverage = OfficeCoveragePolicy.Evaluate(
            _pages.PageCount,
            _pages.PageCount,
            _pages.TotalPageCount,
            layout.PageLimit,
            MaxPresentedPages);
        _pager.IsVisible = HasPageBar(layout);
        SetCurrentPage(Math.Clamp(_currentPage, 0, Math.Max(0, _pages.PageCount - 1)));
        bool showsCoverage = IsWorkbook(layout) || (_coverage.IsPartial && !_pages.TotalIsEstimate);
        if (showsCoverage)
            ShowCoverage(layout.LayoutKind, _coverage);
        else
            HideCoverage();
        Thickness padding = _scrollViewer.Padding;
        padding.Top = _pager.IsVisible ? TopBelowPager : showsCoverage ? TopBelowCoverage : PlainTop;
        _scrollViewer.Padding = padding;
        foreach (PageSlot slot in _pageSlots.Values)
            NamePage(layout, slot);
    }

    private bool HasPageBar(OfficeLayout layout) => !IsWorkbook(layout) && _pages.PageCount > 1;

    private void SetCurrentPage(int index)
    {
        _currentPage = index;
        if (_pager.IsVisible)
            _pager.Update(index, _pages.PageCount, GoToPage, _pages.TotalIsEstimate);
    }

    private void ShowCoverage(string layoutKind, OfficeCoverage coverage)
    {
        string format = layoutKind.ToLowerInvariant() switch
        {
            "presentation" => UiStrings.OfficeSlideCoverageFormat,
            "workbook" => UiStrings.OfficeSheetCoverageFormat,
            _ => UiStrings.OfficePageCoverageFormat,
        };
        string message = UiStrings.Format(
            format,
            coverage.RepresentedPages,
            coverage.TotalPages,
            coverage.PageLimit);
        _coverageText.Text = message;
        AutomationProperties.SetName(_coverageText, message);
        AutomationProperties.SetHelpText(_coveragePanel, message);
        _coveragePanel.Margin = new Thickness(_pager.IsVisible ? _pager.Right + CoverageGap : CoverageLeft, 12, 26, 0);
        _coveragePanel.Visibility = Visibility.Visible;
    }

    private void HideCoverage()
    {
        _coverageText.Text = "";
        AutomationProperties.SetName(_coverageText, "");
        AutomationProperties.SetHelpText(_coveragePanel, "");
        _coveragePanel.Visibility = Visibility.Collapsed;
    }

    private static bool IsWorkbook(OfficeLayout layout)
        => layout.LayoutKind.Equals("workbook", StringComparison.OrdinalIgnoreCase);

    private static bool IsPresentation(OfficeLayout layout)
        => layout.LayoutKind.Equals("presentation", StringComparison.OrdinalIgnoreCase);

    private static bool IsDocument(OfficeLayout layout) => !IsWorkbook(layout) && !IsPresentation(layout);

    private void MeasurePages(OfficeLayout layout)
        => _stack.Reset(_pages.PageCount, index => HostHeight(layout, index));

    private double HostHeight(OfficeLayout layout, int index)
        => PageHeight(index) * ScaleOf(layout, index)
            + (IsWorkbook(layout) ? WorkbookColumnHeaderHeight : 0)
            + PageCaptionHeight;

    private double PageHeight(int index)
        => _drawnHeights.TryGetValue(index, out double drawn) ? drawn : _pages.SizeOf(index).Height;

    private double ScaleOf(OfficeLayout layout, int index)
    {
        var size = _pages.SizeOf(index);
        return LayoutScale(layout, size.Width, size.Height);
    }

    // Makes exactly these pages exist as controls.
    private void HostPages(OfficeLayout layout, int first, int last)
    {
        foreach (PageSlot slot in _pageSlots.Values.Where(slot => slot.Index < first || slot.Index > last).ToArray())
        {
            Unload(slot);
            _pagesPanel.Children.Remove(slot.Host);
            _pageSlots.Remove(slot.Index);
        }
        for (int index = first; index <= last; index++)
        {
            if (_pageSlots.ContainsKey(index))
                continue;
            PageSlot slot = CreatePageHost(layout, index);
            _pageSlots.Add(index, slot);
            _pagesPanel.Children.Insert(1 + index - first, slot.Host);
            if (_pages.PageOrNull(index) is null)
                ShowMissingPage(slot);
        }
        SizeSpacers();
    }

    private void SizeSpacers()
    {
        if (_pageSlots.Count == 0)
        {
            _topSpacer.Height = 0;
            _bottomSpacer.Height = _stack.TotalHeight;
            return;
        }
        int last = _pageSlots.Keys.Last();
        double hostedEnd = _stack.Top(last) + _stack.Height(last) + (last < _stack.Count - 1 ? PageSpacing : 0);
        _topSpacer.Height = _stack.Top(_pageSlots.Keys.First());
        _bottomSpacer.Height = Math.Max(0, _stack.TotalHeight - hostedEnd);
    }

    private PageSlot CreatePageHost(OfficeLayout layout, int index)
    {
        var slot = new PageSlot(index, new Border { HorizontalAlignment = HorizontalAlignment.Center });
        NamePage(layout, slot);
        ResizeHost(layout, slot);
        return slot;
    }

    private static string PageTitle(OfficePage page) => page.Simplified
        ? UiStrings.Format(UiStrings.OfficeSimplifiedPageFormat, page.Title)
        : page.Title;

    private void NamePage(OfficeLayout layout, PageSlot slot)
    {
        string format = layout.LayoutKind.ToLowerInvariant() switch
        {
            "presentation" => UiStrings.OfficeSlideAccessibleNameFormat,
            "workbook" => UiStrings.OfficeSheetAccessibleNameFormat,
            _ => UiStrings.OfficePageAccessibleNameFormat,
        };
        int number = slot.Index + 1;
        if (_pages.TotalIsEstimate)
        {
            AutomationProperties.SetName(slot.Host, UiStrings.Format(
                UiStrings.OfficePagePendingNameFormat, number, _pages.PageOrNull(slot.Index) is { } pending ? PageTitle(pending.Page) : ""));
            AutomationProperties.SetPositionInSet(slot.Host, number);
            AutomationProperties.SetSizeOfSet(slot.Host, -1);
            return;
        }
        AutomationProperties.SetName(slot.Host, _pages.PageOrNull(slot.Index) is { } loaded
            ? UiStrings.Format(format, number, _coverage.TotalPages, PageTitle(loaded.Page))
            : UiStrings.Format(UiStrings.PdfPageAccessibleNameFormat, number, _coverage.TotalPages));
        AutomationProperties.SetPositionInSet(slot.Host, number);
        AutomationProperties.SetSizeOfSet(slot.Host, _coverage.TotalPages);
    }

    private void ResizeHost(OfficeLayout layout, PageSlot slot)
    {
        double scale = ScaleOf(layout, slot.Index);
        double width = _pages.SizeOf(slot.Index).Width * scale;
        double height = PageHeight(slot.Index) * scale;
        bool rescaled = slot.Scale > 0 && Math.Abs(slot.Scale - scale) >= 0.001;
        slot.Scale = scale;
        slot.Host.Width = width + (IsWorkbook(layout) ? WorkbookRowHeaderWidth : 0) + 2 * PageOutline;
        slot.Host.Height = HostHeight(layout, slot.Index);
        slot.Host.Margin = new Thickness(0, 0, 0, slot.Index < _pages.PageCount - 1 ? PageSpacing : 0);
        if (slot is { Frame: { } frame, Sheet: { } sheet })
        {
            frame.Width = width;
            frame.Height = height;
            sheet.Width = width + 2 * PageOutline;
            sheet.Height = height + 2 * PageOutline;
            frame.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, width, height) };
            if (slot.Content is { } content)
                content.RenderTransform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
            if (rescaled)
                ShowPictures(slot);
        }
        else if (rescaled)
        {
            // Workbook pages are drawn at their final size.
            Unload(slot);
        }
    }

    // Follows the size of the preview area, keeping the same place in the document in view.
    private void UpdateAvailable(OfficeLayout layout)
    {
        if (_stack.Count == 0 || _scrollViewer.ActualWidth <= 0 || _scrollViewer.ActualHeight <= 0)
            return;
        double width = Math.Max(200, _scrollViewer.ActualWidth - HorizontalChrome + 2 * PreviewWindowBounds.ContentMargin);
        double height = Math.Max(
            160,
            _scrollViewer.ActualHeight - VerticalChrome - _scrollViewer.Padding.Top + PreviewWindowBounds.ContentMargin);
        if (Math.Abs(width - _available.Width) < 1 && Math.Abs(height - _available.Height) < 1)
            return;

        int page = _stack.PageAt(_scrollViewer.VerticalOffset);
        double before = ScaleOf(layout, page);
        SetAvailable(width, height);
        ArrangePages(layout, ScaleOf(layout, page) / before);
    }

    // Gives every page its place again after sizes changed, while the text in view stays there.
    private void ArrangePages(OfficeLayout layout, double zoom = 1, bool duringLayout = false)
    {
        double offset = _scrollViewer.VerticalOffset;
        int page = _stack.PageAt(offset);
        double within = _stack.Count == 0 ? 0 : (offset - _stack.Top(page)) * zoom;
        MeasurePages(layout);
        foreach (PageSlot slot in _pageSlots.Values.Where(slot => slot.Index >= _stack.Count).ToArray())
        {
            _pagesPanel.Children.Remove(slot.Host);
            _pageSlots.Remove(slot.Index);
        }
        foreach (PageSlot slot in _pageSlots.Values)
            ResizeHost(layout, slot);
        SizeSpacers();
        if (_startAtTop || _stack.Count == 0)
            return;

        if (_turn.Page >= _stack.Count)
            _turn.Clear();
        double place = _turn.Page is { } target
            ? _stack.OffsetOf(target, _scrollViewer.ViewportHeight)
            : Math.Max(0, _stack.Top(Math.Min(page, _stack.Count - 1)) + within);
        if (Math.Abs(place - offset) < 0.5)
            return;
        if (!duringLayout)
            _pagesPanel.UpdateLayout();
        _turn.AimAt(place);
        _scrollViewer.ChangeView(null, place, null, disableAnimation: !_turn.IsTurning);
    }

    // A new file starts at its first page, wherever the previous one was scrolled to.
    private void FinishStartAtTop()
    {
        if (!_startAtTop)
            return;
        _pagesPanel.UpdateLayout();
        if (_scrollViewer.VerticalOffset > 0)
            _scrollViewer.ChangeView(0, 0, null, true);
        else
            _startAtTop = false;
    }

    private void SetAvailable(double width, double height)
    {
        _available = (width, height);
        _documentScale = Math.Clamp(width / _pages.SizeOf(0).Width, 0.35, 1.5);
    }

    private bool GoToPage(int index)
    {
        if (!CanTurnPages || index < 0 || index >= _stack.Count)
            return false;
        _startAtTop = false;
        _turn.TurnTo(index);
        SetCurrentPage(index);
        double place = _stack.OffsetOf(index, _scrollViewer.ViewportHeight);
        _turn.AimAt(place);
        _scrollViewer.ChangeView(null, place, null, disableAnimation: false);
        QueueVirtualPageUpdate();
        return true;
    }

    private void OnViewChanged(bool isIntermediate)
    {
        _turn.OnViewChanged(isIntermediate);
        QueueVirtualPageUpdate();
    }

    private void OnPagesChanged()
    {
        _pagesChanged = true;
        QueueVirtualPageUpdate();
    }

    private void QueueVirtualPageUpdate()
    {
        if (_virtualUpdateQueued || _layout is null)
            return;
        _virtualUpdateQueued = true;
        if (!_pagesPanel.DispatcherQueue.TryEnqueue(() =>
        {
            _virtualUpdateQueued = false;
            if (_layout is not { } layout)
                return;
            UpdateAvailable(layout);
            if (_pagesChanged)
            {
                _pagesChanged = false;
                UpdatePageCount(layout);
                ArrangePages(layout);
            }
            FinishStartAtTop();
            UpdateVirtualPages(layout);
        }))
        {
            _virtualUpdateQueued = false;
        }
    }

    private void UpdateVirtualPages(OfficeLayout layout)
    {
        double viewport = _scrollViewer.ViewportHeight;
        if (_stack.Count == 0 || !double.IsFinite(viewport) || viewport <= 0)
            return;

        double offset = _startAtTop ? 0 : _scrollViewer.VerticalOffset;
        FollowCurrentPage(offset, viewport);
        int firstVisible = _stack.PageAt(offset);
        int lastVisible = _stack.PageAt(offset + viewport);
        _pages.Want(firstVisible, lastVisible);

        double margin = viewport;
        int first = Math.Max(_stack.PageAt(offset - margin), lastVisible - MaxActivePageHosts / 2);
        int last = Math.Min(_stack.PageAt(offset + viewport + margin), first + MaxActivePageHosts - 1);
        HostPages(layout, first, last);

        PageSlot? pageToMaterialize = null;
        bool morePagesPending = false;
        foreach (PageSlot slot in _pageSlots.Values
                     .Where(NeedsContent)
                     .OrderBy(slot => Math.Max(firstVisible - slot.Index, slot.Index - lastVisible)))
        {
            if (pageToMaterialize is null)
                pageToMaterialize = slot;
            else
                morePagesPending = true;
        }
        _images.Retain(_pageSlots.Values.SelectMany(static slot => slot.Pictures));
        if (pageToMaterialize is not null)
            Materialize(pageToMaterialize);
        if (morePagesPending)
            QueueVirtualPageUpdate();
    }

    private void FollowCurrentPage(double offset, double viewport)
    {
        int current = _turn.Follow(offset, page => _stack.OffsetOf(page, viewport)) ?? _stack.CurrentPage(offset, viewport);
        if (current != _currentPage)
            SetCurrentPage(current);
    }

    // A page that has not arrived shows an empty sheet, or why it cannot be shown.
    private bool NeedsContent(PageSlot slot)
        => slot.Host.Child is null
            || (slot.IsMissing
                && (_pages.PageOrNull(slot.Index) is not null || slot.ShowsFailure != _pages.HasFailed(slot.Index)));

    private void Materialize(PageSlot slot)
    {
        if (!NeedsContent(slot) || _layout is not { } layout)
            return;
        if (_pages.PageOrNull(slot.Index) is not { } loaded)
        {
            ShowMissingPage(slot);
            return;
        }
        Unload(slot);
        NamePage(layout, slot);
        if (IsWorkbook(layout))
        {
            slot.Host.Child = CreateWorkbookView(slot, loaded.Page);
        }
        else
        {
            var size = _pages.SizeOf(slot.Index);
            var renderer = new OfficePageRenderer(_getHighContrast());
            FrameworkElement content = renderer.CreatePage(loaded.Layout, loaded.Page, size.Width, size.Height);
            slot.Pictures = renderer.Pictures;
            slot.Content = content;
            slot.Frame = new Canvas { Children = { content } };
            slot.Sheet = CreateSheet(slot.Frame, null);
            content.SizeChanged += (_, args) => FollowContentHeight(slot, content, args.NewSize.Height);
            ResizeHost(layout, slot);
            slot.Host.Child = CreatePageView(PageTitle(loaded.Page), slot.Sheet);
        }
        ShowPictures(slot);
    }

    private void ShowMissingPage(PageSlot slot)
    {
        if (_layout is not { } layout)
            return;
        Unload(slot);
        slot.IsMissing = true;
        slot.ShowsFailure = _pages.HasFailed(slot.Index);
        slot.Frame = new Canvas();
        slot.Sheet = CreateSheet(slot.Frame, BackgroundBrush(OfficeWhiteBrush));
        ResizeHost(layout, slot);
        if (slot.ShowsFailure)
        {
            string message = UiStrings.Format(UiStrings.OfficePageFailedStatusFormat, slot.Index + 1);
            var label = new TextBlock
            {
                Text = message,
                Width = slot.Frame.Width,
                Padding = new Thickness(32),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
                Foreground = ForegroundBrush(OfficeBlackBrush),
            };
            AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
            slot.Frame.Children.Add(label);
        }
        slot.Host.Child = CreatePageView("", slot.Sheet);
    }

    private static void Unload(PageSlot slot)
    {
        slot.Host.Child = null;
        slot.IsMissing = false;
        slot.ShowsFailure = false;
        slot.Content = null;
        slot.Frame = null;
        slot.Sheet = null;
        slot.Pictures = [];
    }

    private void ShowPictures(PageSlot slot)
    {
        double pixels = slot.Scale * (_scrollViewer.XamlRoot?.RasterizationScale ?? 1);
        foreach (OfficePicture picture in slot.Pictures)
            _images.Show(picture, pixels);
    }

    // Line breaks here can differ from the parser's estimate, so a page grows with its text.
    private void FollowContentHeight(PageSlot slot, FrameworkElement content, double height)
    {
        if (_layout is not { } layout
            || !ReferenceEquals(slot.Content, content)
            || height <= 0
            || Math.Abs(height - PageHeight(slot.Index)) < 0.5)
        {
            return;
        }
        _drawnHeights[slot.Index] = height;
        ArrangePages(layout, duringLayout: true);
        QueueVirtualPageUpdate();
    }

    private StackPanel CreatePageView(string title, Border sheet)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            Foreground = ForegroundBrush(UiGrayBrush),
            Margin = new Thickness(2, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        stack.Children.Add(sheet);
        return stack;
    }

    // The outline lies around the page instead of on it.
    private Border CreateSheet(Canvas canvas, Brush? background) => new()
    {
        Width = canvas.Width + 2 * PageOutline,
        Height = canvas.Height + 2 * PageOutline,
        Background = background,
        BorderBrush = ForegroundBrush(OfficeBorderBrush),
        BorderThickness = new Thickness(PageOutline),
        Child = canvas,
    };

    private FrameworkElement CreateWorkbookView(PageSlot slot, OfficePage page)
    {
        double scale = slot.Scale;
        double rowHeaderWidth = WorkbookRowHeaderWidth;
        double columnHeaderHeight = WorkbookColumnHeaderHeight;
        double contentWidth = _pages.SizeOf(slot.Index).Width * scale;
        double contentHeight = _pages.SizeOf(slot.Index).Height * scale;
        double viewWidth = contentWidth + rowHeaderWidth;
        double viewHeight = contentHeight + columnHeaderHeight;

        SolidColorBrush pageBrush = DocumentBrush(page.BackgroundColor) ?? BackgroundBrush(OfficeWhiteBrush);
        var canvas = new Canvas
        {
            Width = viewWidth,
            Height = viewHeight,
            Background = pageBrush,
        };

        OfficeCell[] visibleCells = page.Cells.Take(MaxCellsPerPage).ToArray();
        AddWorkbookHeaders(canvas, page, visibleCells, scale, rowHeaderWidth, columnHeaderHeight, contentWidth, contentHeight);
        foreach (OfficeCell cell in visibleCells)
            AddCell(canvas, cell, scale, rowHeaderWidth, columnHeaderHeight);
        AddFreezePaneIndicators(canvas, page, visibleCells, scale, rowHeaderWidth, columnHeaderHeight, contentWidth, contentHeight);

        if (page.Items.Length > 0)
        {
            var renderer = new OfficePageRenderer(_getHighContrast());
            Canvas drawings = renderer.CreateItems(page.Items.Take(MaxLayoutItemsPerPage).Select(WithDefaultOutline));
            drawings.RenderTransform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
            Canvas.SetLeft(drawings, rowHeaderWidth);
            Canvas.SetTop(drawings, columnHeaderHeight);
            canvas.Children.Add(drawings);
            slot.Pictures = renderer.Pictures;
        }
        return CreatePageView(page.Title, CreateSheet(canvas, pageBrush));
    }

    // Worksheet shapes arrive without the colours their style gives them.
    private static OfficeLayoutItem WithDefaultOutline(OfficeLayoutItem item)
        => item is { Text: null, Blocks: null, FillColor: null, StrokeColor: null }
           && item.Kind.Equals("shape", StringComparison.OrdinalIgnoreCase)
            ? item with { FillColor = "#1C000000", StrokeColor = "#D2D2D2" }
            : item;

    private double LayoutScale(OfficeLayout layout, double pageWidth, double pageHeight)
    {
        double fit = _available.Width / pageWidth;
        if (IsWorkbook(layout))
            return Math.Clamp(fit, 0.35, 1.0);
        if (IsPresentation(layout))
            return Math.Clamp(Math.Min(fit, _available.Height / pageHeight), 0.1, 3.0);
        return Math.Clamp(Math.Min(fit, _documentScale), 0.1, 1.5);
    }

    private void AddWorkbookHeaders(
        Canvas canvas,
        OfficePage page,
        IReadOnlyList<OfficeCell> cells,
        double scale,
        double rowHeaderWidth,
        double columnHeaderHeight,
        double contentWidth,
        double contentHeight)
    {
        canvas.Children.Add(new Border
        {
            Width = rowHeaderWidth,
            Height = columnHeaderHeight,
            Background = BackgroundBrush(OfficeHeaderBrush),
            BorderBrush = ForegroundBrush(OfficeCellBorderBrush),
            BorderThickness = new Thickness(0, 0, 1, 1),
        });

        var columnHeaders = cells
            .OrderBy(cell => cell.Column)
            .GroupBy(cell => cell.Column)
            .Select(group => group.First())
            .Take(32);
        foreach (OfficeCell cell in columnHeaders)
        {
            string column = ColumnName(cell.Column);
            var header = CreateHeaderCell(column, UiStrings.Format(UiStrings.OfficeColumnHeaderAccessibleNameFormat, column), cell.Width * scale, columnHeaderHeight);
            Canvas.SetLeft(header, rowHeaderWidth + cell.X * scale);
            Canvas.SetTop(header, 0);
            canvas.Children.Add(header);
        }

        var rowHeaders = cells
            .OrderBy(cell => cell.Row)
            .GroupBy(cell => cell.Row)
            .Select(group => group.First())
            .Take(128);
        foreach (OfficeCell cell in rowHeaders)
        {
            var header = CreateHeaderCell((cell.Row + 1).ToString(), UiStrings.Format(UiStrings.OfficeRowHeaderAccessibleNameFormat, cell.Row + 1), rowHeaderWidth, cell.Height * scale);
            Canvas.SetLeft(header, 0);
            Canvas.SetTop(header, columnHeaderHeight + cell.Y * scale);
            canvas.Children.Add(header);
        }

        var bottomLine = new Border
        {
            Width = contentWidth,
            Height = 1,
            Background = ForegroundBrush(OfficeCellBorderBrush),
        };
        Canvas.SetLeft(bottomLine, rowHeaderWidth);
        Canvas.SetTop(bottomLine, columnHeaderHeight + contentHeight);
        canvas.Children.Add(bottomLine);

        var rightLine = new Border
        {
            Width = 1,
            Height = contentHeight,
            Background = ForegroundBrush(OfficeCellBorderBrush),
        };
        Canvas.SetLeft(rightLine, rowHeaderWidth + contentWidth);
        Canvas.SetTop(rightLine, columnHeaderHeight);
        canvas.Children.Add(rightLine);
    }

    private Border CreateHeaderCell(string text, string accessibleName, double width, double height)
    {
        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = ForegroundBrush(OfficeHeaderTextBrush),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };
        AutomationProperties.SetName(textBlock, accessibleName);
        return new Border
        {
            Width = Math.Max(12, width),
            Height = Math.Max(12, height),
            Background = BackgroundBrush(OfficeHeaderBrush),
            BorderBrush = ForegroundBrush(OfficeCellBorderBrush),
            BorderThickness = new Thickness(0, 0, 1, 1),
            Child = textBlock,
        };
    }

    private static string ColumnName(int zeroBasedColumn)
    {
        int value = zeroBasedColumn + 1;
        string name = "";
        while (value > 0)
        {
            value--;
            name = (char)('A' + value % 26) + name;
            value /= 26;
        }
        return name;
    }

    private void AddCell(Canvas canvas, OfficeCell cell, double scale, double offsetX, double offsetY)
    {
        double width = Math.Max(12, cell.Width * scale);
        double height = Math.Max(12, cell.Height * scale);
        bool merged = cell.RowSpan > 1 || cell.ColumnSpan > 1;
        var textBlock = new TextBlock
        {
            Text = cell.Text,
            FontSize = FontSizeFor(cell.FontSize),
            FontWeight = new Windows.UI.Text.FontWeight { Weight = cell.Bold ? (ushort)600 : (ushort)400 },
            FontStyle = cell.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            MaxWidth = Math.Max(4, width - 10),
            MaxHeight = Math.Max(4, height - 4),
            TextWrapping = cell.WrapText ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.WordEllipsis,
            Foreground = DocumentBrush(cell.TextColor) ?? ForegroundBrush(OfficeBlackBrush),
            TextAlignment = TextAlignmentFor(cell.HorizontalAlignment),
            HorizontalAlignment = HorizontalAlignmentFor(cell.HorizontalAlignment),
            VerticalAlignment = VerticalAlignmentFor(cell.VerticalAlignment),
        };
        string start = ColumnName(cell.Column) + (cell.Row + 1);
        string address = merged
            ? start + ":" + ColumnName(cell.Column + cell.ColumnSpan - 1) + (cell.Row + cell.RowSpan)
            : start;
        AutomationProperties.SetName(textBlock, UiStrings.Format(UiStrings.OfficeCellAccessibleNameFormat, address, cell.Text.Length == 0 ? UiStrings.TableBlankCell : cell.Text));
        var border = new Border
        {
            Width = width,
            Height = height,
            BorderBrush = ForegroundBrush(OfficeCellBorderBrush),
            BorderThickness = merged ? new Thickness(1.2) : new Thickness(0, 0, 1, 1),
            Padding = new Thickness(5, 2, 5, 2),
            Background = DocumentBrush(cell.FillColor)
                ?? (merged ? new SolidColorBrush(ColorHelper.FromArgb(255, 252, 253, 255)) : null),
            Child = textBlock,
        };
        Canvas.SetLeft(border, offsetX + cell.X * scale);
        Canvas.SetTop(border, offsetY + cell.Y * scale);
        canvas.Children.Add(border);
    }

    private static TextAlignment TextAlignmentFor(string? value)
        => value switch
        {
            "center" => TextAlignment.Center,
            "right" => TextAlignment.Right,
            "justify" or "distributed" => TextAlignment.Justify,
            _ => TextAlignment.Left,
        };

    private static double FontSizeFor(double? value)
        => value.HasValue ? Math.Clamp(value.Value, 6.0, 36.0) : 12.0;

    private static HorizontalAlignment HorizontalAlignmentFor(string? value)
        => value switch
        {
            "center" => HorizontalAlignment.Center,
            "right" => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Left,
        };

    private static VerticalAlignment VerticalAlignmentFor(string? value)
        => value switch
        {
            "top" => VerticalAlignment.Top,
            "bottom" => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center,
        };

    private void AddFreezePaneIndicators(
        Canvas canvas,
        OfficePage page,
        IReadOnlyList<OfficeCell> cells,
        double scale,
        double offsetX,
        double offsetY,
        double contentWidth,
        double contentHeight)
    {
        if (page.FreezeColumns > 0)
        {
            double boundary = cells
                .Where(cell => cell.Column >= page.FreezeColumns)
                .Select(cell => cell.X)
                .DefaultIfEmpty(cells.Where(cell => cell.Column < page.FreezeColumns).Select(cell => cell.X + cell.Width).DefaultIfEmpty(0).Max())
                .Min();
            var line = new Border { Width = 2, Height = contentHeight, Background = OfficeFreezeBrush, Opacity = 0.72 };
            Canvas.SetLeft(line, offsetX + boundary * scale);
            Canvas.SetTop(line, offsetY);
            canvas.Children.Add(line);
        }

        if (page.FreezeRows > 0)
        {
            double boundary = cells
                .Where(cell => cell.Row >= page.FreezeRows)
                .Select(cell => cell.Y)
                .DefaultIfEmpty(cells.Where(cell => cell.Row < page.FreezeRows).Select(cell => cell.Y + cell.Height).DefaultIfEmpty(0).Max())
                .Min();
            var line = new Border { Width = contentWidth, Height = 2, Background = OfficeFreezeBrush, Opacity = 0.72 };
            Canvas.SetLeft(line, offsetX);
            Canvas.SetTop(line, offsetY + boundary * scale);
            canvas.Children.Add(line);
        }
    }

    private static SolidColorBrush? BrushFromHex(string? value)
        => OfficeColor.TryParse(value, out Windows.UI.Color color) ? new SolidColorBrush(color) : null;

    private SolidColorBrush? DocumentBrush(string? value)
        => _getHighContrast().Enabled ? null : BrushFromHex(value);

    private SolidColorBrush BackgroundBrush(SolidColorBrush fallback)
    {
        var highContrast = _getHighContrast();
        return highContrast.Enabled ? new SolidColorBrush(highContrast.Background) : fallback;
    }

    private SolidColorBrush ForegroundBrush(SolidColorBrush fallback)
    {
        var highContrast = _getHighContrast();
        return highContrast.Enabled ? new SolidColorBrush(highContrast.Foreground) : fallback;
    }

    private sealed class PageSlot(int index, Border host)
    {
        public int Index { get; } = index;
        public Border Host { get; } = host;
        /// <summary>Zero until the host has its first size.</summary>
        public double Scale { get; set; }
        /// <summary>Whether an empty sheet stands here instead of the page.</summary>
        public bool IsMissing { get; set; }
        public bool ShowsFailure { get; set; }
        public FrameworkElement? Content { get; set; }
        public Canvas? Frame { get; set; }
        public Border? Sheet { get; set; }
        public IReadOnlyList<OfficePicture> Pictures { get; set; } = [];
    }
}
