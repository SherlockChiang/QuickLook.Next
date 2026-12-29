using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Core;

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
    private SelectionIndex _grid = null!;

    public event Action? SlideshowRequested;

    public SelectionBar()
    {
        InitializeComponent();
        Label(PlaySlides, UiStrings.Get("SlideshowStart"));
        Label(Previous, UiStrings.Get("SelectionPrevious"));
        Label(Next, UiStrings.Get("SelectionNext"));
    }

    public void Attach(
        PreviewSession session, PreviewWindowLayout layout,
        ShellNavigationController navigation, ImageSidecarController thumbnails, SelectionIndex grid)
    {
        (_session, _layout, _navigation, _thumbnails, _grid) = (session, layout, navigation, thumbnails, grid);
        grid.OpenChanged += OnGridChanged;
        layout.FullscreenChanged += _ => Follow(session.ActivePath);
    }

    /// <summary>What the bar takes from the height of the window. It is not laid out yet when it first appears.</summary>
    public double RowHeight => Visibility == Visibility.Visible ? Math.Max(MinRowHeight, ActualHeight) : 0;

    /// <summary>Shows the place of a file in the current selection, or nothing for a file on its own.</summary>
    public void Follow(string? path)
    {
        _paths = path is null ? [] : _session!.Selection;
        _grid.Follow(_paths);
        // One item leaves the other images of the folder in the filmstrip.
        _thumbnails!.Selection = _session!.StaysInSelection ? _paths : [];
        _index = Array.FindIndex(_paths, p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Visibility = _index >= 0 && !_layout!.IsFullscreen ? Visibility.Visible : Visibility.Collapsed;
        if (_index < 0)
            return;
        OnGridChanged();
        Counter.Text = UiStrings.Format(
            UiStrings.Get(_session.Coverage switch
            {
                SelectionCoverage.Partial => "SelectionPartial",
                SelectionCoverage.SameName => "SelectionSameName",
                SelectionCoverage.OneOf => "SelectionOneOf",
                _ => "SelectionCount",
            }), _index + 1, _paths.Length);
        AutomationProperties.SetName(Browse, $"{UiStrings.Get("SelectionGrid")} {Counter.Text}");
        string hint = _session.Coverage is SelectionCoverage.SameName or SelectionCoverage.OneOf
            ? UiStrings.Get("SelectionSameNameHint") : "";
        AutomationProperties.SetHelpText(Browse, hint);
        ToolTipService.SetToolTip(Browse, hint.Length > 0 ? hint : UiStrings.Get("SelectionGrid") + " (Ctrl+Enter)");
    }

    /// <summary>The selection changed around the shown file, which keeps its place and its size.</summary>
    public void FollowSelection()
    {
        double before = RowHeight;
        bool open = _grid.IsOpen;
        Follow(_session!.ActivePath);
        _layout!.GrowBy(RowHeight - before);
        // Files were added in Explorer while the grid was open. It goes on with all of them.
        if (open && CanOpenGrid)
            _grid.Open(_index);
    }

    private bool CanOpenGrid
        => _index >= 0 && _navigation is { BrowsingSelection: true } && !_layout!.IsFullscreen;

    public bool TryToggleGrid()
    {
        if (_grid.Dismiss())
            return true;
        if (!CanOpenGrid)
            return false;
        _grid.Open(_index);
        return _grid.IsOpen;
    }

    /// <summary>Escape in a file that was opened from the grid.</summary>
    public bool TryReturnToGrid() => CanOpenGrid && _grid.TryLeadBack(_index);

    private void OnGridChanged()
    {
        bool open = _grid.IsOpen;
        // The grid has a marked file of its own. Moving the hidden preview would only close it.
        Previous.Visibility = Next.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        Previous.IsEnabled = Next.IsEnabled = _paths.Length > 1;
        string? first = open ? _grid.FirstSlide : _session!.ActivePath;
        PlaySlides.Visibility = _session!.StaysInSelection && SelectionSlideshow.CanOffer(_paths, first)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBrowse(object sender, RoutedEventArgs e) => TryToggleGrid();

    private static void Label(Button button, string text)
    {
        AutomationProperties.SetName(button, text);
        ToolTipService.SetToolTip(button, text);
    }

    private async void PlaySlidesClick(object sender, RoutedEventArgs e)
    {
        if (_grid.IsOpen)
        {
            if (_grid.FirstSlide is not { } first)
                return;
            await _grid.ShowAsync(first);
            if (_navigation?.IsShown(first) != true)
                return;
        }
        SlideshowRequested?.Invoke();
    }

    private void PreviousClick(object sender, RoutedEventArgs e) => _ = _navigation?.NavigateAsync(-1, imagesOnly: false);
    private void NextClick(object sender, RoutedEventArgs e) => _ = _navigation?.NavigateAsync(1, imagesOnly: false);
}
