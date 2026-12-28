using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class RasterPreviewPresenter(Border previewRoot, Image fallbackImage, TextBlock zoomText)
    : ImageViewPresenter(previewRoot, zoomText), IImageDetailTarget
{
    // Always holds the frame of the shown image, above the background.
    private ContainerVisual? _stage;
    // The frame holds the image box; rotating it turns the whole image and the sharp overlay together.
    private ContainerVisual? _frame;
    private SpriteVisual? _sprite;
    private SpriteVisual? _detail;
    private ImageRegion? _detailRegion;
    private CompositeTransform? _fallbackTransform;
    private uint _surfaceWidth;
    private uint _surfaceHeight;
    private string _surfaceFormat = "";
    private int _sourceWidth;
    private int _sourceHeight;

    public bool HasSurface => _sprite is not null || fallbackImage.Source is not null;
    public override bool HasContent => HasSurface;
    /// <summary>Zero while the host has not reported it.</summary>
    public (int Width, int Height) SourceSize => (_sourceWidth, _sourceHeight);

    public PreviewRenderResult Render(PreviewReady ready, (double Width, double Height) maxContent)
    {
        _sourceWidth = ready.SourceWidth;
        _sourceHeight = ready.SourceHeight;
        SyncSource();
        BeginView();
        UpdateZoomLabel();

        return PreviewWindowBounds.FitRaster(
            UiStrings.BuildPreviewStatus(ready.Kind, ready.Title), ready.PreferredWidth, ready.PreferredHeight, maxContent);
    }

    public bool AttachSurface(Compositor compositor, PreviewSurface surface, out string? error)
    {
        if (!TryCreateSprite(compositor, surface, out SpriteVisual? sprite, out error))
            return false;

        ContainerVisual frame = compositor.CreateContainerVisual();
        frame.Children.InsertAtBottom(sprite);
        // The compositor takes a shared surface as opaque and leaves out the background where the image
        // covers it, unless the image itself is translucent. This much is lost in rounding.
        if (surface.HasTransparency)
            frame.Opacity = 0.999f;
        Stage(compositor).Children.InsertAtTop(frame);
        HideFallback();
        DisposeVisuals();

        _frame = frame;
        _sprite = sprite;
        _surfaceWidth = surface.Width;
        _surfaceHeight = surface.Height;
        _surfaceFormat = surface.Format;
        SyncSource();
        SetTransparency(surface.HasTransparency);
        return true;
    }

    public bool AttachBitmap(NativeRasterImage raster)
    {
        if (raster.Width <= 0 || raster.Height <= 0 || raster.Bgra.Length != raster.Width * raster.Height * 4)
            return false;
        DisposeVisuals();
        var bitmap = new WriteableBitmap(raster.Width, raster.Height);
        using (Stream stream = bitmap.PixelBuffer.AsStream())
            stream.Write(raster.Bgra);
        bitmap.Invalidate();
        fallbackImage.Source = bitmap;
        fallbackImage.Visibility = Visibility.Visible;
        _fallbackTransform = new CompositeTransform();
        fallbackImage.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        fallbackImage.RenderTransform = _fallbackTransform;
        _surfaceWidth = (uint)raster.Width;
        _surfaceHeight = (uint)raster.Height;
        SyncSource();
        // The background would cover this small stand-in, which XAML draws below all visuals.
        SetTransparency(false);
        UpdateLayout();
        return true;
    }

    public void Clear()
    {
        CaptureKeptView();
        DisposeVisuals();
        HideFallback();
        _surfaceWidth = 0;
        _surfaceHeight = 0;
        _surfaceFormat = "";
        _sourceWidth = 0;
        _sourceHeight = 0;
        SyncSource();
        SetTransparency(false);
        View.ResetRotation();
        FitView();
    }

    /// <summary>
    /// The decode box that would sharpen the current view, or null when the surface already holds
    /// enough pixels.
    /// </summary>
    public (uint Width, uint Height)? LargerDecodeTarget()
        => _sprite is not null
            ? RasterZoomPolicy.LargerDecodeTarget(
                _sourceWidth, _sourceHeight, _surfaceWidth, _surfaceHeight,
                View.Scale * _sourceWidth / Math.Max(1u, _surfaceWidth))
            : null;

    public ImageDetailView? DetailView
    {
        get
        {
            if (_sprite is null || !HasSource || PreviewRoot.ActualWidth < 1 || PreviewRoot.ActualHeight < 1)
                return null;
            var (left, top, right, bottom) = View.VisibleSource();
            return new ImageDetailView(
                _sourceWidth, _sourceHeight, _surfaceWidth, View.Scale, left, top, right, bottom);
        }
    }

    public bool IsHdr => PreviewSurfaceFormats.IsHdr(_surfaceFormat);

    public long MaxDetailPixels
        => IsHdr ? ImageRegion.MaxPixels / 2 : ImageRegion.MaxPixels;

    public bool AttachDetail(PreviewSurface surface, ImageRegion region)
    {
        // Mixing an SDR overlay with an HDR image, or the reverse, would show a visible seam.
        if (_frame is not { } frame || surface.Format != _surfaceFormat)
        {
            CompositionInterop.CloseSharedHandle((nint)surface.SharedHandle);
            return false;
        }
        if (!TryCreateSprite(frame.Compositor, surface, out SpriteVisual? sprite, out string? error))
        {
            DiagLog.Write("App", "image region attach failed: " + error);
            return false;
        }

        frame.Children.InsertAtTop(sprite);
        RemoveDetail();
        _detail = sprite;
        _detailRegion = region;
        ApplyLayout(View.Layout());
        return true;
    }

    public void ClearDetail()
    {
        RemoveDetail();
        if (_sprite is not null)
            _sprite.IsVisible = true;
    }

    protected override void PlaceBackdrop(SpriteVisual backdrop)
        => Stage(backdrop.Compositor).Children.InsertAtBottom(backdrop);

    private ContainerVisual Stage(Compositor compositor)
    {
        if (_stage is null)
        {
            _stage = compositor.CreateContainerVisual();
            ElementCompositionPreview.SetElementChildVisual(PreviewRoot, _stage);
        }
        return _stage;
    }

    protected override void ApplyLayout(ImageViewLayout layout)
    {
        bool sideways = (View.QuarterTurns & 1) != 0;
        double width = sideways ? layout.Height : layout.Width;
        double height = sideways ? layout.Width : layout.Height;
        double centerX = layout.Left + layout.Width / 2;
        double centerY = layout.Top + layout.Height / 2;

        if (_frame is not null && _sprite is not null)
        {
            var size = new Vector2((float)width, (float)height);
            _frame.Size = size;
            _frame.CenterPoint = new Vector3(size / 2, 0);
            _frame.RotationAngleInDegrees = 90f * View.QuarterTurns;
            _frame.Offset = new Vector3((float)(centerX - width / 2), (float)(centerY - height / 2), 0);
            ScaleTo(_sprite, width, height);
            ApplyDetailLayout(width, height);
        }
        else if (_fallbackTransform is not null)
        {
            // XAML already fits the unrotated bitmap into the root.
            double fitted = Math.Min(PreviewRoot.ActualWidth / width, PreviewRoot.ActualHeight / height);
            _fallbackTransform.ScaleX = _fallbackTransform.ScaleY = fitted > 0 ? 1 / fitted : 1;
            _fallbackTransform.Rotation = 90 * View.QuarterTurns;
            _fallbackTransform.TranslateX = centerX - PreviewRoot.ActualWidth / 2;
            _fallbackTransform.TranslateY = centerY - PreviewRoot.ActualHeight / 2;
        }
    }

    private void ApplyDetailLayout(double width, double height)
    {
        if (_detail is null || _detailRegion is not { } region)
            return;
        double scaleX = width / region.ScaledWidth;
        double scaleY = height / region.ScaledHeight;
        _detail.Offset = new Vector3((float)(region.X * scaleX), (float)(region.Y * scaleY), 0);
        ScaleTo(_detail, region.Width * scaleX, region.Height * scaleY);
        // Two layers of a translucent image would look darker than one, so show only one if possible.
        _sprite!.IsVisible = DetailView is not { } view || !ImageDetailPolicy.ContainsView(region, view);
    }

    // A shared surface always draws at its own size: a smaller sprite would crop it, not shrink it.
    private static void ScaleTo(SpriteVisual sprite, double width, double height)
        => sprite.Scale = new Vector3((float)(width / sprite.Size.X), (float)(height / sprite.Size.Y), 1);

    private static bool TryCreateSprite(
        Compositor compositor, PreviewSurface surface, out SpriteVisual? sprite, out string? error)
    {
        sprite = null;
        if (!PreviewSurfaceFormats.IsKnown(surface.Format)
            || (surface.IsHdr is { } declaredHdr
                && declaredHdr != PreviewSurfaceFormats.IsHdr(surface.Format)))
        {
            CompositionInterop.CloseSharedHandle((nint)surface.SharedHandle);
            error = "surface format is unsupported or inconsistent";
            return false;
        }

        var (compSurface, hr) = CompositionInterop.CreateSurfaceForHandle(compositor, (nint)surface.SharedHandle);
        if (hr < 0 || compSurface is null)
        {
            error = $"surface failed 0x{hr:X8}";
            return false;
        }

        var brush = compositor.CreateSurfaceBrush(compSurface);
        brush.Stretch = CompositionStretch.Fill;
        sprite = compositor.CreateSpriteVisual();
        sprite.Brush = brush;
        sprite.Size = new Vector2(surface.Width, surface.Height);
        error = null;
        return true;
    }

    private bool HasSource
        => RasterZoomPolicy.IsPlausibleSource(_sourceWidth, _sourceHeight, _surfaceWidth, _surfaceHeight);

    // Percentages describe the source when the host reported it, otherwise the decoded surface.
    private void SyncSource()
    {
        if (HasSource)
            View.SetSource(_sourceWidth, _sourceHeight);
        else
            View.SetSource(_surfaceWidth, _surfaceHeight);
    }

    private void HideFallback()
    {
        fallbackImage.Source = null;
        fallbackImage.Visibility = Visibility.Collapsed;
        fallbackImage.RenderTransform = null;
        _fallbackTransform = null;
    }

    private void RemoveDetail()
    {
        if (_detail is not null)
            _frame?.Children.Remove(_detail);
        DisposeVisual(ref _detail);
        _detailRegion = null;
    }

    private void DisposeVisuals()
    {
        RemoveDetail();
        DisposeVisual(ref _sprite);
        if (_frame is not null)
            _stage?.Children.Remove(_frame);
        try { _frame?.Dispose(); } catch { }
        _frame = null;
    }

    private static void DisposeVisual(ref SpriteVisual? visual)
    {
        try { (visual?.Brush as IDisposable)?.Dispose(); } catch { }
        try { visual?.Dispose(); } catch { }
        visual = null;
    }
}
