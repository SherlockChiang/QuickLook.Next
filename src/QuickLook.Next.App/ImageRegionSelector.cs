using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>A part of an image in whole pixels.</summary>
internal readonly record struct ImageArea(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;

    /// <summary>The same part after the whole image, measured before that, was turned clockwise.</summary>
    public ImageArea Turn(int imageWidth, int imageHeight, int quarterTurns) => (quarterTurns & 3) switch
    {
        1 => new(imageHeight - Bottom, X, Height, Width),
        2 => new(imageWidth - Right, imageHeight - Bottom, Width, Height),
        3 => new(Y, imageWidth - Right, Height, Width),
        _ => this,
    };
}

/// <summary>The exact source pixels, their reading direction and the selection that owns them.</summary>
internal readonly record struct ImageTextRegion(
    ImageRegionSelector Owner, ImageArea SourceArea, int QuarterTurns, ImageRegion Region);

/// <summary>What a press takes hold of. Two sides together are a corner.</summary>
[Flags]
internal enum ImageRegionGrip
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8,
    Inside = 16,
    Outside = 32,
}

/// <summary>
/// Drawing and changing a rectangle on an image. It is kept in pixels of the file, so it stays on the
/// same part while the view is zoomed, moved or turned.
/// </summary>
internal sealed class ImageRegionSelector(ImageViewState view)
{
    private const double GripDistance = 8;
    private const double MinDrag = 4;
    private ImageArea? _area;
    private ImageRegionGrip _grip;
    private ImageArea _from;
    private (double X, double Y) _pressed;
    private (double X, double Y) _start;
    private int _turns;
    private bool _moved;

    public bool HasArea => _area is not null;
    public bool IsDragging => _grip != ImageRegionGrip.None;

    private int ImageWidth => Pixels(view.ShownWidth);
    private int ImageHeight => Pixels(view.ShownHeight);

    /// <summary>In pixels of the image as it is turned now.</summary>
    public ImageArea? Area
        => (view.QuarterTurns & 1) == 0
            ? _area?.Turn(ImageWidth, ImageHeight, view.QuarterTurns)
            : _area?.Turn(ImageHeight, ImageWidth, view.QuarterTurns);

    /// <summary>In DIPs of the viewport.</summary>
    public ImageViewLayout? Rect => Area is { } area ? view.ToView(area) : null;

    /// <summary>What to decode for a copy, in pixels of the file.</summary>
    public ImageRegion? ToRegion()
    {
        if (_area is not { } area)
            return null;
        (int width, int height) = view.SourcePixels;
        return ImageCopyBudget.Region(width, height, area.X, area.Y, area.Width, area.Height);
    }

    /// <summary>What to decode to read its text, in pixels of the file.</summary>
    public ImageTextRegion? CaptureTextRegion()
    {
        if (_area is not { } area)
            return null;
        (int width, int height) = view.SourcePixels;
        return new ImageTextRegion(this, area, view.QuarterTurns,
            ImageTextBudget.Region(width, height, area.X, area.Y, area.Width, area.Height));
    }

    public ImageRegionGrip HitTest(double x, double y)
    {
        if (Rect is not { } rect)
            return ImageRegionGrip.Outside;
        (double right, double bottom) = (rect.Left + rect.Width, rect.Top + rect.Height);
        if (x < rect.Left - GripDistance || x > right + GripDistance
            || y < rect.Top - GripDistance || y > bottom + GripDistance)
            return ImageRegionGrip.Outside;

        // A small rectangle still needs a middle to move it by.
        double insideX = Math.Min(GripDistance, rect.Width / 4);
        double insideY = Math.Min(GripDistance, rect.Height / 4);
        var grip = ImageRegionGrip.None;
        if (x <= rect.Left + insideX)
            grip |= ImageRegionGrip.Left;
        else if (x >= right - insideX)
            grip |= ImageRegionGrip.Right;
        if (y <= rect.Top + insideY)
            grip |= ImageRegionGrip.Top;
        else if (y >= bottom - insideY)
            grip |= ImageRegionGrip.Bottom;
        return grip == ImageRegionGrip.None ? ImageRegionGrip.Inside : grip;
    }

    public void Press(double x, double y)
    {
        if (!view.HasImage)
            return;
        _grip = HitTest(x, y);
        _from = Area ?? default;
        _pressed = (x, y);
        _start = view.ToImage(x, y);
        _turns = view.QuarterTurns;
        _moved = false;
    }

    public void Drag(double x, double y)
    {
        if (!IsDragging)
            return;
        if (_turns != view.QuarterTurns)
        {
            _grip = ImageRegionGrip.None;
            return;
        }
        // A click must not change anything, and a hand rarely holds a mouse quite still.
        _moved |= Math.Abs(x - _pressed.X) >= MinDrag || Math.Abs(y - _pressed.Y) >= MinDrag;
        if (!_moved)
            return;

        (double imageX, double imageY) = view.ToImage(x, y);
        (double byX, double byY) = (imageX - _start.X, imageY - _start.Y);
        ImageArea area;
        if (_grip == ImageRegionGrip.Outside)
        {
            (int left, int width) = Between(_start.X, imageX, ImageWidth);
            (int top, int height) = Between(_start.Y, imageY, ImageHeight);
            area = new(left, top, width, height);
        }
        else if (_grip == ImageRegionGrip.Inside)
        {
            area = _from with
            {
                X = (int)Math.Clamp(Math.Round(_from.X + byX), 0, ImageWidth - _from.Width),
                Y = (int)Math.Clamp(Math.Round(_from.Y + byY), 0, ImageHeight - _from.Height),
            };
        }
        else
        {
            (int left, int width) = Resize(
                _from.X, _from.Right, byX, _grip.HasFlag(ImageRegionGrip.Left), _grip.HasFlag(ImageRegionGrip.Right), ImageWidth);
            (int top, int height) = Resize(
                _from.Y, _from.Bottom, byY, _grip.HasFlag(ImageRegionGrip.Top), _grip.HasFlag(ImageRegionGrip.Bottom), ImageHeight);
            area = new(left, top, width, height);
        }
        _area = area.Turn(ImageWidth, ImageHeight, 4 - view.QuarterTurns);
    }

    /// <summary>A click beside the rectangle takes it away.</summary>
    public void Release()
    {
        if (_grip == ImageRegionGrip.Outside && !_moved)
            _area = null;
        _grip = ImageRegionGrip.None;
    }

    /// <summary>Below the rectangle, above it, or inside it when it fills the height.</summary>
    public static (double X, double Y) PlaceBar(
        ImageViewLayout rect, double width, double height, double viewWidth, double viewHeight)
    {
        const double gap = 8;
        double bottom = rect.Top + rect.Height;
        double y = bottom + gap + height <= viewHeight ? bottom + gap
            : rect.Top - gap - height >= 0 ? rect.Top - gap - height
            : Math.Min(bottom, viewHeight) - gap - height;
        double x = Math.Min(rect.Left + rect.Width, viewWidth - gap) - width;
        return (Math.Clamp(x, 0, Math.Max(0, viewWidth - width)), Math.Clamp(y, 0, Math.Max(0, viewHeight - height)));
    }

    // Every pixel that was touched belongs to the rectangle.
    private static (int Start, int Length) Between(double a, double b, int size)
    {
        int start = Math.Min(size - 1, (int)Math.Floor(Math.Clamp(Math.Min(a, b), 0, size)));
        int end = Math.Clamp((int)Math.Ceiling(Math.Clamp(Math.Max(a, b), 0, size)), start + 1, size);
        return (start, end - start);
    }

    // A side that is dragged past the opposite one becomes that one.
    private static (int Start, int Length) Resize(int start, int end, double by, bool moveStart, bool moveEnd, int size)
    {
        if (moveStart)
            start = (int)Math.Clamp(Math.Round(start + by), 0, size);
        if (moveEnd)
            end = (int)Math.Clamp(Math.Round(end + by), 0, size);
        (start, end) = (Math.Min(start, end), Math.Max(start, end));
        if (start == end)
            (start, end) = end < size ? (start, end + 1) : (start - 1, end);
        return (start, end - start);
    }

    private static int Pixels(double length) => Math.Max(1, (int)Math.Round(length));
}
