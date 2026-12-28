using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QuickLook.Next.Core;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>Draws a page small enough for this many pixels. Null when the page cannot be drawn.</summary>
internal delegate Task<NativeRasterImage?> PdfThumbnailSource(
    string requestId, int page, int maxWidth, int maxHeight, CancellationToken cancellationToken);

/// <summary>The pages of a PDF as small pictures beside it. Nothing is drawn while the list is closed.</summary>
internal sealed class PdfThumbnailController
{
    private const double PanelWidth = 184;
    private const double MaxWidth = 132;
    private const double MaxHeight = 188;

    private readonly PdfPreviewPresenter _presenter;
    private readonly PdfSidePanel _side;
    private readonly PdfPageList _list;
    private readonly ToggleButton _button;
    private readonly Func<string, bool> _canDraw;
    private readonly PdfThumbnailSource _source;
    private readonly PdfThumbnailLoader<ImageSource> _loader;
    private PdfPageRow[]? _rows;
    private int? _pageCount;
    private double _scale;

    public PdfThumbnailController(
        PdfPreviewPresenter presenter, PdfSidePanel side, PdfPageList list, ToggleButton button,
        Func<string, bool> canDraw, PdfThumbnailSource source)
    {
        (_presenter, _side, _list, _button, _canDraw, _source) = (presenter, side, list, button, canDraw, source);
        _loader = new PdfThumbnailLoader<ImageSource>(DrawAsync, (page, picture) => _rows![page].Picture = picture, () => list.View);
        side.Add(PdfSideView.Pages, list, button, PanelWidth, () => _pageCount is null or > 1);
        presenter.Opening += OnOpening;
        presenter.ViewUpdated += Follow;
        list.Chosen += page => presenter.GoToPage(page);
        list.CloseRequested += side.Close;
        list.Placed += OnPlaced;
        button.Click += (_, _) => Toggle();
    }

    public bool TryHandleKey(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
    {
        if (key != VirtualKey.P || controlDown || shiftDown || !_presenter.IsVisible || _pageCount is not > 1)
            return false;
        if (!repeat)
            Toggle();
        return true;
    }

    /// <summary>Another file is shown.</summary>
    public void End()
    {
        _loader.End();
        (_rows, _pageCount) = (null, null);
        _button.Visibility = Visibility.Collapsed;
        _list.Show([]);
        _side.Arrange();
    }

    private void Toggle()
    {
        _side.Show(_side.Open == PdfSideView.Pages ? PdfSideView.None : PdfSideView.Pages);
        Follow();
    }

    // The room beside the pages counts for the size of the window.
    private void OnOpening()
    {
        _pageCount = _presenter.RequestId is { } requestId && _canDraw(requestId) ? _presenter.PageCount : 0;
        _button.Visibility = _pageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        _side.Arrange();
    }

    private void Follow()
    {
        if (_side.Open != PdfSideView.Pages || !_presenter.IsVisible || _pageCount is not > 1)
            return;
        double scale = _list.XamlRoot?.RasterizationScale is > 0 and var value ? value : 1;
        if (_rows is null)
            MakeRows(scale);
        else if (scale != _scale)
            _loader.Redraw();
        _scale = scale;
        _list.Select(_presenter.CurrentPageIndex);
        // The page that is read comes before the pictures of all others.
        if (_presenter.HasShownPage)
            _loader.Update();
    }

    private void MakeRows(double scale)
    {
        _loader.Begin();
        _rows = new PdfPageRow[_presenter.PageCount];
        for (int page = 0; page < _rows.Length; page++)
        {
            var (width, height) = _presenter.PageSize(page);
            // Whole pixels, so that a picture is shown without resampling.
            var pixels = PdfRenderBudget.FitThumbnail(width, height, Pixels(MaxWidth, scale), Pixels(MaxHeight, scale));
            _rows[page] = new PdfPageRow(page, _rows.Length, pixels.Width / scale, pixels.Height / scale);
        }
        _list.Show(_rows);
    }

    private void OnPlaced(int page, bool isPlaced)
    {
        if (!isPlaced)
        {
            _loader.Release(page);
            return;
        }
        _loader.Want(page);
        if (_side.Open == PdfSideView.Pages && _presenter.HasShownPage)
            _loader.Update();
    }

    private async Task<ImageSource?> DrawAsync(int page, CancellationToken cancellationToken)
    {
        // Goes on when the list is opened again.
        if (_side.Open != PdfSideView.Pages || _presenter.RequestId is not { } requestId)
            throw new OperationCanceledException();
        if (await _source(requestId, page, Pixels(MaxWidth, _scale), Pixels(MaxHeight, _scale), cancellationToken) is not { } raster)
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        var bitmap = new WriteableBitmap(raster.Width, raster.Height);
        raster.Bgra.CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
        return bitmap;
    }

    private static int Pixels(double length, double scale)
        => Math.Clamp((int)Math.Round(length * scale), 1, PdfRenderBudget.MaxThumbnailEdge);
}
