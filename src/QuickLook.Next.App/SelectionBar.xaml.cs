using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Core;
using System.IO;

namespace QuickLook.Next.App;

/// <summary>File navigation is independent of document pages, playback controls and the image strip.</summary>
internal sealed partial class SelectionBar : UserControl
{
    private ShellNavigationController? _navigation;
    private ImageSidecarController? _thumbnails;
    private string[] _paths = [];
    private int _index;
    private CancellationTokenSource? _loading;
    private readonly HashSet<string> _requested = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _workers = new(2);

    public SelectionBar()
    {
        InitializeComponent();
        Label(Previous, UiStrings.Get("SelectionPrevious"));
        Label(Next, UiStrings.Get("SelectionNext"));
        ToolTipService.SetToolTip(Browse, UiStrings.Get("SelectionGrid"));
        AutomationProperties.SetName(Files, UiStrings.Get("SelectionGrid"));
    }

    public void Attach(ShellNavigationController navigation, ImageSidecarController thumbnails)
        => (_navigation, _thumbnails) = (navigation, thumbnails);

    public void Update(string[] paths, string? current, bool partial, bool fullscreen)
    {
        Dismiss();
        _paths = paths;
        _index = Array.FindIndex(paths, p => string.Equals(p, current, StringComparison.OrdinalIgnoreCase));
        Visibility = _index >= 0 && !fullscreen ? Visibility.Visible : Visibility.Collapsed;
        if (_index < 0)
            return;
        Previous.IsEnabled = Next.IsEnabled = paths.Length > 1;
        Counter.Text = UiStrings.Format(UiStrings.Get(partial ? "SelectionPartial" : "SelectionCount"), _index + 1, paths.Length);
        AutomationProperties.SetName(Browse, $"{UiStrings.Get("SelectionGrid")} {Counter.Text}");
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
