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
    public SelectionIndex Index { private get; set; } = null!;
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
        Index.Follow(_paths);
        // One item leaves the other images of the folder in the filmstrip.
        _thumbnails!.Selection = _session!.StaysInSelection ? _paths : [];
        _index = Array.FindIndex(_paths, p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Visibility = _index >= 0 && !_layout!.IsFullscreen ? Visibility.Visible : Visibility.Collapsed;
        if (_index < 0)
            return;
        PlaySlides.Visibility = _session.StaysInSelection && SelectionSlideshow.CanOffer(_paths, path) ? Visibility.Visible : Visibility.Collapsed;
        Previous.IsEnabled = Next.IsEnabled = _paths.Length > 1;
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
        Follow(_session!.ActivePath);
        _layout!.GrowBy(RowHeight - before);
    }

    public bool Dismiss() => Index.Dismiss();

    public bool TryToggleIndex()
    {
        if (Dismiss())
            return true;
        if (_index < 0 || _navigation is not { BrowsingSelection: true } || _layout!.IsFullscreen)
            return false;
        Index.Open(_index);
        return true;
    }

    private void OnBrowse(object sender, RoutedEventArgs e) => TryToggleIndex();

    private static void Label(Button button, string text)
    {
        AutomationProperties.SetName(button, text);
        ToolTipService.SetToolTip(button, text);
    }

    private void PlaySlidesClick(object sender, RoutedEventArgs e)
    {
        Dismiss();
        SlideshowRequested?.Invoke();
    }
    private void PreviousClick(object sender, RoutedEventArgs e) => _ = _navigation?.NavigateAsync(-1, imagesOnly: false);
    private void NextClick(object sender, RoutedEventArgs e) => _ = _navigation?.NavigateAsync(1, imagesOnly: false);
}
