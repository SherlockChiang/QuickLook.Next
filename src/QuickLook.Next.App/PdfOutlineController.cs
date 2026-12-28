using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using QuickLook.Next.Core;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>
/// The table of contents beside the pages of a PDF. Once opened it stays for the next PDF, like the
/// chosen tab beside images, until the preview is closed.
/// </summary>
internal sealed class PdfOutlineController
{
    private const double PanelWidth = 240;
    private const double MaxPanelShare = 0.4;
    private const double PanelGap = 8;
    // The button that opens the panel, with its spacing.
    private const double ButtonWidth = 46;
    private const double OffsetTolerance = 2;
    // Scrolling to a chosen title is over after this time.
    private const long ScrollTime = 700;

    private readonly PdfDocumentSource _document;
    private readonly PdfPreviewPresenter _presenter;
    private readonly PdfOutlineList _list;
    private readonly FrameworkElement _panel;
    private readonly ToggleButton _button;
    private readonly FrameworkElement _host;
    private readonly FrameworkElement _viewer;
    private readonly FrameworkElement _pager;
    private readonly PreviewPagerBar _pagerBar;
    private readonly Action<string> _showStatus;
    private readonly Thickness _viewerMargin;
    private readonly Thickness _pagerMargin;
    private PdfOutlineTree? _tree;
    // Two titles may be in view at once, so the chosen one stays marked until someone scrolls on.
    private (int Item, double Offset, long Time)? _chosen;
    private bool _isOpen;
    private bool _isKnown;
    private bool _isAsking;
    private int _version;

    /// <param name="panel">The surface with the list.</param>
    /// <param name="host">What the panel, the pages and the pager bar are in.</param>
    public PdfOutlineController(
        PdfDocumentSource document, PdfPreviewPresenter presenter, PdfOutlineList list, FrameworkElement panel,
        ToggleButton button, FrameworkElement host, FrameworkElement viewer, FrameworkElement pager,
        PreviewPagerBar pagerBar, Action<string> showStatus)
    {
        (_document, _presenter, _list, _panel, _button) = (document, presenter, list, panel, button);
        (_host, _viewer, _pager, _pagerBar, _showStatus) = (host, viewer, pager, pagerBar, showStatus);
        (_viewerMargin, _pagerMargin) = (viewer.Margin, pager.Margin);
        document.Opened += OnOpened;
        presenter.ViewUpdated += FollowView;
        list.Chosen += GoTo;
        list.CloseRequested += Close;
        button.Click += (_, _) => Toggle();
        host.SizeChanged += (_, _) => Arrange();
        viewer.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Arrange());
    }

    public bool TryHandleKey(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
    {
        if (key != VirtualKey.O || controlDown || shiftDown || !_presenter.IsVisible)
            return false;
        if (!repeat)
            Toggle();
        return true;
    }

    /// <summary>Another file is shown. The panel stays where it is until that is known to need none.</summary>
    public void End()
    {
        _version++;
        (_tree, _chosen, _isKnown, _isAsking) = (null, null, false, false);
        _button.Visibility = Visibility.Collapsed;
        _list.Show(null, null);
        Arrange();
    }

    /// <summary>The preview was closed.</summary>
    public void Reset()
    {
        _isOpen = false;
        Arrange();
    }

    private async void Toggle()
    {
        if (_isOpen && (_tree is not null || !_isKnown))
        {
            Close();
            return;
        }
        int version = _version;
        // Tells about the titles before it returns.
        await _document.OpenAsync();
        if (version != _version)
            return;
        if (_tree is null)
        {
            _showStatus(UiStrings.Get("PdfOutlineNone"));
            Arrange();
            return;
        }
        _isOpen = true;
        Arrange();
        FollowView();
    }

    private void Close()
    {
        _isOpen = false;
        Arrange();
    }

    private void OnOpened(PdfDocumentInfo info)
    {
        _isKnown = true;
        if (info.Outline.Length > 0)
        {
            _tree = new PdfOutlineTree(info.Outline);
            _list.Show(_tree, info.IsOutlineTruncated ? info.Outline.Length : null);
            _button.Visibility = Visibility.Visible;
        }
        Arrange();
        FollowView();
    }

    private void GoTo(int item)
    {
        if (_tree is null)
            return;
        PdfOutlineItem title = _tree[item];
        if (title.PageIndex is not { } page)
            _list.Toggle(item);
        else if (_presenter.GoToPlace(page, title.Top ?? 0) is { } offset)
            _chosen = (item, offset, Environment.TickCount64);
    }

    private void FollowView()
    {
        if (!_isOpen || !_presenter.IsVisible)
            return;
        if (!_isKnown)
        {
            Ask();
            return;
        }
        if (_tree is null || _presenter.PageCount == 0)
            return;
        if (_chosen is { } chosen)
        {
            if (Math.Abs(_presenter.Offset - chosen.Offset) <= OffsetTolerance
                || Environment.TickCount64 - chosen.Time < ScrollTime)
            {
                return;
            }
            _chosen = null;
        }
        (int page, double top) = _presenter.ReadingPlace();
        _list.Select(_tree.RowAt(page, top));
    }

    private async void Ask()
    {
        if (_isAsking)
            return;
        _isAsking = true;
        int version = _version;
        await _document.OpenAsync();
        if (version != _version)
            return;
        _isKnown = true;
        Arrange();
    }

    private void Arrange()
    {
        bool takesRoom = _isOpen && (_tree is not null || !_isKnown);
        bool isShown = takesRoom && _viewer.Visibility == Visibility.Visible;
        double width = Math.Min(PanelWidth, _host.ActualWidth * MaxPanelShare);
        double room = takesRoom ? width + PanelGap : 0;
        _panel.Width = width;
        _panel.Visibility = isShown ? Visibility.Visible : Visibility.Collapsed;
        _button.IsChecked = isShown;
        _presenter.SideRoom = room;
        _viewer.Margin = Shift(_viewerMargin, room);
        // Other pages have the same bar.
        _pager.Margin = Shift(_pagerMargin, isShown ? room : 0);
        _pagerBar.Room = _host.ActualWidth - _viewerMargin.Right - _pager.Margin.Left
            - (_button.Visibility == Visibility.Visible ? ButtonWidth : 0);
    }

    private static Thickness Shift(Thickness margin, double room)
        => new(margin.Left + room, margin.Top, margin.Right, margin.Bottom);
}
