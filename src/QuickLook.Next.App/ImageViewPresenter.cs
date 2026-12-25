using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace QuickLook.Next.App;

/// <summary>Zoom, pan, rotation and pointer input shared by still and animated image previews.</summary>
internal abstract class ImageViewPresenter : IImageInputTarget
{
    private readonly TextBlock _zoomText;
    private readonly RectangleGeometry _clip = new();
    private ImageViewSnapshot? _kept;
    private bool _isPanning;
    private Windows.Foundation.Point _panStart;
    private (double X, double Y) _panOrigin;

    protected ImageViewPresenter(Border previewRoot, TextBlock zoomText)
    {
        PreviewRoot = previewRoot;
        _zoomText = zoomText;
        previewRoot.Clip = _clip;
    }

    protected Border PreviewRoot { get; }
    protected ImageViewState View { get; } = new();
    protected abstract bool HasContent { get; }

    public Action<ImageZoomPreset>? ZoomPresetChanged { get; init; }
    /// <summary>Raised whenever a different part or scale of the image may be visible.</summary>
    public event Action? ViewChanged;
    /// <summary>Carry zoom and position over to the next image instead of fitting it.</summary>
    public bool KeepView { get; set; }
    public int QuarterTurns => View.QuarterTurns;

    protected abstract void ApplyLayout(ImageViewLayout layout);

    public void UpdateLayout()
    {
        if (!HasContent || !View.HasImage)
            return;
        SyncViewport();
        _clip.Rect = new Windows.Foundation.Rect(
            0, 0, Math.Max(1, PreviewRoot.ActualWidth), Math.Max(1, PreviewRoot.ActualHeight));
        ApplyLayout(View.Layout());
        UpdateZoomLabel();
        ViewChanged?.Invoke();
    }

    public void UpdateZoomLabel()
    {
        double scale = View.Scale;
        _zoomText.Text = View.IsFit ? UiStrings.FitZoom : $"{scale * 100:0}%";
        ZoomPresetChanged?.Invoke(RasterZoomPolicy.ResolveActivePreset(View.IsFit, scale));
    }

    public void ResetView()
    {
        View.Fit();
        UpdateLayout();
        UpdateZoomLabel();
    }

    public void Rotate(int quarterTurns)
    {
        if (!HasContent)
            return;
        View.Rotate(quarterTurns);
        UpdateLayout();
    }

    /// <summary>Call before the current image goes away; a preview without an image keeps the last view.</summary>
    protected void CaptureKeptView()
    {
        if (HasContent && View.HasImage)
            _kept = KeepView ? View.Capture() : null;
    }

    /// <summary>Start the next image unrotated, and fitted unless its view was kept.</summary>
    protected void BeginView()
    {
        View.ResetRotation();
        View.Fit();
        if (KeepView && _kept is { } kept)
            View.Restore(kept);
    }

    /// <summary>Closing the preview ends the comparison, so the next one opens fitted.</summary>
    public void ForgetKeptView() => _kept = null;

    public void ZoomBy(double factor) => Zoom(factor, null);

    /// <param name="zoom">Physical screen pixels per source pixel.</param>
    public void SetZoom(double zoom)
    {
        if (!HasContent)
            return;
        SyncViewport();
        View.SetScale(zoom);
        UpdateLayout();
    }

    public void SetActualSize() => SetZoom(1.0);

    public void PanBy(double x, double y)
    {
        if (!HasContent)
            return;
        var (panX, panY) = View.Pan;
        View.SetPan(panX + x, panY + y);
        UpdateLayout();
    }

    public void OnPointerPressed(PointerRoutedEventArgs e)
    {
        if (!CanInteract || !e.GetCurrentPoint(PreviewRoot).Properties.IsLeftButtonPressed)
            return;
        _isPanning = true;
        _panStart = e.GetCurrentPoint(PreviewRoot).Position;
        _panOrigin = View.Pan;
        PreviewRoot.CapturePointer(e.Pointer);
    }

    public void OnPointerMoved(PointerRoutedEventArgs e)
    {
        if (!_isPanning)
            return;
        var point = e.GetCurrentPoint(PreviewRoot).Position;
        View.SetPan(_panOrigin.X + (point.X - _panStart.X), _panOrigin.Y + (point.Y - _panStart.Y));
        UpdateLayout();
    }

    public void OnPointerReleased(PointerRoutedEventArgs e)
    {
        if (!_isPanning)
            return;
        _isPanning = false;
        PreviewRoot.ReleasePointerCapture(e.Pointer);
    }

    public void OnPointerCaptureLost() => _isPanning = false;

    public void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        if (!CanInteract)
            return;
        var point = e.GetCurrentPoint(PreviewRoot);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0)
            return;
        OnMouseWheel(delta, point.Position);
        e.Handled = true;
    }

    public void OnMouseWheel(int delta, Windows.Foundation.Point point)
    {
        if (delta != 0)
            Zoom(delta > 0 ? 1.15 : 1.0 / 1.15, point);
    }

    public void OnDoubleTapped(DoubleTappedRoutedEventArgs e)
    {
        if (!CanInteract)
            return;
        ResetView();
        e.Handled = true;
    }

    private bool CanInteract => HasContent && PreviewRoot.Visibility == Visibility.Visible;

    private void Zoom(double factor, Windows.Foundation.Point? point)
    {
        if (!HasContent)
            return;
        SyncViewport();
        View.ZoomBy(factor, point?.X, point?.Y);
        UpdateLayout();
    }

    private void SyncViewport()
        => View.SetViewport(
            PreviewRoot.ActualWidth, PreviewRoot.ActualHeight, PreviewRoot.XamlRoot?.RasterizationScale ?? 1.0);
}
