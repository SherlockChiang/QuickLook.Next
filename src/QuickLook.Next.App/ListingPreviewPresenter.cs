using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed partial class ListingPreviewPresenter
{
    private static readonly TimeSpan FilterDebounce = TimeSpan.FromMilliseconds(150);

    private readonly ListingToolbar _tools;
    private readonly TextBlock _summary;
    private readonly FrameworkElement _empty;
    private readonly FontIcon _emptyIcon;
    private readonly TextBlock _emptyMessage;
    private readonly Button _clearFilter;
    private readonly ListView _listView;
    private readonly TextBox _filterBox;
    private readonly Button _nameHeader;
    private readonly Button _modifiedHeader;
    private readonly Button _typeHeader;
    private readonly Button _sizeHeader;
    private readonly Func<string, PreviewListing?> _loadFolderListing;
    private readonly Func<int> _getGeneration;
    private readonly Func<CancellationToken> _getCancellationToken;
    private readonly Func<int, bool> _isGenerationCurrent;
    private readonly Func<PreviewListing?, ListingRow, Task> _previewItem;
    private readonly Func<ListingRow, int, CancellationToken, Task<ImageSource?>> _loadIconAsync;

    private PreviewListing? _currentListing;
    private string _currentPath = "";
    private string _sortColumn = "name";
    private bool _sortAscending = true;
    private CancellationTokenSource? _filterDebounceCancellation;
    private string _renderedFilter = "";

    public ListingPreviewPresenter(
        ListingToolbar tools,
        FrameworkElement empty, FontIcon emptyIcon, TextBlock emptyMessage, Button clearFilter,
        ListView listView,
        Button nameHeader,
        Button modifiedHeader,
        Button typeHeader,
        Button sizeHeader,
        Func<string, PreviewListing?> loadFolderListing,
        Func<int> getGeneration,
        Func<CancellationToken> getCancellationToken,
        Func<int, bool> isGenerationCurrent,
        Func<PreviewListing?, ListingRow, Task> previewItem,
        Func<ListingRow, int, CancellationToken, Task<ImageSource?>> loadIconAsync)
    {
        _tools = tools;
        _summary = tools.Status;
        _filterBox = tools.Filter;
        (_empty, _emptyIcon, _emptyMessage, _clearFilter) = (empty, emptyIcon, emptyMessage, clearFilter);
        clearFilter.Content = UiStrings.Get("ListingClearFilter");
        clearFilter.Click += (_, _) => ClearFilter();
        tools.Navigate += NavigateTo;
        tools.SortChanged += (column, ascending) => ChangeSort(column, ascending, focus: false);
        tools.ViewChanged += ChangeView;
        tools.SortMenuLeft += FocusRows;
        _listView = listView;
        _nameHeader = nameHeader;
        _modifiedHeader = modifiedHeader;
        _typeHeader = typeHeader;
        _sizeHeader = sizeHeader;
        _loadFolderListing = loadFolderListing;
        _getGeneration = getGeneration;
        _getCancellationToken = getCancellationToken;
        _isGenerationCurrent = isGenerationCurrent;
        _previewItem = previewItem;
        _loadIconAsync = loadIconAsync;
        _filterBox.TextChanged += (_, _) => ScheduleFilterRender();
        _filterBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                ClearFilter();
                e.Handled = true;
            }
        };
    }

    public PreviewRenderResult Render(PreviewReady ready, (double Width, double Height) maxContent)
    {
        _hidden = History.PassesThrough;
        _currentListing = ready.Listing;
        _currentPath = "";
        SetFilterText("");
        RenderListing(focus: History.CanGoBack);
        var size = EstimatePreviewSize(maxContent);
        string title = ready.Listing?.RootName ?? ready.Title;
        return new PreviewRenderResult(UiStrings.BuildPreviewStatus(ready.Kind, title), size.Width, size.Height);
    }

    public void Reset()
    {
        _currentListing = null;
        _currentPath = "";
        CancelAndDispose(ref _filterDebounceCancellation);
        _parents.Clear();
        _opening = null;
        _openingRow = _nextRow = null;
        ClearRows();
        UpdateBack();
        _empty.Visibility = Visibility.Collapsed;
        SetFilterText("");
    }

    public void UpdateSortHeaders()
    {
        _tools.UpdateSort(_sortColumn, _sortAscending);
        SetHeader(_nameHeader, "name", UiStrings.ListingSortName);
        SetHeader(_modifiedHeader, "modified", UiStrings.ListingSortModified);
        SetHeader(_typeHeader, "type", UiStrings.ListingSortType);
        SetHeader(_sizeHeader, "size", UiStrings.ListingSortSize);
    }

    public void OnSortClick(object sender)
    {
        if (sender is not Button { Tag: string column } header)
            return;

        ChangeSort(column, column == _sortColumn ? !_sortAscending : null, focus: header.FocusState != FocusState.Keyboard);
    }

    private void ChangeSort(string? column, bool? ascending, bool focus)
    {
        string? selected = SelectedPath;
        if (column is not null && column != _sortColumn)
        {
            _sortColumn = column;
            _sortAscending = column != "modified";
        }
        if (ascending.HasValue)
            _sortAscending = ascending.Value;
        RenderListing(selected, focus: focus);
    }

    private void ClearFilter()
    {
        CancelAndDispose(ref _filterDebounceCancellation);
        string? selected = SelectedPath;
        SetFilterText("");
        RenderListing(selected, focus: true);
    }

    public async Task OnItemClickAsync(ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ListingRow row)
            return;

        Active.SelectedItem = row;
        await PreviewOrNavigateAsync(row);
    }

    public async Task OnDoubleTappedAsync()
    {
        if (Active.SelectedItem is not ListingRow row)
            return;

        await PreviewOrNavigateAsync(row);
    }

    public async Task OnKeyDownAsync(Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Back)
        {
            e.Handled = true;
            await History.ReturnAsync();
            return;
        }

        if (e.Key is Windows.System.VirtualKey.C or Windows.System.VirtualKey.S
            && PreviewKeyboardRouter.IsVirtualKeyDown(Windows.System.VirtualKey.Control)
            && Active.SelectedItem is ListingRow chosen)
        {
            e.Handled = true;
            if (e.KeyStatus.WasKeyDown)
                return;
            if (e.Key == Windows.System.VirtualKey.C)
                Transfer.Copy(chosen);
            else
                Transfer.Extract(chosen);
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter && Active.SelectedItem is ListingRow row)
        {
            // Once this waits, the key goes on to the window, which would open the whole archive.
            e.Handled = true;
            await PreviewOrNavigateAsync(row);
        }
    }

    private async Task PreviewOrNavigateAsync(ListingRow row)
    {
        if (row.IsEncrypted)
        {
            _summary.Text = UiStrings.ListingEncryptedCannotPreview;
            return;
        }
        if (!string.IsNullOrWhiteSpace(row.NativePath))
        {
            await PreviewFileAsync(row);
            return;
        }

        if (!row.IsFolder && _currentListing?.CanPreviewEntries == true)
        {
            await PreviewFileAsync(row);
            return;
        }

        if (row.IsFolder)
            await NavigateIntoFolderAsync(row);
        else if (_currentListing?.CanPreviewEntries == false)
            _summary.Text = UiStrings.ListingEntriesCannotBePreviewed;
    }

    /// <param name="focus">The user goes on in the rows.</param>
    private void RenderListing(string? selected = null, double? scroll = null, bool focus = false)
    {
        if (_currentListing is null)
            return;

        RenderBreadcrumb();

        IReadOnlyList<PreviewListingItem> levelItems = ListingFilter.CurrentLevel(_currentListing.Items, _currentPath, "");
        IReadOnlyList<PreviewListingItem> visibleItems = ListingFilter.CurrentLevel(
            _currentListing.Items,
            _currentPath,
            _filterBox.Text);
        var rows = visibleItems
            .OrderBy(i => i, Comparer<PreviewListingItem>.Create(CompareItems))
            .Select(i => new ListingRow(i))
            .ToList();

        foreach (var row in rows)
            row.CanExport = ListingRowTransfer.CanExtract(_currentListing, row);

        _renderedFilter = _filterBox.Text;
        _summary.Text = BuildSummary(_currentListing, levelItems, visibleItems);
        ToolTipService.SetToolTip(_summary, _summary.Text);
        UpdateSortHeaders();
        ShowRows(rows, selected, scroll, focus);
        _empty.Visibility = rows.Count == 0 && !_hidden ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count == 0)
        {
            bool filtered = !_currentListing.IsUnreadable && !string.IsNullOrWhiteSpace(_renderedFilter);
            bool archive = _currentListing.ListingKind == "archive" && _currentPath.Length == 0;
            var (glyph, message) = _currentListing.IsUnreadable ? ("\uE72E", "ListingUnreadable")
                : filtered ? ("\uE721", "ListingNoResults")
                : archive ? ("\uF012", "ListingEmptyArchive") : ("\uE8B7", "ListingEmpty");
            _emptyIcon.Glyph = glyph;
            _emptyMessage.Text = UiStrings.Get(message);
            _clearFilter.Visibility = filtered ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ScheduleFilterRender()
    {
        CancelAndDispose(ref _filterDebounceCancellation);
        if (_currentListing is null || _filterBox.Text == _renderedFilter)
            return;
        _filterDebounceCancellation = CancellationTokenSource.CreateLinkedTokenSource(_getCancellationToken());
        _ = RenderFilterAfterDelayAsync(_filterDebounceCancellation.Token);
    }

    private async Task RenderFilterAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(FilterDebounce, cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
                RenderListing();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void SetFilterText(string text)
    {
        _renderedFilter = text;
        _filterBox.Text = text;
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cancellation)
    {
        cancellation?.Cancel();
        cancellation?.Dispose();
        cancellation = null;
    }

    private int CompareItems(PreviewListingItem left, PreviewListingItem right)
    {
        int folderCompare = right.IsFolder.CompareTo(left.IsFolder);
        if (folderCompare != 0)
            return folderCompare;

        int result = _sortColumn switch
        {
            "modified" => left.ModifiedUnix.CompareTo(right.ModifiedUnix),
            "type" => string.Compare(left.IsFolder ? UiStrings.FolderTypeDisplay : left.Type, right.IsFolder ? UiStrings.FolderTypeDisplay : right.Type, StringComparison.OrdinalIgnoreCase),
            "size" => left.Size.CompareTo(right.Size),
            _ => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase),
        };
        if (result == 0)
            result = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        return _sortAscending ? result : -result;
    }

    private string[] DirectoryParts => _currentPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private void RenderBreadcrumb()
    {
        if (_currentListing is not null)
            _tools.ShowPath([.. History.Trail.Select(crumb => crumb.Name), _currentListing.RootName, .. DirectoryParts]);
    }

    private void NavigateTo(int index)
    {
        if (_currentListing is null || index < 0)
            return;
        var trail = History.Trail;
        if (index < trail.Length)
        {
            _ = History.ReturnToAsync(trail[index]);
            return;
        }
        var parts = DirectoryParts;
        int depth = index - trail.Length;
        if (depth < parts.Length)
            GoToDirectory(NormalizePath(string.Join("/", parts[..depth])));
    }

    private async Task NavigateIntoFolderAsync(ListingRow row)
    {
        History.Branch();
        if (_parents.Count == 64)
            _parents.RemoveAt(0);
        _parents.Add(Position() with { Selected = row.Path });
        CancelAndDispose(ref _filterDebounceCancellation);
        SetFilterText("");
        _currentPath = NormalizePath(row.Path);
        RenderListing(focus: true);
        await TryLoadPhysicalFolderLevelAsync(row, _currentPath, _getGeneration());
    }

    private async Task TryLoadPhysicalFolderLevelAsync(ListingRow row, string parentPath, int generation)
    {
        if (_currentListing is null
            || !_currentListing.ListingKind.Equals("folder", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.NativePath))
        {
            return;
        }

        bool alreadyLoaded = _currentListing.Items.Any(i =>
            string.Equals(NormalizePath(i.ParentPath), parentPath, StringComparison.OrdinalIgnoreCase));
        if (alreadyLoaded)
            return;

        try
        {
            CancellationToken token = _getCancellationToken();
            _summary.Text = UiStrings.ListingReading;
            var childListing = await Task.Run(() => _loadFolderListing(row.NativePath), token);
            if (token.IsCancellationRequested || !_isGenerationCurrent(generation) || _currentListing is null)
                return;
            if (childListing is null)
                return;

            var children = childListing.Items
                .Select(i => PrefixItem(parentPath, i))
                .ToArray();
            PreviewListingItem[] mergedItems = _currentListing.Items
                .Concat(children)
                .GroupBy(i => NormalizePath(i.Path), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Last())
                .ToArray();

            _currentListing = _currentListing with
            {
                Items = mergedItems.Take(ListingFilter.MaxItems).ToArray(),
                IsPartial = _currentListing.IsPartial
                    || childListing.IsPartial
                    || mergedItems.Length > ListingFilter.MaxItems,
            };
            if (string.Equals(_currentPath, parentPath, StringComparison.OrdinalIgnoreCase))
                RenderListing();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "folder navigation failed: " + ex);
            _summary.Text = UiStrings.ListingError;
        }
    }

    private (double Width, double Height) EstimatePreviewSize((double Width, double Height) maxContent)
    {
        if (_currentListing is null)
            return (Math.Min(720, maxContent.Width), Math.Min(480, maxContent.Height));

        var visibleItems = _currentListing.Items
            .Where(i => string.Equals(NormalizePath(i.ParentPath), _currentPath, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        int visibleRows = Math.Clamp(visibleItems.Length, 4, 16);
        int longestName = visibleItems
            .Take(200)
            .Select(i => i.Name.Length)
            .DefaultIfEmpty(_currentListing.RootName.Length)
            .Max();

        double nameColumn = Math.Clamp(longestName * 7.4 + 96, 300, 520);
        double width = nameColumn + 170 + 140 + 110 + 110;
        double height = 120 + visibleRows * 42;

        return (
            Math.Min(width, maxContent.Width),
            Math.Min(Math.Max(height, 320), maxContent.Height));
    }

    public void FocusFilter()
    {
        _filterBox.Focus(FocusState.Programmatic);
        _filterBox.SelectAll();
    }

    private string BuildSummary(
        PreviewListing listing,
        IReadOnlyCollection<PreviewListingItem> levelItems,
        IReadOnlyCollection<PreviewListingItem> visibleItems)
    {
        string summary;
        if (_filterBox.Text.Trim().Length > 0)
        {
            summary = UiStrings.Format(UiStrings.ListingFilterResultsFormat, visibleItems.Count, levelItems.Count);
            if (listing.IsPartial)
                summary += UiStrings.ListingPartialSuffix;
        }
        else if (string.IsNullOrEmpty(_currentPath))
        {
            summary = BuildRootSummary(listing);
        }
        else
        {
            int folders = visibleItems.Count(i => i.IsFolder);
            int files = visibleItems.Count - folders;
            long bytes = TotalFileBytes(visibleItems);
            summary = UiStrings.Format(UiStrings.ListingSummaryFormat, files, folders, PreviewMetadataFormatter.FormatBytes(bytes));
        }

        int encrypted = string.IsNullOrEmpty(_currentPath) && _filterBox.Text.Trim().Length == 0
            ? listing.EncryptedFileCount
            : visibleItems.Count(item => item.IsEncrypted);
        if (encrypted > 0)
        {
            string format = listing.IsPartial && string.IsNullOrEmpty(_currentPath)
                ? UiStrings.ListingEncryptedPartialSummaryFormat
                : UiStrings.ListingEncryptedSummaryFormat;
            summary += UiStrings.Format(format, encrypted);
        }
        if (!listing.CanPreviewEntries)
            summary += UiStrings.ListingBrowseOnlySuffix;
        return summary;
    }

    internal static string BuildRootSummary(PreviewListing listing)
    {
        if (listing.IsUnreadable)
            return UiStrings.Get("ListingUnreadable");
        int folders = listing.Items.Count(item => item.IsFolder);
        int files = listing.Items.Length - folders;
        string summary = UiStrings.Format(
            UiStrings.ListingSummaryFormat,
            files,
            folders,
            PreviewMetadataFormatter.FormatBytes(TotalFileBytes(listing.Items)));
        return listing.IsPartial ? summary + UiStrings.ListingPartialSuffix : summary;
    }

    private static long TotalFileBytes(IEnumerable<PreviewListingItem> items)
    {
        long total = 0;
        foreach (PreviewListingItem item in items.Where(item => !item.IsFolder && item.Size > 0))
        {
            total = item.Size > long.MaxValue - total
                ? long.MaxValue
                : total + item.Size;
        }
        return total;
    }

    private void SetHeader(Button button, string column, string label)
    {
        string arrow = _sortColumn == column ? (_sortAscending ? " ↑" : " ↓") : "";
        button.Content = label + arrow;
    }

    private static PreviewListingItem PrefixItem(string parentPath, PreviewListingItem item)
    {
        string itemPath = item.Path.Replace('\\', '/').TrimStart('/');
        string itemParent = item.ParentPath.Replace('\\', '/').TrimStart('/');
        return item with
        {
            Path = parentPath + itemPath,
            ParentPath = string.IsNullOrEmpty(itemParent) ? parentPath : parentPath + NormalizePath(itemParent),
        };
    }

    private static string NormalizePath(string path)
    {
        path = path.Replace('\\', '/').TrimStart('/');
        return path.Length > 0 && !path.EndsWith('/') ? path + "/" : path;
    }
}
