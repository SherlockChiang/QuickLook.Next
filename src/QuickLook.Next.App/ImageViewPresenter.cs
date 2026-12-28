using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Core;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>Zoom, pan, rotation and pointer input shared by still and animated image previews.</summary>
internal abstract class ImageViewPresenter : IImageInputTarget
{
    private readonly TextBlock _zoomText;
    private readonly ImageBackdrop _backdrop;
    private ImageBackdropKind _backdropKind;
    private ICompositionSurface? _backdropSurface;
    private readonly RectangleGeometry _clip = new();
    private ImageViewSnapshot? _kept;
    private bool _isPanning;
    private Windows.Foundation.Point _panStart;
    private (double X, double Y) _panOrigin;

    protected ImageViewPresenter(Border previewRoot, TextBlock zoomText)
    {
        PreviewRoot = previewRoot;
        _backdrop = new ImageBackdrop(previewRoot, PlaceBackdrop);
        _zoomText = zoomText;
        previewRoot.Clip = _clip;
    }

    protected Border PreviewRoot { get; }
    public ImageViewState View { get; } = new();
    public abstract bool HasContent { get; }
    public bool ShownWhole => CanInteract && !View.CanPan;

    public Action<ImageZoomPreset>? ZoomPresetChanged { get; init; }
    /// <summary>Raised whenever a different part or scale of the image may be visible.</summary>
    public event Action? ViewChanged;
    /// <summary>
    /// Raised after the user, and not a new image or another window size, moved the view. True means that
    /// Ctrl was held, which leaves the other image of a comparison where it is.
    /// </summary>
    public event Action<bool>? Moved;
    /// <summary>Whether the image has parts through which the background shows.</summary>
    public bool HasTransparency { get; private set; }
    /// <summary>Raised for every image that is shown or taken away.</summary>
    public event Action? TransparencyChanged;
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
        UpdateBackdrop();
        UpdateZoomLabel();
        ViewChanged?.Invoke();
    }

    /// <summary>Puts the background below the image, in the same place and with the same clip.</summary>
    protected abstract void PlaceBackdrop(SpriteVisual backdrop);

    /// <summary>Call after the image has changed, and before its layout.</summary>
    protected void SetTransparency(bool hasTransparency)
    {
        HasTransparency = hasTransparency;
        if (!hasTransparency)
            UpdateBackdrop();
        TransparencyChanged?.Invoke();
    }

    /// <summary>Shows it behind every transparent image from now on. Without one the window shows through.</summary>
    public void SetBackdrop(ImageBackdropKind kind, ICompositionSurface? surface)
    {
        (_backdropKind, _backdropSurface) = (kind, surface);
        UpdateBackdrop();
    }

    private void UpdateBackdrop()
        => _backdrop.Show(_backdropSurface, HasTransparency && HasContent && View.HasImage
            ? ImageBackgroundPolicy.Place(
                _backdropKind, View.Layout(), PreviewRoot.ActualWidth, PreviewRoot.ActualHeight,
                PreviewRoot.XamlRoot?.RasterizationScale ?? 1)
            : null);

    public void UpdateZoomLabel()
    {
        double scale = View.Scale;
        _zoomText.Text = View.IsFit ? UiStrings.FitZoom : $"{scale * 100:0}%";
        ZoomPresetChanged?.Invoke(RasterZoomPolicy.ResolveActivePreset(View.IsFit, scale));
    }

    public void ResetView()
    {
        FitView();
        Moved?.Invoke(false);
    }

    protected void FitView()
    {
        View.Fit();
        UpdateLayout();
        UpdateZoomLabel();
    }

    /// <summary>Brings another view in line with one the user moved.</summary>
    public void Follow(Action change)
    {
        if (!HasContent)
            return;
        SyncViewport();
        change();
        UpdateLayout();
    }

    public void Rotate(int quarterTurns)
    {
        if (!HasContent)
            return;
        View.Rotate(quarterTurns);
        ShowMove();
    }

    private void ShowMove(bool alone = false)
    {
        UpdateLayout();
        Moved?.Invoke(alone);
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

    public void ZoomBy(double factor) => Zoom(factor, null, alone: false);

    /// <param name="zoom">Physical screen pixels per source pixel.</param>
    public void SetZoom(double zoom)
    {
        if (!HasContent)
            return;
        SyncViewport();
        View.SetScale(zoom);
        ShowMove();
    }

    public void SetActualSize() => SetZoom(1.0);

    public void PanBy(double x, double y)
    {
        if (!HasContent)
            return;
        var (panX, panY) = View.Pan;
        View.SetPan(panX + x, panY + y);
        ShowMove();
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
        ShowMove(e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control));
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
        OnMouseWheel(delta, point.Position, e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control));
        e.Handled = true;
    }

    public void OnMouseWheel(int delta, Windows.Foundation.Point point, bool controlDown)
    {
        if (delta != 0)
            Zoom(delta > 0 ? 1.15 : 1.0 / 1.15, point, alone: controlDown);
    }

    public void OnDoubleTapped(DoubleTappedRoutedEventArgs e)
    {
        if (!CanInteract)
            return;
        ResetView();
        e.Handled = true;
    }

    private bool CanInteract => HasContent && PreviewRoot.Visibility == Visibility.Visible;

    private void Zoom(double factor, Windows.Foundation.Point? point, bool alone)
    {
        if (!HasContent)
            return;
        SyncViewport();
        View.ZoomBy(factor, point?.X, point?.Y);
        ShowMove(alone);
    }

    private void SyncViewport()
        => View.SetViewport(
            PreviewRoot.ActualWidth, PreviewRoot.ActualHeight, PreviewRoot.XamlRoot?.RasterizationScale ?? 1.0);
}
