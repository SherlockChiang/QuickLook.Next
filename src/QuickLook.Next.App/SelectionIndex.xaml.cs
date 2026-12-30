using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;
using System.IO;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>
/// All files of an Explorer selection as pictures, over the whole preview. The shown file stays open
/// underneath. The list keeps its place while it is hidden, until another selection is opened.
/// </summary>
internal sealed partial class SelectionIndex : UserControl
{
    private const int MaxReaders = 4;
    private static readonly (double Width, double Height) SmallestContent = (820, 560);

    private readonly Dictionary<SelectorItem, CancellationTokenSource> _pending = [];
    private readonly SemaphoreSlim _readers = new(MaxReaders, MaxReaders);
    private readonly SelectionIndexSteps _steps = new();
    private string[] _selection = [];
    private SelectionIndexItem[] _items = [];
    private FileTileLoader<Microsoft.UI.Xaml.Media.ImageSource> _tiles = null!;
    private ShellNavigationController _navigation = null!;
    private ImageCompareController _compare = null!;
    private PreviewFileTransfer _transfer = null!;
    private PreviewWindowLayout _layout = null!;
    private Action _pauseShown = null!;
    private bool _widened;

    public SelectionIndex()
    {
        InitializeComponent();
        AutomationProperties.SetName(Files, UiStrings.Get("SelectionGrid"));
        Label(TileSize, "IndexTileSize");
        Label(CloseIndex, "CloseIndex");
        Label(Compare, "IndexCompare");
        TileSize.ValueChanged += (_, _) => ArrangeTiles();
        Files.SizeChanged += (_, _) => ArrangeTiles();
        Files.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    public event Action? OpenChanged;

    private static void Label(FrameworkElement element, string key)
    {
        string text = UiStrings.Get(key);
        AutomationProperties.SetName(element, text);
        ToolTipService.SetToolTip(element, text);
    }

    /// <param name="pauseShown">Silences a video that would go on playing out of sight.</param>
    public void Attach(FileTileLoader<Microsoft.UI.Xaml.Media.ImageSource> tiles, ShellNavigationController navigation, ImageCompareController compare,
        PreviewFileTransfer transfer, PreviewWindowLayout layout, Action pauseShown)
        => (_tiles, _navigation, _compare, _transfer, _layout, _pauseShown)
            = (tiles, navigation, compare, transfer, layout, pauseShown);

    /// <summary>A file is about to open. The grid keeps its place if the file is one of the same selection.</summary>
    public void Follow(string[] paths)
    {
        Hide(restoreWindow: false);
        if (ReferenceEquals(_selection, paths))
            return;
        _selection = paths;
        _steps.Reset();
        _items = [];
        Files.ItemsSource = null;
    }

    public void Open(int index, bool ledBack = false)
    {
        if (index < 0 || index >= _selection.Length || !_navigation.BrowsingSelection)
            return;
        _pauseShown();
        _steps.OpenGrid(ledBack);
        Visibility = Visibility.Visible;
        // An audio file or a small image has a window that is too small for more than a few tiles.
        _widened = !_compare.IsActive;
        if (_widened)
            _layout.Widen(SmallestContent);
        Compare.Visibility = _selection.Count(ShellNavigationController.IsImagePath) >= 2
            ? Visibility.Visible : Visibility.Collapsed;
        ShowPicking();
        bool first = _items.Length == 0;
        if (first)
            Files.ItemsSource = _items = _selection.Select(path => new SelectionIndexItem(path)).ToArray();
        Files.SelectedIndex = index;
        Files.UpdateLayout();
        ArrangeTiles();
        Files.ScrollIntoView(_items[index]);
        Files.UpdateLayout();
        if (!first)
            Refresh();
        if ((Files.ContainerFromIndex(index) as Control)?.Focus(FocusState.Programmatic) != true)
            Files.Focus(FocusState.Programmatic);
        OpenChanged?.Invoke();
    }

    /// <summary>Back from a file to the grid that it was opened from.</summary>
    public bool TryLeadBack(int index)
    {
        if (!_steps.LeadsBack || IsOpen)
            return false;
        Open(index, ledBack: true);
        return IsOpen;
    }

    /// <summary>Shows the file again that was shown before the grid.</summary>
    public bool Dismiss() => Hide(restoreWindow: true);

    private bool Hide(bool restoreWindow)
    {
        if (!IsOpen)
            return false;
        Visibility = Visibility.Collapsed;
        SetPicking(false);
        StopLoading();
        if (_widened)
            _layout.EndWidening(restoreWindow);
        _widened = false;
        OpenChanged?.Invoke();
        return true;
    }

    public IndexEscape Escape()
    {
        IndexEscape step = _steps.Escape();
        ShowPicking();
        if (step == IndexEscape.ShowFile)
            Dismiss();
        return step;
    }

    public void TogglePicking()
    {
        if (Compare.Visibility == Visibility.Visible)
            SetPicking(!_steps.Picking);
    }

    /// <summary>The image that a slideshow starts with: the marked one, or otherwise the first.</summary>
    public string? FirstSlide
        => Files.SelectedItem is SelectionIndexItem item && ShellNavigationController.IsImagePath(item.Path)
            ? item.Path : _selection.FirstOrDefault(ShellNavigationController.IsImagePath);

    /// <summary>Opens the file and lets Escape come back here. The grid stays until the file takes over.</summary>
    public async Task ShowAsync(string path)
    {
        string[] selection = _selection;
        // A file that is shown already is not opened again.
        if (_navigation.IsShown(path))
            Dismiss();
        _steps.OpenFile();
        ShowPicking();
        await _navigation.SelectFileAsync(path);
        if (ReferenceEquals(selection, _selection))
            Dismiss();
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
            return;
        TileSize.Value += Math.Sign(e.GetCurrentPoint(Files).Properties.MouseWheelDelta) * TileSize.StepFrequency;
        e.Handled = true;
    }

    // The tiles share the whole width, so that their size changes in even steps.
    private void ArrangeTiles()
    {
        if (Files.ItemsPanelRoot is not ItemsWrapGrid panel || Files.ActualWidth < 48)
            return;
        double available = Files.ActualWidth - 18;
        int columns = Math.Max(1, (int)(available / TileSize.Value));
        double width = Math.Floor(available / columns), height = Math.Round(TileSize.Value * 0.72) + 72;
        if (panel.ItemWidth == width && panel.ItemHeight == height)
            return;
        int first = panel.FirstVisibleIndex;
        (panel.ItemWidth, panel.ItemHeight) = (width, height);
        // The rows get other files. Those on screen stay there, once the list has its new rows.
        if (first <= 0)
            return;
        var items = _items;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsOpen || !ReferenceEquals(items, _items) || first >= items.Length)
                return;
            Files.UpdateLayout();
            Files.ScrollIntoView(items[first], ScrollIntoViewAlignment.Leading);
        });
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss();

    private void OnCompare(object sender, RoutedEventArgs e)
    {
        SetPicking(Compare.IsChecked == true);
        Files.Focus(FocusState.Programmatic);
    }

    private void SetPicking(bool picking)
    {
        _steps.SetPicking(picking);
        ShowPicking();
    }

    private void ShowPicking()
    {
        Compare.IsChecked = _steps.Picking;
        Heading.Text = _steps.Picking
            ? UiStrings.Format(UiStrings.Get("IndexChoosePair"), _steps.Picks.Count) : UiStrings.Get("SelectionGrid");
        foreach (var item in _items)
            item.Pick = _steps.Picks.IndexOf(item.Path) + 1;
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SelectionIndexItem item && IsOpen)
            Choose(item, PreviewKeyboardRouter.IsVirtualKeyDown(VirtualKey.Control));
    }

    private void Choose(SelectionIndexItem item, bool pick)
    {
        if (!pick && !_steps.Picking)
        {
            _ = ShowAsync(item.Path);
            return;
        }
        if (Compare.Visibility != Visibility.Visible || !ShellNavigationController.IsImagePath(item.Path))
            return;
        bool pair = _steps.Pick(item.Path);
        ShowPicking();
        if (pair)
            _ = CompareAsync(_steps.Picks[0], _steps.Picks[1]);
    }

    private async Task CompareAsync(string left, string right)
    {
        await ShowAsync(left);
        _compare.CompareWith(left, right);
    }

    private void OnTileDrag(UIElement sender, DragStartingEventArgs args)
        => _transfer.Start(args, sender is FrameworkElement { DataContext: SelectionIndexItem item }
            && _items.Contains(item) && _transfer.Capture(item.Path) is { } offer ? _transfer.Prepare(offer) : null);

    private void OnTileDropped(UIElement sender, DropCompletedEventArgs args) => _transfer.Ended(args.DropResult);

    // A recycled tile gives its picture back and its place in the queue away.
    private void OnContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (_pending.Remove(args.ItemContainer, out var previous))
            previous.Cancel();
        if (args.Item is not SelectionIndexItem item)
            return;
        if (!args.InRecycleQueue)
        {
            item.Tile = args.ItemContainer;
            if (IsOpen)
                _ = LoadAsync(args.ItemContainer, item);
        }
        else if (ReferenceEquals(item.Tile, args.ItemContainer))
        {
            item.Tile = null;
            item.Picture = null;
            item.Complete = false;
        }
    }

    /// <summary>
    /// Finishes the tiles in view, and reads those again whose file has changed. Call it when the user comes
    /// back, as another program may have been at work meanwhile.
    /// </summary>
    public void Refresh()
    {
        if (!IsOpen || Files.ItemsPanelRoot is not { } panel)
            return;
        foreach (var container in panel.Children.OfType<SelectorItem>())
            if (container.Content is SelectionIndexItem item && !_pending.ContainsKey(container))
                _ = LoadAsync(container, item);
    }

    private void StopLoading()
    {
        foreach (var work in _pending.Values.ToArray())
            work.Cancel();
        _pending.Clear();
    }

    private async Task LoadAsync(SelectorItem container, SelectionIndexItem item)
    {
        using var work = new CancellationTokenSource();
        _pending[container] = work;
        try
        {
            await _readers.WaitAsync(work.Token);
            try { await ReadAsync(item, work.Token); }
            finally { _readers.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagLog.Write("App", $"index tile failed: {ex.HResult:X8}"); }
        finally
        {
            if (_pending.GetValueOrDefault(container) == work)
                _pending.Remove(container);
        }
    }

    private async Task ReadAsync(SelectionIndexItem item, CancellationToken token)
    {
        var files = await ThumbnailFileSnapshots.ReadAsync([item.Path], token);
        token.ThrowIfCancellationRequested();
        if (!files.TryGetValue(item.Path, out var file) || !file.IsLocal)
        {
            // A file that is only online keeps its symbol. Reading it would download it.
            item.Forget();
            if (!item.IsFolder && await Task.Run(() => Directory.Exists(item.Path), token) && !token.IsCancellationRequested)
                item.ShowFolder();
            return;
        }
        item.Follow(file);
        if (item.Complete)
            return;
        var tile = await _tiles.LoadAsync(file, token);
        token.ThrowIfCancellationRequested();
        item.Picture = tile?.Picture;
        if (item.Dimensions.Length == 0 && await _tiles.MeasureAsync(file, token) is { } size && !token.IsCancellationRequested)
            item.Dimensions = UiStrings.Format(UiStrings.Get("ImageMetadataDimensionsFormat"), size.Width, size.Height);
        // A file without a picture may only have been in use, so the next look tries it again.
        item.Complete = tile is not null && !token.IsCancellationRequested;
    }
}
