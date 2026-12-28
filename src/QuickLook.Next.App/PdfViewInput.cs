using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;
using Windows.UI.ViewManagement;

namespace QuickLook.Next.App;

/// <summary>
/// Mouse input of the PDF pages: selecting their text, dragging the pages beside it, and the wheel with
/// Ctrl or Shift. The viewer scrolls by wheel, touch and touchpad, and zooms with two fingers, on its own.
/// </summary>
internal sealed class PdfViewInput
{
    private const int WheelNotch = 120;
    // A hand rarely holds a mouse quite still while it clicks.
    private const double ClickTolerance = 4;

    private readonly ScrollViewer _viewer;
    private readonly FrameworkElement _pages;
    private readonly PdfPreviewPresenter _presenter;
    private readonly PdfTextSelection _text;
    private Press? _press;
    private (long Time, Point At, int Count) _click;

    private sealed record Press(uint Pointer, Point Start, double X, double Y, bool SelectsText)
    {
        public bool HasMoved { get; set; }
    }

    public PdfViewInput(ScrollViewer viewer, FrameworkElement pages, PdfPreviewPresenter presenter, PdfTextSelection text)
    {
        _viewer = viewer;
        _pages = pages;
        _presenter = presenter;
        _text = text;
        pages.PointerPressed += OnPointerPressed;
        pages.PointerMoved += OnPointerMoved;
        pages.PointerReleased += OnPointerReleased;
        pages.PointerWheelChanged += OnPointerWheelChanged;
        pages.PointerCanceled += (_, _) => EndPress();
        pages.PointerCaptureLost += (_, _) => EndPress();
    }

    /// <summary>The wheel was turned with Ctrl over this pixel of the window.</summary>
    public bool ZoomFromWindow(int delta, int clientPixelX, int clientPixelY)
    {
        if (!_presenter.IsVisible || _viewer.XamlRoot is not { } root)
            return false;
        var origin = _viewer.TransformToVisual(null).TransformPoint(default);
        var point = new Point(
            clientPixelX / root.RasterizationScale - origin.X, clientPixelY / root.RasterizationScale - origin.Y);
        return point.X >= 0 && point.Y >= 0 && point.X < _viewer.ActualWidth && point.Y < _viewer.ActualHeight
            && ZoomByWheel(delta, point);
    }

    private bool ZoomByWheel(int delta, Point point)
        => _presenter.ZoomBy(Math.Pow(PageZoom.Step, (double)delta / WheelNotch), point);

    // The viewer would handle these too, if they reached it, but by steps of its own.
    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_viewer);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0 || point.Properties.IsHorizontalMouseWheel)
            return;
        if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
            e.Handled = ZoomByWheel(delta, point.Position);
        else if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift) && _viewer.ScrollableWidth > 0)
            e.Handled = _viewer.ChangeView(_viewer.HorizontalOffset - delta, null, null, disableAnimation: false);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_viewer);
        bool isLeft = point.Properties.IsLeftButtonPressed;
        // The viewer follows a finger by itself.
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch
            || !(isLeft || point.Properties.IsMiddleButtonPressed)
            || !_pages.CapturePointer(e.Pointer))
        {
            return;
        }
        bool selectsText = isLeft
            && _text.TryPress(point.Position, CountClicks(point.Position), e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift));
        _press = new Press(
            e.Pointer.PointerId, point.Position, _viewer.HorizontalOffset, _viewer.VerticalOffset, selectsText);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        Point position = e.GetCurrentPoint(_viewer).Position;
        if (_press is not { } press)
        {
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
                _text.Prepare();
            else
                _text.Hover(position);
            return;
        }
        if (press.Pointer != e.Pointer.PointerId)
            return;
        press.HasMoved |= IsFar(position, press.Start);
        if (!press.SelectsText)
        {
            _viewer.ChangeView(
                press.X + press.Start.X - position.X,
                press.Y + press.Start.Y - position.Y,
                null,
                disableAnimation: true);
        }
        else if (press.HasMoved)
        {
            _text.Drag(position);
        }
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_press is not { } press)
            return;
        EndPress();
        _pages.ReleasePointerCapture(e.Pointer);
        if (!press.SelectsText && !press.HasMoved)
            _text.TryClear();
    }

    private void EndPress()
    {
        _press = null;
        _text.Release();
    }

    // The fourth click begins again.
    private int CountClicks(Point at)
    {
        long now = Environment.TickCount64;
        bool again = now - _click.Time <= new UISettings().DoubleClickTime && !IsFar(at, _click.At);
        _click = (now, at, again ? _click.Count % 3 + 1 : 1);
        return _click.Count;
    }

    private static bool IsFar(Point a, Point b)
        => Math.Abs(a.X - b.X) >= ClickTolerance || Math.Abs(a.Y - b.Y) >= ClickTolerance;
}
