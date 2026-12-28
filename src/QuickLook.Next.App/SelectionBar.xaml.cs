using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Core;
using System.IO;

namespace QuickLook.Next.App;

/// <summary>File navigation is independent of document pages, playback controls and the image strip.</summary>
internal sealed partial class SelectionBar : UserControl
{
    private const double MinRowHeight = 34;

    private PreviewSession? _session;
    private PreviewWindowLayout? _layout;
    private ShellNavigationController? _navigation;
    private ImageSidecarController? _thumbnails;
    private string[] _paths = [];
    private int _index;
    private CancellationTokenSource? _loading;
    private readonly HashSet<string> _requested = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _workers = new(2);

    public PreviewFileTransfer Transfer { private get; set; } = null!;
    public event Action? SlideshowRequested;

    private void OnTileDrag(UIElement sender, DragStartingEventArgs args)
        => Transfer.Start(args, sender is FrameworkElement { DataContext: ImageFilmstripItem item }
            && Files.Items.Contains(item) ? Transfer.Capture(item.Path) : null, ownVisual: true);

    private void OnTileDropped(UIElement sender, DropCompletedEventArgs args)
    {
        Transfer.FinishDrag();
        Transfer.Ended(args.DropResult);
    }

    public SelectionBar()
    {
        InitializeComponent();
        Label(PlaySlides, UiStrings.Get("SlideshowStart"));
        Label(Previous, UiStrings.Get("SelectionPrevious"));
        Label(Next, UiStrings.Get("SelectionNext"));
        ToolTipService.SetToolTip(Browse, UiStrings.Get("SelectionGrid"));
        AutomationProperties.SetName(Files, UiStrings.Get("SelectionGrid"));
    }

    public void Attach(
        PreviewSession session, PreviewWindowLayout layout,
        ShellNavigationController navigation, ImageSidecarController thumbnails)
    {
        (_session, _layout, _navigation, _thumbnails) = (session, layout, navigation, thumbnails);
        layout.FullscreenChanged += _ => Follow(session.ActivePath);
    }

    /// <summary>What the bar takes from the height of the window. It is not laid out yet when it first appears.</summary>
    public double RowHeight => Visibility == Visibility.Visible ? Math.Max(MinRowHeight, ActualHeight) : 0;

    /// <summary>Shows the place of a file in the current selection, or nothing for a file on its own.</summary>
    public void Follow(string? path)
    {
        Dismiss();
        _paths = path is null ? [] : _session!.Selection;
        _thumbnails!.Selection = _paths;
        _index = Array.FindIndex(_paths, p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Visibility = _index >= 0 && !_layout!.IsFullscreen ? Visibility.Visible : Visibility.Collapsed;
        if (_index < 0)
            return;
        PlaySlides.Visibility = SelectionSlideshow.CanOffer(_paths, path) ? Visibility.Visible : Visibility.Collapsed;
        Previous.IsEnabled = Next.IsEnabled = _paths.Length > 1;
        Counter.Text = UiStrings.Format(
            UiStrings.Get(_session!.PartialSelection ? "SelectionPartial" : "SelectionCount"), _index + 1, _paths.Length);
        AutomationProperties.SetName(Browse, $"{UiStrings.Get("SelectionGrid")} {Counter.Text}");
    }

    /// <summary>The selection changed around the shown file, which keeps its place and its size.</summary>
    public void FollowSelection()
    {
        double before = RowHeight;
        Follow(_session!.ActivePath);
        _layout!.GrowBy(RowHeight - before);
    }

    public bool Dismiss()
    {
        if (_loading is null)
            return false;
        IndexFlyout.Hide();
        StopLoading();
        return true;
    }

    private static void Label(Button button, string text)
    {
        AutomationProperties.SetName(button, text);
        ToolTipService.SetToolTip(button, text);
    }

    private void PlaySlidesClick(object sender, RoutedEventArgs e) => SlideshowRequested?.Invoke();
    private void PreviousClick(object sender, RoutedEventArgs e) => _ = _navigation?.NavigateAsync(-1, imagesOnly: false);
    private void NextClick(object sender, RoutedEventArgs e) => _ = _navigation?.NavigateAsync(1, imagesOnly: false);

    private void OnOpening(object sender, object e)
    {
        StopLoading();
        if (_index < 0 || _navigation is not { BrowsingSelection: true })
            return;
        _loading = new CancellationTokenSource();
        Files.Width = Math.Clamp(XamlRoot.Size.Width - 84, 136, 544);
        Files.MaxHeight = Math.Clamp(XamlRoot.Size.Height - 156, 108, 450);
        var items = _paths.Select(path => new ImageFilmstripItem
        {
            Path = path,
            Name = Path.GetFileName(path) is { Length: > 0 } name ? name : path,
        }).ToArray();
        Files.ItemsSource = items;
        Files.SelectedIndex = _index;
        Files.ScrollIntoView(items[_index]);
    }

    private void OnClosed(object sender, object e) => StopLoading();

    private void StopLoading()
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
        Files.ItemsSource = null;
        _requested.Clear();
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ImageFilmstripItem item)
        {
            IndexFlyout.Hide();
            _ = _navigation?.SelectFileAsync(item.Path);
        }
    }

    private void OnContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && _loading is not null && args.Item is ImageFilmstripItem item
            && _requested.Add(item.Path))
            _ = LoadAsync(item, _loading.Token);
    }

    private async Task LoadAsync(ImageFilmstripItem item, CancellationToken token)
    {
        try
        {
            await _workers.WaitAsync(token);
            try
            {
                var image = await _thumbnails!.SelectionThumbnailAsync(item.Path, token);
                if (!token.IsCancellationRequested)
                    item.Thumbnail = image;
            }
            finally { _workers.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagLog.Write("App", $"selection thumbnail unavailable: {ex.HResult:X8}"); }
    }
}
