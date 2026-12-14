using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class ListingPreviewPresenter
{
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush UiGrayBrush = new(Microsoft.UI.Colors.Gray);
    private static readonly TimeSpan FilterDebounce = TimeSpan.FromMilliseconds(150);

    private readonly TextBlock _title;
    private readonly TextBlock _summary;
    private readonly StackPanel _breadcrumbPanel;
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
    private CancellationTokenSource? _iconLoadCancellation;
    private bool _suppressFilterChange;

    public ListingPreviewPresenter(
        TextBlock title,
        TextBlock summary,
        StackPanel breadcrumbPanel,
        TextBox filterBox,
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
        _title = title;
        _summary = summary;
        _breadcrumbPanel = breadcrumbPanel;
        _filterBox = filterBox;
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
                CancelAndDispose(ref _filterDebounceCancellation);
                SetFilterText("");
                RenderListing();
                _listView.Focus(FocusState.Programmatic);
                e.Handled = true;
            }
        };
    }

    public ListingPreviewResult Render(PreviewReady ready, (double Width, double Height) maxContent)
    {
        _currentListing = ready.Listing;
        _currentPath = "";
        SetFilterText("");
        RenderListing();
        var size = EstimatePreviewSize(maxContent);
        string title = ready.Listing?.RootName ?? ready.Title;
        return new ListingPreviewResult(UiStrings.BuildPreviewStatus(ready.Kind, title), size.Width, size.Height);
    }

    public void Reset()
    {
        _currentListing = null;
        _currentPath = "";
        CancelAndDispose(ref _filterDebounceCancellation);
        CancelAndDispose(ref _iconLoadCancellation);
        _listView.ItemsSource = null;
        _breadcrumbPanel.Children.Clear();
        SetFilterText("");
    }

    public void UpdateSortHeaders()
    {
        SetHeader(_nameHeader, "name", UiStrings.ListingSortName);
        SetHeader(_modifiedHeader, "modified", UiStrings.ListingSortModified);
        SetHeader(_typeHeader, "type", UiStrings.ListingSortType);
        SetHeader(_sizeHeader, "size", UiStrings.ListingSortSize);
    }

    public void OnSortClick(object sender)
    {
        if (sender is not Button { Tag: string column })
            return;

        if (_sortColumn == column)
            _sortAscending = !_sortAscending;
        else
        {
            _sortColumn = column;
            _sortAscending = column != "modified";
        }
        RenderListing();
    }

    public async Task OnItemClickAsync(ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ListingRow row)
            return;

        _listView.SelectedItem = row;
        await PreviewOrNavigateAsync(row);
    }

    public async Task OnDoubleTappedAsync()
    {
        if (_listView.SelectedItem is not ListingRow row)
            return;

        await PreviewOrNavigateAsync(row);
    }

    public async Task OnKeyDownAsync(Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Back)
        {
            NavigateBack();
            e.Handled = true;
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter && _listView.SelectedItem is ListingRow row)
        {
            await PreviewOrNavigateAsync(row);
            e.Handled = true;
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
            await _previewItem(_currentListing, row);
            return;
        }

        if (!row.IsFolder && _currentListing?.CanPreviewEntries == true)
        {
            await _previewItem(_currentListing, row);
            return;
        }

        if (row.IsFolder)
            await NavigateIntoFolderAsync(row);
        else if (_currentListing?.CanPreviewEntries == false)
            _summary.Text = UiStrings.ListingEntriesCannotBePreviewed;
    }

    private void RenderListing()
    {
        if (_currentListing is null)
            return;

        string title = _currentListing.RootName;
        if (!string.IsNullOrEmpty(_currentPath))
        {
            string path = _currentPath.TrimEnd('/');
            int slash = path.LastIndexOf('/');
            title = slash >= 0 ? path[(slash + 1)..] : path;
        }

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

        _title.Text = title;
        _summary.Text = BuildSummary(_currentListing, levelItems, visibleItems);
        _listView.ItemsSource = rows;
        UpdateSortHeaders();
        StartIconLoads(rows);
    }

    private void StartIconLoads(IReadOnlyList<ListingRow> rows)
    {
        CancelAndDispose(ref _iconLoadCancellation);
        _iconLoadCancellation = CancellationTokenSource.CreateLinkedTokenSource(_getCancellationToken());
        CancellationToken cancellationToken = _iconLoadCancellation.Token;
        int generation = _getGeneration();
        foreach (ListingRow row in rows.Take(240))
        {
            if (string.IsNullOrWhiteSpace(row.NativePath))
                continue;

            _ = LoadRowIconAsync(row, generation, cancellationToken);
        }
    }

    private async Task LoadRowIconAsync(ListingRow row, int generation, CancellationToken cancellationToken)
    {
        try
        {
            ImageSource? source = await _loadIconAsync(row, generation, cancellationToken);
            if (source is not null && !cancellationToken.IsCancellationRequested && _isGenerationCurrent(generation))
                row.IconSource = source;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void ScheduleFilterRender()
    {
        if (_suppressFilterChange)
            return;

        CancelAndDispose(ref _filterDebounceCancellation);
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
        _suppressFilterChange = true;
        try { _filterBox.Text = text; }
        finally { _suppressFilterChange = false; }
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

    private void RenderBreadcrumb()
    {
        _breadcrumbPanel.Children.Clear();
        if (_currentListing is null)
            return;

        AddBreadcrumbButton(_currentListing.RootName, "");

        string current = _currentPath.TrimEnd('/');
        if (current.Length == 0)
            return;

        string acc = "";
        foreach (string part in current.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            _breadcrumbPanel.Children.Add(new TextBlock
            {
                Text = ">",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = UiGrayBrush,
            });
            acc = acc.Length == 0 ? part + "/" : acc + part + "/";
            AddBreadcrumbButton(part, acc);
        }
    }

    private void AddBreadcrumbButton(string text, string path)
    {
        var button = new Button
        {
            Content = text,
            Tag = path,
            Padding = new Thickness(8, 2, 8, 2),
            MinHeight = 40,
        };
        AutomationProperties.SetName(button, UiStrings.Format(UiStrings.ListingOpenBreadcrumbFormat, text));
        button.Click += OnBreadcrumbClick;
        _breadcrumbPanel.Children.Add(button);
    }

    private void OnBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            _currentPath = NormalizePath(path);
            RenderListing();
        }
    }

    private async Task NavigateIntoFolderAsync(ListingRow row)
    {
        _currentPath = NormalizePath(row.Path);
        RenderListing();
        await TryLoadPhysicalFolderLevelAsync(row, _currentPath, _getGeneration());
    }

    private void NavigateBack()
    {
        if (string.IsNullOrEmpty(_currentPath))
            return;

        string current = _currentPath.TrimEnd('/');
        int slash = current.LastIndexOf('/');
        _currentPath = slash < 0 ? "" : current[..(slash + 1)];
        RenderListing();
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
        double height = 128 + visibleRows * 36;

        return (
            Math.Clamp(width, 620, maxContent.Width),
            Math.Clamp(height, 320, maxContent.Height));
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

internal readonly record struct ListingPreviewResult(string Status, double Width, double Height);
