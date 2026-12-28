using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace QuickLook.Next.App;

/// <summary>
/// Shrinks the image into the small picture at the mouse when a drag begins, and grows it back into its place
/// when nothing took the file. Windows draws the small picture itself; this only covers the way to it.
/// </summary>
internal sealed class FileDragLift(Canvas layer, Border ghost, Func<double, Point?> cursor, Func<bool> reducedMotion)
{
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(260);
    private readonly Stopwatch _clock = new();
    private PreparedFileDrag? _drag;
    private Rect _from;
    private Point _releasedAt;
    private bool _returning;
    private bool _running;

    public void Lift(PreparedFileDrag drag)
    {
        Clear();
        if (drag.Look is not { } look || reducedMotion() || drag.Place is not { IsEmpty: false } shown)
            return;
        var bitmap = new WriteableBitmap(look.Shown.Width, look.Shown.Height);
        look.Shown.Bgra.CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
        ghost.Background = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.Fill };
        _drag = drag;
        _from = shown;
        Run(returning: false);
    }

    /// <summary>The image may have moved in the meantime.</summary>
    public void Return()
    {
        if (_drag is not { Offer.Current: true, Place: { IsEmpty: false } shown } || cursor(Scale) is not { } released)
        {
            Clear();
            return;
        }
        _from = shown;
        _releasedAt = released;
        Run(returning: true);
    }

    public void Clear()
    {
        Stop();
        _drag = null;
        ghost.Background = null;
    }

    private void Run(bool returning)
    {
        _returning = returning;
        _clock.Restart();
        OnFrame(null, null!);
        layer.Visibility = Visibility.Visible;
        if (!_running)
            CompositionTarget.Rendering += OnFrame;
        _running = true;
    }

    private void Stop()
    {
        if (_running)
            CompositionTarget.Rendering -= OnFrame;
        _running = false;
        layer.Visibility = Visibility.Collapsed;
    }

    private void OnFrame(object? sender, object args)
    {
        double time = Math.Min(1, _clock.Elapsed / Duration);
        if (_drag is not { Offer.Current: true, Look: { } look } drag
            || (_returning ? _releasedAt : cursor(Scale)) is not { } at)
        {
            Clear();
            return;
        }
        if (time >= 1)
        {
            if (_returning)
                Clear();
            else
                Stop();
            return;
        }

        double width = look.Small.InnerWidth / Scale, height = look.Small.InnerHeight / Scale;
        var small = new Rect(at.X - drag.Fraction.X * width, at.Y - drag.Fraction.Y * height, width, height);
        double eased = 1 - Math.Pow(1 - time, 3);
        double lifted = _returning ? 1 - eased : eased;
        ghost.Width = Between(_from.Width, small.Width, lifted);
        ghost.Height = Between(_from.Height, small.Height, lifted);
        Canvas.SetLeft(ghost, Between(_from.X, small.X, lifted));
        Canvas.SetTop(ghost, Between(_from.Y, small.Y, lifted));
        ghost.CornerRadius = new CornerRadius(6 * lifted);
        // The picture of Windows takes over at the mouse. Coming back, the image below is the same one.
        ghost.Opacity = _returning ? Math.Min(1, 0.4 + time) : Math.Min(1, 2.5 * (1 - time));
    }

    private static double Between(double from, double to, double share) => from + (to - from) * share;

    private double Scale => layer.XamlRoot?.RasterizationScale is > 0 and var scale ? scale : 1;
}
