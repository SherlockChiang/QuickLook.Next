using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace QuickLook.Next.App;

internal interface IImageInputTarget
{
    void ResetView();
    void ZoomBy(double factor);
    void SetZoom(double zoom);
    void SetActualSize();
    void PanBy(double x, double y);
    void Rotate(int quarterTurns);
    void OnPointerPressed(PointerRoutedEventArgs e);
    void OnPointerMoved(PointerRoutedEventArgs e);
    void OnPointerReleased(PointerRoutedEventArgs e);
    void OnPointerCaptureLost();
    void OnDoubleTapped(DoubleTappedRoutedEventArgs e);
}

internal sealed class PreviewImageInput(
    FrameworkElement RootGrid, FrameworkElement PreviewContentHost,
    FrameworkElement PreviewRoot, FrameworkElement AnimatedImagePreviewRoot,
    FrameworkElement ImageFilmstrip, ListView ImageFilmstripList,
    RasterPreviewPresenter raster, AnimatedImagePreviewPresenter animated,
    PreviewWindowLayout layout, FrameworkElement InfoRail, FlyoutBase imageMenu, PreviewDialogs dialogs)
{
    private readonly FilmstripDrag _drag = new();
    private ScrollViewer? _scrollViewer;
    private UIElement? _menuTarget;

    public Action? CopyRequested { get; set; }

    public IImageInputTarget? Active
        => animated.HasImage && AnimatedImagePreviewRoot.Visibility == Visibility.Visible ? animated
            : raster.HasSurface && PreviewRoot.Visibility == Visibility.Visible ? raster : null;

    public void Attach()
    {
        AttachTarget(PreviewRoot, raster);
        AttachTarget(AnimatedImagePreviewRoot, animated);
        imageMenu.Closed += OnImageMenuClosed;
        ImageFilmstripList.Loaded += OnImageFilmstripListLoaded;
        ImageFilmstripList.PointerPressed += OnImageFilmstripPointerPressed;
        ImageFilmstripList.PointerMoved += OnImageFilmstripPointerMoved;
        ImageFilmstripList.PointerReleased += OnImageFilmstripPointerReleased;
        ImageFilmstripList.PointerCanceled += OnImageFilmstripPointerReleased;
        ImageFilmstripList.PointerCaptureLost += OnImageFilmstripPointerCaptureLost;
        PreviewContentHost.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnPreviewContentPointerWheelChanged),
            handledEventsToo: true);
    }

    private void AttachTarget(FrameworkElement root, IImageInputTarget target)
    {
        root.ContextRequested += OnImageContextRequested;
        root.PointerPressed += (_, e) => target.OnPointerPressed(e);
        root.PointerMoved += (_, e) => target.OnPointerMoved(e);
        root.PointerReleased += (_, e) => target.OnPointerReleased(e);
        root.PointerCanceled += (_, _) => target.OnPointerCaptureLost();
        root.PointerCaptureLost += (_, _) => target.OnPointerCaptureLost();
        root.DoubleTapped += (_, e) => target.OnDoubleTapped(e);
    }

    private void OnImageContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        // Every command in the menu needs a picture; there is none while it loads.
        if (Active is null)
            return;
        e.Handled = true;
        _menuTarget = sender;
        imageMenu.ShowAt(sender, e.TryGetPosition(sender, out Windows.Foundation.Point position)
            ? new FlyoutShowOptions { Position = position }
            : new FlyoutShowOptions());
    }

    private void OnImageMenuClosed(object? sender, object e)
    {
        // The delete command has already moved the focus to its confirmation.
        if (!dialogs.IsOpen)
            FocusImage();
    }

    /// <summary>
    /// After a menu command the focus would land on the first button, and Space would press it
    /// instead of closing the preview.
    /// </summary>
    public void FocusImage()
    {
        if (Active is null || _menuTarget is not { } target)
            return;
        target.IsTabStop = true;
        target.Focus(FocusState.Programmatic);
        target.IsTabStop = false;
    }

    /// <summary>A held key keeps moving the picture, but turns and copies it only once.</summary>
    public bool TryHandleKey(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
    {
        if (Active is not { } target)
            return false;
        if (key == VirtualKey.Home || (controlDown && key is VirtualKey.Number0 or VirtualKey.NumberPad0))
        {
            target.ResetView();
            return true;
        }

        if (key == VirtualKey.C && controlDown && !shiftDown)
        {
            if (!repeat)
                CopyRequested?.Invoke();
            return true;
        }
        if (key == VirtualKey.R && !controlDown)
        {
            if (!repeat)
                target.Rotate(shiftDown ? -1 : 1);
            return true;
        }

        if (!shiftDown)
            return false;
        const double step = 48;
        switch (key)
        {
            case VirtualKey.Left: target.PanBy(step, 0); break;
            case VirtualKey.Right: target.PanBy(-step, 0); break;
            case VirtualKey.Up: target.PanBy(0, step); break;
            case VirtualKey.Down: target.PanBy(0, -step); break;
            default: return false;
        }
        return true;
    }

    public bool ConsumeDragClick() => _drag.ConsumeClick();

    private void OnImageFilmstripListLoaded(object sender, RoutedEventArgs e)
        => _scrollViewer = FindDescendant<ScrollViewer>(ImageFilmstripList);

    private void OnImageFilmstripPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _scrollViewer ??= FindDescendant<ScrollViewer>(ImageFilmstripList);
        var point = e.GetCurrentPoint(ImageFilmstripList);
        if (_scrollViewer is null || !point.Properties.IsLeftButtonPressed)
            return;
        if (_drag.Begin(e.Pointer.PointerId, point.Position.X, _scrollViewer.HorizontalOffset)
            && !ImageFilmstripList.CapturePointer(e.Pointer))
            _drag.End(e.Pointer.PointerId);
    }

    private void OnImageFilmstripPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_scrollViewer is null || _drag.Move(e.Pointer.PointerId, e.GetCurrentPoint(ImageFilmstripList).Position.X) is not { } offset)
            return;
        _scrollViewer.ChangeView(offset, null, null, disableAnimation: true);
        e.Handled = true;
    }

    private void OnImageFilmstripPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag.End(e.Pointer.PointerId))
        {
            try { ImageFilmstripList.ReleasePointerCapture(e.Pointer); }
            catch { }
        }
    }

    private void OnImageFilmstripPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => _drag.End(e.Pointer.PointerId);

    private bool ScrollFilmstrip(int delta)
    {
        _scrollViewer ??= FindDescendant<ScrollViewer>(ImageFilmstripList);
        if (_scrollViewer is null || delta == 0)
            return false;
        _scrollViewer.ChangeView(_scrollViewer.HorizontalOffset - delta, null, null, disableAnimation: false);
        return true;
    }

    private void OnPreviewContentPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (ImageFilmstrip.Visibility == Visibility.Visible
            && IsPointInside(e.GetCurrentPoint(ImageFilmstrip).Position, ImageFilmstrip))
        {
            e.Handled = ScrollFilmstrip(e.GetCurrentPoint(ImageFilmstripList).Properties.MouseWheelDelta);
            return;
        }

        // In a narrow window the rail covers part of the picture and scrolls itself.
        if (InfoRail.Visibility == Visibility.Visible && IsPointInside(e.GetCurrentPoint(InfoRail).Position, InfoRail))
            return;

        if (PreviewRoot.Visibility == Visibility.Visible
            && IsPointInside(e.GetCurrentPoint(PreviewRoot).Position, PreviewRoot))
            raster.OnPointerWheelChanged(e);
        else if (AnimatedImagePreviewRoot.Visibility == Visibility.Visible
            && IsPointInside(e.GetCurrentPoint(AnimatedImagePreviewRoot).Position, AnimatedImagePreviewRoot))
            animated.OnPointerWheelChanged(e);
    }

    private static bool IsPointInside(Windows.Foundation.Point point, FrameworkElement element)
        => point.X >= 0 && point.Y >= 0 && point.X < element.ActualWidth && point.Y < element.ActualHeight;

    public bool OnWindowMouseWheel(int delta, int clientPixelX, int clientPixelY)
    {
        double scale = layout.RasterizationScale;
        var rootPoint = new Windows.Foundation.Point(clientPixelX / scale, clientPixelY / scale);

        if (ImageFilmstrip.Visibility == Visibility.Visible && TryGetPointInElement(rootPoint, ImageFilmstrip, out _))
        {
            return ScrollFilmstrip(delta);
        }

        if (InfoRail.Visibility == Visibility.Visible && TryGetPointInElement(rootPoint, InfoRail, out _))
            return false;

        if (PreviewRoot.Visibility == Visibility.Visible && TryGetPointInElement(rootPoint, PreviewRoot, out var imagePoint))
        {
            raster.OnMouseWheel(delta, imagePoint);
            return raster.HasSurface;
        }
        if (AnimatedImagePreviewRoot.Visibility == Visibility.Visible
            && TryGetPointInElement(rootPoint, AnimatedImagePreviewRoot, out imagePoint))
        {
            animated.OnMouseWheel(delta, imagePoint);
            return animated.HasImage;
        }
        return false;
    }

    private bool TryGetPointInElement(
        Windows.Foundation.Point rootPoint,
        FrameworkElement element,
        out Windows.Foundation.Point elementPoint)
    {
        Windows.Foundation.Point origin = element.TransformToVisual(RootGrid).TransformPoint(default);
        elementPoint = new Windows.Foundation.Point(rootPoint.X - origin.X, rootPoint.Y - origin.Y);
        return IsPointInside(elementPoint, element);
    }

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
                return typed;
            if (FindDescendant<T>(child) is { } descendant)
                return descendant;
        }

        return null;
    }
}
