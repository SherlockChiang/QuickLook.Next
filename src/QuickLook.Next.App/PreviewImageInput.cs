using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace QuickLook.Next.App;

internal interface IImageInputTarget
{
    /// <summary>No part of the image is out of sight, so there is nothing to pan.</summary>
    bool ShownWhole { get; }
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
    RasterPreviewPresenter raster, AnimatedImagePreviewPresenter animated, ImageComparePane compared,
    PreviewWindowLayout layout, FrameworkElement InfoRail)
{
    // Whatever is visible under the mouse takes its wheel.
    private readonly (FrameworkElement Root, ImageViewPresenter Image)[] _images =
        [(PreviewRoot, raster), (AnimatedImagePreviewRoot, animated), (compared.Surface, compared.Image)];
    private readonly FilmstripDrag _drag = new();
    private readonly ImageFileDrag _imageDrag = new();
    private ScrollViewer? _scrollViewer;

    public Action? CopyRequested { get; set; }
    public Action? CompareRequested { get; set; }
    public Action? BackgroundRequested { get; set; }
    /// <summary>Selecting a part of the image. It takes the mouse from the image while it is on.</summary>
    public ImageSelectionController? Selection { get; set; }
    /// <summary>The recognized text of the image. It takes the mouse as well.</summary>
    public ImageTextController? Text { get; set; }

    public IImageInputTarget? Active
        => animated.HasImage && AnimatedImagePreviewRoot.Visibility == Visibility.Visible ? animated
            : raster.HasSurface && PreviewRoot.Visibility == Visibility.Visible ? raster : null;

    public FrameworkElement? RootOf(ImageViewPresenter image)
        => Array.Find(_images, entry => ReferenceEquals(entry.Image, image)).Root;

    /// <summary>Where the active image is on an ancestor of it, or null once it is not active any more.</summary>
    public Windows.Foundation.Rect? BoundsOf(ImageViewPresenter image, UIElement ancestor)
    {
        if (!ReferenceEquals(Active, image) || RootOf(image) is not { ActualWidth: > 0, ActualHeight: > 0 } root)
            return null;
        Windows.Foundation.Point origin = root.TransformToVisual(ancestor).TransformPoint(default);
        return new Windows.Foundation.Rect(origin.X, origin.Y, root.ActualWidth, root.ActualHeight);
    }

    private PreviewFileTransfer _transfer = null!;
    private PreparedFileDrag? _pressedFile;

    public void Attach(PreviewFileTransfer transfer)
    {
        _transfer = transfer;
        transfer.ImageDrag = offer => PrepareImage(offer);
        ImageFilmstripList.DragStarting += (_, args) => transfer.Start(args, _pressedFile);
        ImageFilmstripList.DropCompleted += (_, args) => transfer.Ended(args.DropResult);
        foreach (var (root, image) in _images)
            AttachTarget(root, image);
        ImageFilmstripList.Loaded += OnImageFilmstripListLoaded;
        ImageFilmstripList.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnImageFilmstripPointerPressed), true);
        ImageFilmstripList.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnImageFilmstripPointerMoved), true);
        ImageFilmstripList.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnImageFilmstripPointerReleased), true);
        ImageFilmstripList.PointerCanceled += OnImageFilmstripPointerReleased;
        ImageFilmstripList.PointerCaptureLost += OnImageFilmstripPointerCaptureLost;
        PreviewContentHost.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnPreviewContentPointerWheelChanged),
            handledEventsToo: true);
    }

    private void AttachTarget(FrameworkElement root, IImageInputTarget target)
    {
        root.PointerPressed += (_, e) =>
        {
            _imageDrag.End();
            if (Selection?.TryPress(root, target, e) != true && !TryPressFile(root, target, e))
                target.OnPointerPressed(e);
        };
        root.PointerMoved += (_, e) =>
        {
            if (!TryDragFile(root, e))
                target.OnPointerMoved(e);
        };
        root.DragStarting += (_, args) => _transfer.Start(args, _pressedFile);
        root.DropCompleted += (_, args) => _transfer.Ended(args.DropResult);
        root.PointerReleased += (_, e) => target.OnPointerReleased(e);
        root.PointerCanceled += (_, _) => target.OnPointerCaptureLost();
        root.PointerCaptureLost += (_, _) => target.OnPointerCaptureLost();
        root.DoubleTapped += (_, e) => target.OnDoubleTapped(e);
    }

    /// <summary>An enlarged image is panned instead, and a finger never takes a file along by accident.</summary>
    private bool TryPressFile(FrameworkElement root, IImageInputTarget target, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(root);
        if (!ReferenceEquals(target, Active) || !target.ShownWhole || IsShown(compared.Surface, compared.Image)
            || e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch
            || !point.Properties.IsLeftButtonPressed
            || _transfer.Capture() is not { } offer
            || PrepareImage(offer, e.GetCurrentPoint(null).Position) is not { } drag)
            return false;
        _pressedFile = drag;
        _imageDrag.Begin(e.Pointer.PointerId, point.Position.X, point.Position.Y);
        return true;
    }

    private bool TryDragFile(FrameworkElement root, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(root);
        if (!point.Properties.IsLeftButtonPressed)
        {
            _imageDrag.End();
            return false;
        }
        if (_pressedFile is not { Ready: true } drag || !_imageDrag.TryStart(e.Pointer.PointerId, point.Position.X, point.Position.Y))
            return false;
        e.Handled = true;
        _ = _transfer.RunAsync(root, point, drag);
        return true;
    }

    /// <summary>Null if the mouse is beside the image, or no image is shown.</summary>
    private PreparedFileDrag? PrepareImage(FileTransferOffer offer, Windows.Foundation.Point? held = null)
    {
        var area = ShownImage();
        if (area.IsEmpty || held is { } at && !area.Contains(at))
            return null;
        // A picture of an HDR image is darker than the image, so it would flicker on its way.
        bool sameColors = !raster.IsHdr || !ReferenceEquals(Active, raster);
        return Prepare(offer, area, held, sameColors ? ShownImage : null);
    }

    private PreparedFileDrag Prepare(
        FileTransferOffer offer, Windows.Foundation.Rect area, Windows.Foundation.Point? held, Func<Windows.Foundation.Rect>? place = null)
    {
        double scale = layout.RasterizationScale;
        nint window = layout.WindowHandle;
        int left = (int)Math.Round(area.X * scale), top = (int)Math.Round(area.Y * scale);
        int width = (int)Math.Round(area.Width * scale), height = (int)Math.Round(area.Height * scale);
        return _transfer.Prepare(
            offer, () => WindowPicture.Read(window, left, top, width, height), scale,
            held is { } x ? (x.X - area.X) / area.Width : 0.5, held is { } y ? (y.Y - area.Y) / area.Height : 0.5, place);
    }

    /// <summary>The visible part of the active image in the window.</summary>
    private Windows.Foundation.Rect ShownImage()
    {
        if (Active is not ImageViewPresenter image || RootOf(image) is not { ActualWidth: > 0, ActualHeight: > 0 } root)
            return Windows.Foundation.Rect.Empty;
        ImageViewLayout at = image.View.Layout();
        var area = new Windows.Foundation.Rect(at.Left, at.Top, at.Width, at.Height);
        area.Intersect(new Windows.Foundation.Rect(0, 0, root.ActualWidth, root.ActualHeight));
        return area.IsEmpty || area.Width < 1 || area.Height < 1
            ? Windows.Foundation.Rect.Empty : root.TransformToVisual(null).TransformBounds(area);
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
        if (key == VirtualKey.S && controlDown && !shiftDown)
        {
            if (!repeat)
                _ = Selection?.SaveAsync();
            return true;
        }
        if (key == VirtualKey.R && !controlDown)
        {
            if (!repeat)
                target.Rotate(shiftDown ? -1 : 1);
            return true;
        }

        if (key == VirtualKey.C && !controlDown && !shiftDown)
        {
            if (!repeat)
                CompareRequested?.Invoke();
            return true;
        }

        if (key == VirtualKey.B && !controlDown && !shiftDown)
        {
            if (!repeat)
                BackgroundRequested?.Invoke();
            return true;
        }

        if (key == VirtualKey.S && !controlDown && !shiftDown)
        {
            if (!repeat)
                Selection?.Toggle();
            return true;
        }

        if (key == VirtualKey.T && !controlDown && !shiftDown)
        {
            if (!repeat)
                Text?.Toggle();
            return true;
        }

        if (key == VirtualKey.A && controlDown && !shiftDown)
            return Text?.TrySelectAll() == true;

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
        _drag.End(e.Pointer.PointerId);
        if (!_drag.Begin(e.Pointer.PointerId, point.Position.X, _scrollViewer.HorizontalOffset, point.Position.Y))
            return;
        _pressedFile = e.OriginalSource is FrameworkElement { DataContext: ImageFilmstripItem item }
            && ImageFilmstripList.ContainerFromItem(item) is FrameworkElement tile
            && _transfer.Capture(item.Path) is { } offer
            ? Prepare(offer, tile, e.GetCurrentPoint(null).Position) : null;
        if (!e.Handled && !ImageFilmstripList.CapturePointer(e.Pointer))
            _drag.End(e.Pointer.PointerId);
    }

    private PreparedFileDrag Prepare(FileTransferOffer offer, FrameworkElement tile, Windows.Foundation.Point held)
    {
        FrameworkElement shown = FindDescendant<Image>(tile) is { ActualWidth: > 0, ActualHeight: > 0 } image ? image : tile;
        return Prepare(
            offer, shown.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, shown.ActualWidth, shown.ActualHeight)), held);
    }

    private void OnImageFilmstripPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(ImageFilmstripList);
        if (!point.Properties.IsLeftButtonPressed)
        {
            // An item keeps its own press, so a release outside the strip may never arrive here.
            _drag.End(e.Pointer.PointerId);
            return;
        }
        if (_pressedFile is { Ready: true } drag && _drag.TryExport(e.Pointer.PointerId, point.Position.X, point.Position.Y))
        {
            e.Handled = true;
            ImageFilmstripList.ReleasePointerCapture(e.Pointer);
            _ = _transfer.RunAsync(ImageFilmstripList, point, drag);
            return;
        }
        if (_scrollViewer is null || _drag.Move(e.Pointer.PointerId, point.Position.X) is not { } offset)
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

        foreach (var (root, image) in _images)
        {
            if (IsShown(root, image) && IsPointInside(e.GetCurrentPoint(root).Position, root))
            {
                image.OnPointerWheelChanged(e);
                return;
            }
        }
    }

    private static bool IsShown(FrameworkElement root, ImageViewPresenter image)
        => image.HasContent && root.Visibility == Visibility.Visible;

    private static bool IsPointInside(Windows.Foundation.Point point, FrameworkElement element)
        => point.X >= 0 && point.Y >= 0 && point.X < element.ActualWidth && point.Y < element.ActualHeight;

    public bool OnWindowMouseWheel(int delta, int clientPixelX, int clientPixelY, bool controlDown)
    {
        double scale = layout.RasterizationScale;
        var rootPoint = new Windows.Foundation.Point(clientPixelX / scale, clientPixelY / scale);

        if (ImageFilmstrip.Visibility == Visibility.Visible && TryGetPointInElement(rootPoint, ImageFilmstrip, out _))
        {
            return ScrollFilmstrip(delta);
        }

        if (InfoRail.Visibility == Visibility.Visible && TryGetPointInElement(rootPoint, InfoRail, out _))
            return false;

        foreach (var (root, image) in _images)
        {
            if (!IsShown(root, image) || !TryGetPointInElement(rootPoint, root, out var imagePoint))
                continue;
            image.OnMouseWheel(delta, imagePoint, controlDown);
            return true;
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
