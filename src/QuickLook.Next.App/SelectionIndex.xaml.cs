using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Core;
using System.IO;
using Windows.System;

namespace QuickLook.Next.App;

internal sealed partial class SelectionIndex : UserControl
{
    private readonly Dictionary<SelectorItem, CancellationTokenSource> _pending = [];
    private readonly SemaphoreSlim _worker = new(1, 1);
    private string[] _selection = [];
    private ImageFilmstripItem[] _items = [];
    private ImageSidecarController _thumbnails = null!;
    private ShellNavigationController _navigation = null!;
    private ImageCompareController _compare = null!;
    private PreviewFileTransfer _transfer = null!;
    private bool _choosingPair;
    private double _offset;
    public bool ReturnOnEscape { get; private set; }
    public bool IsOpen => Visibility == Visibility.Visible;

    public SelectionIndex()
    {
        InitializeComponent();
        Heading.Text = UiStrings.Get("SelectionGrid");
        AutomationProperties.SetName(Files, Heading.Text);
        Label(TileSize, "IndexTileSize");
        Label(CloseIndex, "CloseIndex");
        Label(Compare, "IndexCompare");
        TileSize.ValueChanged += (_, _) => ArrangeTiles();
        Files.SizeChanged += (_, _) => ArrangeTiles();
        Files.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
    }

    private static void Label(FrameworkElement element, string key)
    {
        string text = UiStrings.Get(key);
        AutomationProperties.SetName(element, text);
        ToolTipService.SetToolTip(element, text);
    }

    public void Attach(ImageSidecarController thumbnails, ShellNavigationController navigation,
        ImageCompareController compare, PreviewFileTransfer transfer)
        => (_thumbnails, _navigation, _compare, _transfer) = (thumbnails, navigation, compare, transfer);

    public void Follow(string[] paths)
    {
        Dismiss();
        if (ReferenceEquals(_selection, paths))
            return;
        _selection = paths;
        _offset = 0;
        ReturnOnEscape = false;
        _items = [];
        Files.ItemsSource = null;
    }

    public void Open(int index)
    {
        if (index < 0 || index >= _selection.Length || !_navigation.BrowsingSelection)
            return;
        ReturnOnEscape = false;
        Visibility = Visibility.Visible;
        _choosingPair = false;
        Heading.Text = UiStrings.Get("SelectionGrid");
        Compare.Visibility = _compare.IsAvailable && _selection.Count(ShellNavigationController.IsImagePath) >= 2
            ? Visibility.Visible : Visibility.Collapsed;
        if (_items.Length == 0)
        {
            _items = _selection.Select(path => new ImageFilmstripItem
            {
                Path = path,
                Name = Path.GetFileName(path) is { Length: > 0 } name ? name : path,
            }).ToArray();
        }
        Files.ItemsSource = _items;
        Files.SelectedIndex = index;
        Files.UpdateLayout();
        ArrangeTiles();
        if (Files.ItemsPanelRoot is { } panel)
            Scroller(panel)?.ChangeView(null, _offset, null, disableAnimation: true);
        Files.ScrollIntoView(_items[index]);
        Files.UpdateLayout();
        if (Files.ContainerFromIndex(index) is Control current)
            current.Focus(FocusState.Programmatic);
        else
            Files.Focus(FocusState.Programmatic);
    }

    private static ScrollViewer? Scroller(DependencyObject? child)
    {
        while (child is not null && child is not ScrollViewer)
            child = VisualTreeHelper.GetParent(child);
        return child as ScrollViewer;
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!PreviewKeyboardRouter.IsVirtualKeyDown(VirtualKey.Control))
            return;
        TileSize.Value = Math.Clamp(TileSize.Value + Math.Sign(e.GetCurrentPoint(Files).Properties.MouseWheelDelta) * 12,
            TileSize.Minimum, TileSize.Maximum);
        e.Handled = true;
    }

    private void ArrangeTiles()
    {
        if (Files.ItemsPanelRoot is not ItemsWrapGrid panel || Files.ActualWidth < 48)
            return;
        double available = Files.ActualWidth - 18;
        int columns = Math.Max(1, (int)(available / TileSize.Value));
        panel.ItemWidth = Math.Floor(available / columns);
        panel.ItemHeight = Math.Round(TileSize.Value * 0.68) + 56;
    }

    public bool Dismiss()
    {
        if (!IsOpen)
            return false;
        _offset = Scroller(Files.ItemsPanelRoot)?.VerticalOffset ?? 0;
        Visibility = Visibility.Collapsed;
        foreach (var work in _pending.Values.ToArray())
            work.Cancel();
        _pending.Clear();
        Files.ItemsSource = null;
        return true;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss();

    private void OnCompare(object sender, RoutedEventArgs e)
    {
        _choosingPair = !_choosingPair;
        Heading.Text = UiStrings.Get(_choosingPair ? "IndexChooseOther" : "SelectionGrid");
        Files.Focus(FocusState.Programmatic);
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ImageFilmstripItem item || !IsOpen)
            return;
        if (_choosingPair || PreviewKeyboardRouter.IsVirtualKeyDown(VirtualKey.Control))
        {
            if (_compare.CompareWith(item.Path))
                Dismiss();
            return;
        }
        Dismiss();
        ReturnOnEscape = true;
        _ = _navigation.SelectFileAsync(item.Path);
    }

    private void OnTileDrag(UIElement sender, DragStartingEventArgs args)
        => _transfer.Start(args, sender is FrameworkElement { DataContext: ImageFilmstripItem item }
            && Files.Items.Contains(item) && _transfer.Capture(item.Path) is { } offer ? _transfer.Prepare(offer) : null);

    private void OnTileDropped(UIElement sender, DropCompletedEventArgs args) => _transfer.Ended(args.DropResult);

    private async void OnContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var container = args.ItemContainer;
        if (_pending.Remove(container, out var previous))
            previous.Cancel();
        if (!IsOpen || args.InRecycleQueue || args.Item is not ImageFilmstripItem item || item.Thumbnail is not null)
            return;
        using var work = new CancellationTokenSource();
        _pending[container] = work;
        try
        {
            await _worker.WaitAsync(work.Token);
            try
            {
                var files = await ThumbnailFileSnapshots.ReadAsync([item.Path], work.Token);
                if (!files.TryGetValue(item.Path, out var file) || !file.IsLocal || work.IsCancellationRequested)
                    return;
                item.Detail = string.Join(" · ", new[] { item.Kind, PreviewMetadataFormatter.FormatBytes(file.Length) }
                    .Where(value => value.Length > 0));
                var image = await _thumbnails.SelectionThumbnailAsync(file, work.Token);
                if (!work.IsCancellationRequested)
                    item.Thumbnail = image;
            }
            finally { _worker.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagLog.Write("App", $"index tile failed: {ex.HResult:X8}"); }
        finally
        {
            if (_pending.GetValueOrDefault(container) == work)
                _pending.Remove(container);
        }
    }
}
