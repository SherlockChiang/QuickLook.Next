using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace QuickLook.Next.App;

/// <summary>
/// Shows about ten seconds of loudness. The playing moment stays in the middle and the bars run
/// through it from right to left.
/// </summary>
internal sealed partial class AudioWaveformView : UserControl
{
    // Bars are drawn some seconds beyond the window, so that most frames only have to move them.
    private const double SecondsBefore = 3;
    private const double SecondsAhead = 8;
    // About -20 dBFS: a quiet recording stays lower than a loud one, and noise is almost a flat line.
    private const double QuietestFullScale = 0.1;
    private const double DragThreshold = 4;

    private double _position;
    private double _drawnFrom;
    private double _drawnTo;
    private double _fullScale = QuietestFullScale;
    private double? _pressedX;
    private double _pressedPosition;
    private bool _dragging;

    public AudioWaveformView() => InitializeComponent();

    /// <summary>The user chose a moment by a click or by dragging the bars, in seconds.</summary>
    public event Action<double>? SeekRequested;

    public AudioWaveformTimeline Timeline { get; } = new();

    private double PixelsPerSecond => Surface.ActualWidth / AudioWaveformTimeline.WindowSeconds;

    private double FullScaleGoal => Math.Max(Timeline.Loudest, QuietestFullScale);

    /// <summary>Call after a change of the timeline. A new scale is eased in only while frames follow.</summary>
    public void Refresh(bool moving)
    {
        if (!moving || PlayedBars.Data is null)
            _fullScale = FullScaleGoal;
        Now.Visibility = Timeline.HasLevels ? Visibility.Visible : Visibility.Collapsed;
        if (!Timeline.HasLevels)
            EndPress();
        Draw();
    }

    public void SetPosition(double seconds)
    {
        if (_dragging)
            return;
        _position = seconds;
        ShowPosition();
    }

    private void ShowPosition()
    {
        const double half = AudioWaveformTimeline.WindowSeconds / 2;
        if (_fullScale != FullScaleGoal)
        {
            _fullScale += (FullScaleGoal - _fullScale) * 0.15;
            if (Math.Abs(_fullScale - FullScaleGoal) < 0.002)
                _fullScale = FullScaleGoal;
            Draw();
        }
        else if (_position - half < _drawnFrom || _position + half > _drawnTo)
        {
            Draw();
        }
        else
        {
            MoveBars();
        }
    }

    private void OnSurfaceSizeChanged(object sender, SizeChangedEventArgs e) => Draw();

    private void Draw()
    {
        double width = Surface.ActualWidth;
        double height = Surface.ActualHeight;
        const double half = AudioWaveformTimeline.WindowSeconds / 2;
        _drawnFrom = _position - half - SecondsBefore;
        _drawnTo = _position + half + SecondsAhead;
        double barSeconds = AudioWaveformTimeline.BarSeconds(PixelsPerSecond);
        double thickness = Math.Round(barSeconds * PixelsPerSecond * 0.6, 1);
        List<AudioWaveformBar> bars = height > thickness ? Timeline.CreateBars(_drawnFrom, _drawnTo, barSeconds) : [];
        // A geometry belongs to one shape only.
        PlayedBars.Data = CreateGeometry(bars, thickness, height);
        RestBars.Data = CreateGeometry(bars, thickness, height);
        PlayedBars.StrokeThickness = RestBars.StrokeThickness = thickness;
        PlayedClip.Rect = new Rect(0, 0, width / 2, height);
        RestClip.Rect = new Rect(width / 2, 0, width / 2, height);
        MoveBars();
    }

    private GeometryGroup? CreateGeometry(List<AudioWaveformBar> bars, double thickness, double height)
    {
        if (bars.Count == 0)
            return null;
        // The round ends reach beyond the line. Silence remains visible as a dot.
        double longest = height - thickness;
        var group = new GeometryGroup();
        foreach (AudioWaveformBar bar in bars)
        {
            double x = (bar.Time - _drawnFrom) * PixelsPerSecond;
            double half = Math.Max(Math.Min(bar.Loudness / _fullScale, 1) * longest, 0.1) / 2;
            group.Children.Add(new LineGeometry
            {
                StartPoint = new Point(x, height / 2 - half),
                EndPoint = new Point(x, height / 2 + half),
            });
        }
        return group;
    }

    private void MoveBars()
        => PlayedMove.X = RestMove.X = Surface.ActualWidth / 2 - (_position - _drawnFrom) * PixelsPerSecond;

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Surface);
        if (!Timeline.HasLevels || !point.Properties.IsLeftButtonPressed || !Surface.CapturePointer(e.Pointer))
            return;
        e.Handled = true;
        _pressedX = point.Position.X;
        _pressedPosition = _position;
    }

    private void OnSurfacePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_pressedX is not { } pressed)
            return;
        e.Handled = true;
        double distance = e.GetCurrentPoint(Surface).Position.X - pressed;
        _dragging |= Math.Abs(distance) >= DragThreshold;
        if (!_dragging)
            return;
        // The bars follow the pointer; the player jumps once it is released.
        _position = Math.Max(0, _pressedPosition - distance / PixelsPerSecond);
        ShowPosition();
    }

    private void OnSurfacePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pressedX is null)
            return;
        e.Handled = true;
        double target = _dragging
            ? _position
            : _pressedPosition + (e.GetCurrentPoint(Surface).Position.X - Surface.ActualWidth / 2) / PixelsPerSecond;
        EndPress();
        Surface.ReleasePointerCapture(e.Pointer);
        SeekRequested?.Invoke(Math.Max(0, target));
    }

    private void OnSurfacePointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndPress();

    private void EndPress()
    {
        _pressedX = null;
        _dragging = false;
    }
}
