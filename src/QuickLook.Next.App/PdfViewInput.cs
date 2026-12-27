using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>
/// Mouse input of the PDF pages: dragging them, and the wheel with Ctrl or Shift. The viewer scrolls by
/// wheel, touch and touchpad, and zooms with two fingers, on its own.
/// </summary>
internal sealed class PdfViewInput
{
    private const int WheelNotch = 120;

    private readonly ScrollViewer _viewer;
    private readonly FrameworkElement _pages;
    private readonly PdfPreviewPresenter _presenter;
    private (uint Pointer, Windows.Foundation.Point Start, double X, double Y)? _drag;

    public PdfViewInput(ScrollViewer viewer, FrameworkElement pages, PdfPreviewPresenter presenter)
    {
        _viewer = viewer;
        _pages = pages;
        _presenter = presenter;
        pages.PointerPressed += OnPointerPressed;
        pages.PointerMoved += OnPointerMoved;
        pages.PointerReleased += OnPointerReleased;
        pages.PointerWheelChanged += OnPointerWheelChanged;
        pages.PointerCanceled += (_, _) => _drag = null;
        pages.PointerCaptureLost += (_, _) => _drag = null;
    }

    /// <summary>The wheel was turned with Ctrl over this pixel of the window.</summary>
    public bool ZoomFromWindow(int delta, int clientPixelX, int clientPixelY)
    {
        if (!_presenter.IsVisible || _viewer.XamlRoot is not { } root)
            return false;
        var origin = _viewer.TransformToVisual(null).TransformPoint(default);
        var point = new Windows.Foundation.Point(
            clientPixelX / root.RasterizationScale - origin.X, clientPixelY / root.RasterizationScale - origin.Y);
        return point.X >= 0 && point.Y >= 0 && point.X < _viewer.ActualWidth && point.Y < _viewer.ActualHeight
            && ZoomByWheel(delta, point);
    }

    private bool ZoomByWheel(int delta, Windows.Foundation.Point point)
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
        // The viewer follows a finger by itself.
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch
            || !point.Properties.IsLeftButtonPressed
            || !_pages.CapturePointer(e.Pointer))
        {
            return;
        }
        _drag = (e.Pointer.PointerId, point.Position, _viewer.HorizontalOffset, _viewer.VerticalOffset);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } drag || drag.Pointer != e.Pointer.PointerId)
            return;
        var position = e.GetCurrentPoint(_viewer).Position;
        _viewer.ChangeView(
            drag.X + drag.Start.X - position.X,
            drag.Y + drag.Start.Y - position.Y,
            null,
            disableAnimation: true);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is null)
            return;
        _drag = null;
        _pages.ReleasePointerCapture(e.Pointer);
    }
}
