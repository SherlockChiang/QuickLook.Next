using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Where the rotated image box is drawn, in DIPs relative to the viewport.</summary>
internal readonly record struct ImageViewLayout(double Left, double Top, double Width, double Height);

/// <summary>What "keep zoom" carries to the next image. The centre is a fraction of the shown image.</summary>
internal readonly record struct ImageViewSnapshot(double Scale, double CenterX, double CenterY);

/// <summary>
/// Zoom, pan and rotation of one image, shared by still and animated previews. Scale is physical
/// screen pixels per source pixel, so 100% draws every source pixel on exactly one screen pixel.
/// </summary>
internal sealed class ImageViewState(double maxFitDipScale = double.PositiveInfinity)
{
    private double _sourceWidth;
    private double _sourceHeight;
    private double _viewportWidth = 1;
    private double _viewportHeight = 1;
    private double _dpi = 1;
    private double _scale;
    private double _panX;
    private double _panY;

    public bool IsFit { get; private set; } = true;
    /// <summary>Clockwise quarter turns applied to the view only.</summary>
    public int QuarterTurns { get; private set; }
    public bool HasImage => _sourceWidth > 0 && _sourceHeight > 0;
    public double Scale => IsFit ? FitScale : _scale;
    /// <summary>Limits enlargement in the fitted view, in DIPs per source pixel.</summary>
    public double MaxFitDipScale { get; set; } = maxFitDipScale;

    private bool Sideways => (QuarterTurns & 1) != 0;
    /// <summary>Source pixels along the edges of the image as it is turned now.</summary>
    public double ShownWidth => Sideways ? _sourceHeight : _sourceWidth;
    public double ShownHeight => Sideways ? _sourceWidth : _sourceHeight;

    public double FitScale => HasImage
        ? Math.Min(
            MaxFitDipScale * _dpi,
            Math.Min(_viewportWidth * _dpi / ShownWidth, _viewportHeight * _dpi / ShownHeight))
        : 1;

    public void SetSource(double width, double height)
    {
        _sourceWidth = double.IsFinite(width) && width > 0 ? width : 0;
        _sourceHeight = double.IsFinite(height) && height > 0 ? height : 0;
    }

    /// <summary>A zoomed image keeps its scale when the window or display changes.</summary>
    public void SetViewport(double width, double height, double dpi)
    {
        _viewportWidth = double.IsFinite(width) ? Math.Max(1, width) : 1;
        _viewportHeight = double.IsFinite(height) ? Math.Max(1, height) : 1;
        _dpi = double.IsFinite(dpi) && dpi > 0 ? dpi : 1;
    }

    public void Fit()
    {
        IsFit = true;
        _panX = 0;
        _panY = 0;
    }

    public void ResetRotation() => QuarterTurns = 0;

    /// <summary>Turn the view, keeping the same part of the image in the centre.</summary>
    public void Rotate(int quarterTurns)
    {
        int turns = ((quarterTurns % 4) + 4) % 4;
        (_panX, _panY) = Pan;
        QuarterTurns = (QuarterTurns + turns) % 4;
        for (int i = 0; i < turns; i++)
            (_panX, _panY) = (-_panY, _panX);
    }

    public void SetScale(double scale)
    {
        if (!HasImage || !double.IsFinite(scale))
            return;
        SetScaleCore(scale);
        _panX = 0;
        _panY = 0;
    }

    /// <summary>Zoom around a viewport point in DIPs, or around the centre.</summary>
    public void ZoomBy(double factor, double? x = null, double? y = null)
    {
        if (!HasImage || !double.IsFinite(factor) || factor <= 0)
            return;
        double previous = Scale;
        (double panX, double panY) = Pan;
        SetScaleCore(previous * factor);
        double applied = _scale / previous;
        double fromCenterX = (x ?? _viewportWidth / 2) - _viewportWidth / 2;
        double fromCenterY = (y ?? _viewportHeight / 2) - _viewportHeight / 2;
        _panX = fromCenterX * (1 - applied) + panX * applied;
        _panY = fromCenterY * (1 - applied) + panY * applied;
    }

    /// <summary>
    /// The pan that is really shown. A stored pan outside the image is kept until the next gesture,
    /// so a view restored before the window has its final size is not cut to the old one.
    /// </summary>
    public (double X, double Y) Pan
    {
        get
        {
            (double maxPanX, double maxPanY) = MaxPan;
            return (Math.Clamp(_panX, -maxPanX, maxPanX), Math.Clamp(_panY, -maxPanY, maxPanY));
        }
    }

    /// <summary>Whether a part of the image is out of sight. Less than a pixel is only rounding.</summary>
    public bool CanPan => HasImage && MaxPan is var (x, y) && Math.Max(x, y) * _dpi >= 0.5;

    private (double X, double Y) MaxPan => (
        Math.Max(0, (ShownWidth * Scale / _dpi - _viewportWidth) / 2),
        Math.Max(0, (ShownHeight * Scale / _dpi - _viewportHeight) / 2));

    public void SetPan(double x, double y)
    {
        _panX = double.IsFinite(x) ? x : 0;
        _panY = double.IsFinite(y) ? y : 0;
    }

    /// <summary>Current placement on whole physical pixels, so an unscaled image is never resampled.</summary>
    public ImageViewLayout Layout()
    {
        double width = ShownWidth * Scale / _dpi;
        double height = ShownHeight * Scale / _dpi;
        (double panX, double panY) = Pan;
        return new ImageViewLayout(
            Snap((_viewportWidth - width) / 2 + panX),
            Snap((_viewportHeight - height) / 2 + panY),
            width,
            height);
    }

    /// <summary>Null in the fitted view, which every image already starts with.</summary>
    public ImageViewSnapshot? Capture()
    {
        if (!HasImage || IsFit)
            return null;
        (double x, double y) = Center;
        return new ImageViewSnapshot(_scale, x, y);
    }

    /// <summary>The point in the middle of the viewport, as fractions of the shown image.</summary>
    public (double X, double Y) Center
    {
        get
        {
            (double panX, double panY) = Pan;
            return (
                Math.Clamp(0.5 - panX * _dpi / (ShownWidth * Scale), 0, 1),
                Math.Clamp(0.5 - panY * _dpi / (ShownHeight * Scale), 0, 1));
        }
    }

    public void Restore(ImageViewSnapshot snapshot)
    {
        if (!HasImage || !double.IsFinite(snapshot.Scale) || snapshot.Scale <= 0)
            return;
        SetScaleCore(snapshot.Scale);
        _panX = (0.5 - snapshot.CenterX) * ShownWidth * _scale / _dpi;
        _panY = (0.5 - snapshot.CenterY) * ShownHeight * _scale / _dpi;
    }

    /// <summary>The size of the file's image in whole pixels, before any turn.</summary>
    public (int Width, int Height) SourcePixels
        => (Math.Max(1, (int)Math.Round(_sourceWidth)), Math.Max(1, (int)Math.Round(_sourceHeight)));

    /// <summary>A viewport point in pixels of the image as it is turned now; it may lie beside the image.</summary>
    public (double X, double Y) ToImage(double x, double y)
    {
        ImageViewLayout layout = Layout();
        return ((x - layout.Left) * ShownWidth / layout.Width, (y - layout.Top) * ShownHeight / layout.Height);
    }

    /// <summary>Where a part of the turned image is drawn.</summary>
    public ImageViewLayout ToView(ImageArea area)
    {
        ImageViewLayout layout = Layout();
        (double scaleX, double scaleY) = (layout.Width / ShownWidth, layout.Height / ShownHeight);
        return new ImageViewLayout(
            layout.Left + area.X * scaleX, layout.Top + area.Y * scaleY, area.Width * scaleX, area.Height * scaleY);
    }

    /// <summary>The part of the unrotated source image inside the viewport, as fractions of its size.</summary>
    public (double Left, double Top, double Right, double Bottom) VisibleSource()
    {
        ImageViewLayout layout = Layout();
        double left = Math.Clamp(-layout.Left / layout.Width, 0, 1);
        double top = Math.Clamp(-layout.Top / layout.Height, 0, 1);
        double right = Math.Clamp((_viewportWidth - layout.Left) / layout.Width, 0, 1);
        double bottom = Math.Clamp((_viewportHeight - layout.Top) / layout.Height, 0, 1);
        return QuarterTurns switch
        {
            1 => (top, 1 - right, bottom, 1 - left),
            2 => (1 - right, 1 - bottom, 1 - left, 1 - top),
            3 => (1 - bottom, left, 1 - top, right),
            _ => (left, top, right, bottom),
        };
    }

    private void SetScaleCore(double scale)
    {
        double fit = FitScale;
        IsFit = false;
        _scale = Math.Clamp(scale, RasterZoomPolicy.MinScale(fit), RasterZoomPolicy.MaxScale(fit));
    }

    private double Snap(double dips) => Math.Round(dips * _dpi, MidpointRounding.AwayFromZero) / _dpi;
}
