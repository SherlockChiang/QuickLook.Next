using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Windows.UI.ViewManagement;

namespace QuickLook.Next.App;

internal sealed partial class ListingPreviewPresenter : IListingView
{
    private readonly List<ListingPosition> _parents = [];
    // RasterHost keeps only the latest neighbor decode. Parallel tile requests would cancel one another.
    private readonly SemaphoreSlim _readers = new(1, 1);
    private readonly Dictionary<SelectorItem, CancellationTokenSource> _pending = [];
    private GridView _tiles = null!;
    private Grid _details = null!;
    private Button _back = null!;
    private Button _forward = null!;
    private Func<PreviewListing, ListingRow, CancellationToken, Task<ImageSource?>> _loadTile = null!;
    private ListingLocation? _opening;
    private ListingRow? _openingRow;
    private ListingRow? _nextRow;
    private Action _reveal = null!;
    private readonly DoubleClickFilter _clicks = new();
    private bool _secondClick;
    private bool _hidden;
    private bool GridMode { get; set; }
    private ListViewBase Active => GridMode ? _tiles : _listView;
    public ListingHistory History { get; private set; } = null!;
    public bool InSubdirectory => _currentListing is not null && _currentPath.Length > 0;

    public void AttachBrowser(ListingHistory history, Button back, Button forward, GridView tiles, Grid details,
        Func<PreviewListing, ListingRow, CancellationToken, Task<ImageSource?>> loadTile, Action reveal)
    {
        _reveal = reveal;
        (History, _back, _tiles, _details, _loadTile) = (history, back, tiles, details, loadTile);
        history.Changed += UpdateBack;
        back.Click += (_, _) => _ = history.ReturnAsync();
        Label(back, "ListingBack");
        _forward = forward;
        forward.Click += (_, _) => _ = history.ForwardAsync();
        Label(forward, "ListingForward");
        AutomationProperties.SetName(tiles, UiStrings.Get("ListingTiles"));
        _tiles.SizeChanged += (_, _) => ArrangeTiles();
        _tiles.Loaded += (_, _) => ArrangeTiles();
        foreach (ListViewBase view in (ReadOnlySpan<ListViewBase>)[_tiles, _listView])
        {
            view.ContainerContentChanging += OnContainerChanged;
            view.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRowsPressed), true);
        }
    }

    private void OnRowsPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ListViewBase { XamlRoot: { CoordinateConverter: { } converter } root })
        {
            _secondClick = false;
            return;
        }

        // The first click can give the window another size and place, so only the screen tells where the mouse was.
        var point = e.GetCurrentPoint(null);
        var screen = converter.ConvertLocalToScreen(point.Position);
        _secondClick = _clicks.IsSecond((long)(point.Timestamp / 1000), screen.X / root.RasterizationScale,
            screen.Y / root.RasterizationScale, new UISettings().DoubleClickTime);
    }

    // WinUI selects the clicked row as soon as ItemClick is over. Copying would then take a file nobody chose.
    private async Task KeepSelectionAsync()
    {
        var view = Active;
        var (rows, selected) = (view.ItemsSource, view.SelectedItem);
        await Task.Yield();
        if (ReferenceEquals(view.ItemsSource, rows))
            view.SelectedItem = selected;
    }

    private void ChangeView(bool grid)
    {
        if (grid == GridMode)
            return;
        string? selected = SelectedPath;
        GridMode = grid;
        RenderListing(selected, focus: !_tools.HasTabFocus);
    }

    private void ArrangeTiles()
    {
        if (_tiles.ItemsPanelRoot is not ItemsWrapGrid panel || _tiles.ActualWidth < 48)
            return;
        double width = _tiles.ActualWidth - 16;
        panel.ItemWidth = Math.Floor(width / Math.Max(1, Math.Floor(width / 142)));
    }

    private void UpdateBack()
    {
        _back.Visibility = History.CanGoBack ? Visibility.Visible : Visibility.Collapsed;
        _forward.Visibility = History.CanGoForward ? Visibility.Visible : Visibility.Collapsed;
        if (History.CanGoBack)
        {
            var trail = History.Trail;
            string hint = UiStrings.Get("ListingBack");
            ToolTipService.SetToolTip(_back, trail.Length == 0
                ? hint : hint + "\n" + string.Join("  ›  ", trail.Select(crumb => crumb.Name)));
            AutomationProperties.SetName(_back, trail.Length == 0 || InSubdirectory
                ? hint : UiStrings.Format(UiStrings.ListingOpenBreadcrumbFormat, trail[^1].Name));
        }
    }

    private static void Label(FrameworkElement button, string key)
    {
        string text = UiStrings.Get(key);
        ToolTipService.SetToolTip(button, text);
        AutomationProperties.SetName(button, text);
    }

    private ListingPosition Position() => new(_currentPath, _filterBox.Text, _sortColumn, _sortAscending,
        GridMode, SelectedPath, FindScroll(Active)?.VerticalOffset ?? 0);

    private string? SelectedPath => (Active.SelectedItem as ListingRow)?.Path;

    private static ScrollViewer? FindScroll(DependencyObject parent)
    {
        if (parent is ScrollViewer scroll)
            return scroll;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindScroll(VisualTreeHelper.GetChild(parent, i)) is { } child)
                return child;
        return null;
    }

    public Task OpenChildAsync(string path, IDisposable? entry)
    {
        // Extraction can finish after a breadcrumb, filter or another row changed in the same session.
        if (_opening is not { } location || !ReferenceEquals(Active.SelectedItem, _openingRow)
            || location.Position.Filter != _filterBox.Text)
        {
            entry?.Dispose();
            return Task.CompletedTask;
        }
        _opening = null;
        _openingRow = null;
        return History.OpenChildAsync(location, path, entry);
    }

    /// <summary>What the rows belong to, or null while the listing is out of sight.</summary>
    public PreviewListing? Shown => _hidden ? null : _currentListing;

    public ListingRowTransfer Transfer { private get; set; } = null!;

    public bool IsRow(object? element) => element is SelectorItem row && Active.IndexFromContainer(row) >= 0;

    public bool KeepsArrow(Windows.System.VirtualKey key, object? focused)
        => (key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down
                || GridMode && key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right)
            && IsRow(focused);

    public void Reveal()
    {
        if (!_hidden)
            return;
        _hidden = false;
        _reveal();
        Apply(Position());
    }

    public ListingLocation? Capture()
        => _currentListing is null ? null : new(Position(), [.. _parents], [], _currentListing.RootName);

    private async Task PreviewFileAsync(ListingRow row)
    {
        if (!Active.Items.Contains(row))
            return;
        if (_opening is not null)
        {
            // One entry at a time comes out of the archive. The latest choice follows it.
            _nextRow = row == _openingRow ? null : row;
            return;
        }
        var location = new ListingLocation(Position() with { Selected = row.Path }, [.. _parents],
            row.IsFolder ? [] : [.. Active.Items.OfType<ListingRow>()
                .Where(item => !item.IsFolder && !item.IsEncrypted
                    && (item.Size <= NativeAbi.MaxArchiveEntryOutputBytes || !string.IsNullOrWhiteSpace(item.NativePath)))
                .Select(item => new ListingEntry(item.Path, item.NativePath, ShellNavigationController.IsImagePath(item.Name)))],
            _currentListing?.RootName ?? "");
        _openingRow = row;
        _opening = location;
        try { await _previewItem(_currentListing, row); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"listing open failed: {ex.HResult:X8}");
            if (_opening == location)
                _summary.Text = UiStrings.Get("ArchiveEntryPreviewFailed");
        }
        finally
        {
            if (ReferenceEquals(_opening, location))
            {
                _opening = null;
                _openingRow = null;
            }
        }
        if (_nextRow is { } next)
        {
            _nextRow = null;
            if (ReferenceEquals(Active.SelectedItem, next))
                await PreviewFileAsync(next);
        }
    }

    public Task OpenSelectedAsync()
        => _currentListing is not null && Active.SelectedItem is ListingRow row
            ? PreviewOrNavigateAsync(row) : Task.CompletedTask;

    public void Restore(ListingLocation location)
    {
        if (_currentListing is null)
            return;
        _parents.Clear();
        _parents.AddRange(location.Parents);
        Apply(location.Position);
    }

    private void Apply(ListingPosition position)
    {
        CancelAndDispose(ref _filterDebounceCancellation);
        _currentPath = position.Directory;
        (_sortColumn, _sortAscending) = (position.Sort, position.Ascending);
        GridMode = position.Grid;
        SetFilterText(position.Filter);
        RenderListing(position.Selected, position.Scroll);
    }

    public void Up()
    {
        if (!InSubdirectory)
            return;
        string current = _currentPath.TrimEnd('/');
        GoToDirectory(current[..(current.LastIndexOf('/') + 1)]);
    }

    private void GoToDirectory(string directory)
    {
        if (directory == _currentPath)
            return;
        if (Capture() is { } location)
            History.RememberDirectory(location);
        int index = _parents.FindLastIndex(p => p.Directory == directory);
        if (index >= 0)
        {
            var position = _parents[index];
            _parents.RemoveRange(index, _parents.Count - index);
            Apply(position);
            return;
        }
        _currentPath = directory;
        SetFilterText("");
        RenderListing(focus: true);
    }

    private void ShowRows(List<ListingRow> rows, string? selected, double? scroll, bool focus)
    {
        ClearRows();
        UpdateBack();
        // Nothing is laid out for a listing that stays out of sight.
        _details.Visibility = GridMode || _hidden ? Visibility.Collapsed : Visibility.Visible;
        _tiles.Visibility = GridMode && !_hidden ? Visibility.Visible : Visibility.Collapsed;
        _tools.UpdateView(GridMode);
        var view = Active;
        focus = (focus || scroll.HasValue) && !_hidden;
        view.ItemsSource = rows;
        view.SelectedItem = selected is null ? null : rows.FirstOrDefault(row => row.Path == selected);
        view.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(view.ItemsSource, rows) || !ReferenceEquals(Active, view))
                return;
            view.UpdateLayout();
            if (GridMode)
                ArrangeTiles();
            if ((scroll.HasValue || selected is null) && FindScroll(view) is { } viewer)
                viewer.ChangeView(null, scroll ?? 0, null, disableAnimation: true);
            view.UpdateLayout();
            // Another image may have followed the one that was opened here. A visible row stays where it is.
            if (view.SelectedItem is ListingRow row)
            {
                view.ScrollIntoView(row);
                view.UpdateLayout();
            }
            if (focus)
                FocusRows();
        });
    }

    // The arrow keys go on from the row that was left. On the back button Enter would lead straight out again,
    // and on any other button the arrows would open the next file of Explorer in place of this listing.
    private void FocusRows()
    {
        if (Active.Items.Count == 0 && _renderedFilter.Length != 0)
            _filterBox.Focus(FocusState.Programmatic);
        else if ((Active.ContainerFromItem(Active.SelectedItem) as Control)?.Focus(FocusState.Programmatic) != true)
            Active.Focus(FocusState.Programmatic);
    }

    private void ClearRows()
    {
        _listView.ItemsSource = _tiles.ItemsSource = null;
        foreach (var work in _pending.Values.ToArray())
            work.Cancel();
        _pending.Clear();
    }

    // A recycled container no longer owns its image or its place in the queue.
    private async void OnContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var container = args.ItemContainer;
        if (_pending.Remove(container, out var previous))
            previous.Cancel();
        if (args.InRecycleQueue)
        {
            if (container.Content is ListingRow recycled)
                recycled.IconSource = null;
            return;
        }
        // Rows out of sight must not hold up the entry that opens next.
        if (_hidden || args.Item is not ListingRow row || _currentListing is not { } listing
            || sender != Active || (row.NativePath is null && sender == _listView))
            return;
        int generation = _getGeneration();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_getCancellationToken());
        _pending[container] = work;
        try
        {
            await _readers.WaitAsync(work.Token);
            try
            {
                var image = sender == _tiles ? await _loadTile(listing, row, work.Token)
                    : await _loadIconAsync(row, generation, work.Token);
                if (!work.IsCancellationRequested && _isGenerationCurrent(generation) && container.Content == row)
                    row.IconSource = image;
            }
            finally { _readers.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagLog.Write("App", $"listing thumbnail failed: {ex.HResult:X8}"); }
        finally
        {
            if (_pending.TryGetValue(container, out var current) && current == work)
                _pending.Remove(container);
        }
    }
}
