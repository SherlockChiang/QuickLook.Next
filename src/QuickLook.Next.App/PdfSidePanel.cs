using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace QuickLook.Next.App;

internal enum PdfSideView { None, Pages, Outline }

/// <summary>
/// The panel beside the pages of a PDF, which shows one of its lists. Once opened it stays for the next
/// PDF, like the chosen tab beside images, until the preview is closed.
/// </summary>
internal sealed class PdfSidePanel
{
    private const double MaxShare = 0.4;
    private const double Gap = 8;
    // A button that opens a list, with its spacing.
    private const double ButtonWidth = 46;

    private sealed record Entry(FrameworkElement List, ToggleButton Button, double Width, Func<bool> TakesRoom);

    private readonly Dictionary<PdfSideView, Entry> _lists = [];
    private readonly PdfPreviewPresenter _presenter;
    private readonly FrameworkElement _panel;
    private readonly FrameworkElement _host;
    private readonly FrameworkElement _viewer;
    private readonly FrameworkElement _pager;
    private readonly PreviewPagerBar _pagerBar;
    private readonly Thickness _viewerMargin;
    private readonly Thickness _pagerMargin;
    private double _searchHeight;

    /// <param name="panel">The surface with the lists.</param>
    /// <param name="host">What the panel, the pages and the pager bar are in.</param>
    public PdfSidePanel(
        PdfPreviewPresenter presenter, FrameworkElement panel, FrameworkElement host, FrameworkElement viewer,
        FrameworkElement pager, PreviewPagerBar pagerBar)
    {
        (_presenter, _panel, _host, _viewer, _pager, _pagerBar) = (presenter, panel, host, viewer, pager, pagerBar);
        (_viewerMargin, _pagerMargin) = (viewer.Margin, pager.Margin);
        host.SizeChanged += (_, _) => Arrange();
        viewer.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Arrange());
    }

    public PdfSideView Open { get; private set; }

    /// <param name="takesRoom">
    /// Whether the document has something for this list. As long as that is not known, the panel stays
    /// where it is.
    /// </param>
    public void Add(PdfSideView view, FrameworkElement list, ToggleButton button, double width, Func<bool> takesRoom)
        => _lists.Add(view, new Entry(list, button, width, takesRoom));

    public void Show(PdfSideView view)
    {
        Open = view;
        Arrange();
    }

    /// <summary>The preview was closed, or the reader closed the list.</summary>
    public void Close() => Show(PdfSideView.None);

    // Keep the first line of the first page reachable even when there is no room to
    // scroll it down from under the search controls.
    public void ReserveSearchHeight(double height)
    {
        if (_searchHeight == height)
            return;
        _searchHeight = height;
        Arrange();
    }

    public void Arrange()
    {
        Entry? open = _lists.GetValueOrDefault(Open);
        bool takesRoom = open?.TakesRoom() == true;
        bool isShown = takesRoom && _viewer.Visibility == Visibility.Visible;
        if (open is not null)
            _panel.Width = Math.Min(open.Width, _host.ActualWidth * MaxShare);
        double room = takesRoom ? _panel.Width + Gap : 0;
        foreach (Entry entry in _lists.Values)
        {
            entry.List.Visibility = entry == open ? Visibility.Visible : Visibility.Collapsed;
            entry.Button.IsChecked = isShown && entry == open;
        }
        _panel.Visibility = isShown ? Visibility.Visible : Visibility.Collapsed;
        _presenter.SideRoom = room;
        _viewer.Margin = new Thickness(_viewerMargin.Left + room, _viewerMargin.Top + _searchHeight,
            _viewerMargin.Right, _viewerMargin.Bottom);
        // Other pages have the same bar.
        _pager.Margin = Shift(_pagerMargin, isShown ? room : 0);
        _pagerBar.Room = _host.ActualWidth - _viewerMargin.Right - _pager.Margin.Left
            - _lists.Values.Count(entry => entry.Button.Visibility == Visibility.Visible) * ButtonWidth;
    }

    private static Thickness Shift(Thickness margin, double room)
        => new(margin.Left + room, margin.Top, margin.Right, margin.Bottom);
}
