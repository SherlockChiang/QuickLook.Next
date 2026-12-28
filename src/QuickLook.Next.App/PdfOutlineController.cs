using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using QuickLook.Next.Core;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>The table of contents beside the pages of a PDF.</summary>
internal sealed class PdfOutlineController
{
    private const double PanelWidth = 240;
    private const double OffsetTolerance = 2;
    // Scrolling to a chosen title is over after this time.
    private const long ScrollTime = 700;

    private readonly PdfDocumentSource _document;
    private readonly PdfPreviewPresenter _presenter;
    private readonly PdfOutlineList _list;
    private readonly PdfSidePanel _side;
    private readonly ToggleButton _button;
    private readonly Action<string> _showStatus;
    private PdfOutlineTree? _tree;
    // Two titles may be in view at once, so the chosen one stays marked until someone scrolls on.
    private (int Item, double Offset, long Time)? _chosen;
    private bool _isKnown;
    private bool _isAsking;
    private int _version;

    public PdfOutlineController(
        PdfDocumentSource document, PdfPreviewPresenter presenter, PdfSidePanel side, PdfOutlineList list,
        ToggleButton button, Action<string> showStatus)
    {
        (_document, _presenter, _side, _list, _button, _showStatus) = (document, presenter, side, list, button, showStatus);
        side.Add(PdfSideView.Outline, list, button, PanelWidth, () => _tree is not null || !_isKnown);
        document.Opened += OnOpened;
        presenter.ViewUpdated += FollowView;
        list.Chosen += GoTo;
        list.CloseRequested += side.Close;
        button.Click += (_, _) => Toggle();
    }

    private bool IsOpen => _side.Open == PdfSideView.Outline;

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
        _side.Arrange();
    }

    private async void Toggle()
    {
        if (IsOpen && (_tree is not null || !_isKnown))
        {
            _side.Close();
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
            _side.Arrange();
            return;
        }
        _side.Show(PdfSideView.Outline);
        FollowView();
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
        _side.Arrange();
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
        if (!IsOpen || !_presenter.IsVisible)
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
        _side.Arrange();
    }
}
