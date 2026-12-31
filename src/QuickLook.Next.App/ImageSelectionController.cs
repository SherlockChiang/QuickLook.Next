using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>
/// Selecting a part of the shown image to copy or save it: with its key or menu item, or by dragging with Shift
/// held. While it is on, the mouse draws and changes the rectangle instead of moving the image; the
/// wheel still zooms. It ends with the copy or the new file, with Escape and with the preview.
/// </summary>
internal sealed class ImageSelectionController
{
    private readonly ImageSelectionLayer _layer;
    private readonly FrameworkElement _host;
    private readonly PreviewImageInput _input;
    private readonly AnimatedImagePreviewPresenter _animated;
    private readonly Func<ImageRegion?, Task<bool>> _copy;
    private readonly Func<ImageRegion?, Task<bool>> _save;
    private readonly Action _playbackChanged;
    private readonly Action<FrameworkElement, string, AutomationNotificationKind, AutomationNotificationProcessing> _announce;
    private ImageRegionSelector? _selector;
    private ImageViewPresenter? _image;
    private FrameworkElement? _root;
    private UIElement? _captured;
    private bool _paused;
    private bool _byDrag;

    /// <param name="host">The parent of the layer and of the images.</param>
    /// <param name="copy">Copies a part of the image, or without one the whole.</param>
    /// <param name="save">Saves the same as a file.</param>
    public ImageSelectionController(
        ImageSelectionLayer layer, FrameworkElement host, PreviewImageInput input,
        RasterPreviewPresenter raster, AnimatedImagePreviewPresenter animated,
        Func<ImageRegion?, Task<bool>> copy, Func<ImageRegion?, Task<bool>> save, Action playbackChanged,
        Action<FrameworkElement, string, AutomationNotificationKind, AutomationNotificationProcessing> announce)
    {
        (_layer, _host, _input, _animated) = (layer, host, input, animated);
        (_copy, _save, _playbackChanged, _announce) = (copy, save, playbackChanged, announce);
        raster.ViewChanged += Follow;
        animated.ViewChanged += Follow;
        layer.CopyRequested += () => _ = CopyAsync();
        layer.SaveRequested += () => _ = SaveAsync();
        layer.CancelRequested += End;
        layer.TextRequested += () => input.Text?.Toggle();
        layer.PointerPressed += (_, e) => Press(layer, e);
        layer.DoubleTapped += OnDoubleTapped;
        AttachDrag(layer);
    }

    public bool IsActive => _selector is not null;
    public bool HasArea => _selector?.HasArea == true;

    public ImageTextRegion? CaptureTextRegion() => _selector?.CaptureTextRegion();

    /// <summary>A drag that began on an image stays with it, although the layer now covers the image.</summary>
    public void AttachDrag(UIElement source)
    {
        source.PointerMoved += (_, e) => Drag(source, e);
        source.PointerReleased += (_, e) =>
        {
            if (Release(source))
                source.ReleasePointerCapture(e.Pointer);
        };
        source.PointerCanceled += (_, _) => Release(source);
        source.PointerCaptureLost += (_, _) => Release(source);
    }

    public void Toggle()
    {
        if (IsActive)
            End();
        else
            Begin();
    }

    /// <summary>Shift and a drag select at once. Anything else on the image is left to it.</summary>
    public bool TryPress(UIElement source, IImageInputTarget target, PointerRoutedEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift) || !ReferenceEquals(target, _input.Active)
            || !e.GetCurrentPoint(source).Properties.IsLeftButtonPressed)
            return false;
        bool byDrag = !IsActive;
        if (byDrag)
            Begin();
        Press(source, e);
        _byDrag = byDrag;
        if (byDrag && _captured is null)
            End();
        return IsActive;
    }

    /// <summary>Copies the selected part, or the whole image without one.</summary>
    public Task CopyAsync() => UseAsync(_copy);

    /// <summary>Saves the selected part, or the whole image without one.</summary>
    public Task SaveAsync() => UseAsync(_save);

    private async Task UseAsync(Func<ImageRegion?, Task<bool>> use)
    {
        ImageRegionSelector? selector = _selector;
        bool done = await use(selector?.ToRegion());
        if (done && selector is not null && ReferenceEquals(selector, _selector))
            End();
    }

    /// <summary>Enter belongs to the selection while there is one, even before it has a size.</summary>
    public bool TryAccept()
    {
        if (!IsActive)
            return false;
        if (HasArea)
            _ = CopyAsync();
        return true;
    }

    public bool TryEnd()
    {
        if (!IsActive)
            return false;
        End();
        return true;
    }

    public void End()
    {
        if (!IsActive)
            return;
        (_selector, _image, _root, _captured) = (null, null, null, null);
        _input.Text?.CancelChangedRegion();
        _layer.Hide();
        if (_paused && _animated.HasImage && _animated.IsPlaybackPaused)
        {
            _animated.TogglePlayback();
            _playbackChanged();
        }
        _paused = _byDrag = false;
    }

    private void Begin()
    {
        if (_input.Active is not ImageViewPresenter image || _input.RootOf(image) is not { } root)
            return;
        _input.Text?.End();
        (_image, _root) = (image, root);
        _layer.CanReadText = !ReferenceEquals(image, _animated);
        _selector = new ImageRegionSelector(image.View);
        // The selected frame has to stay on screen until it is copied or saved.
        _paused = ReferenceEquals(image, _animated) && _animated.CanTogglePlayback && !_animated.IsPlaybackPaused;
        if (_paused)
        {
            _animated.PausePlayback();
            _playbackChanged();
        }
        _layer.ShowCursor(ImageRegionGrip.Outside);
        Follow();
        _announce(
            _layer, UiStrings.Get("ImageRegionHint"),
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent);
    }

    /// <summary>The rectangle belongs to the image, so it goes where the image goes.</summary>
    private void Follow()
    {
        if (_selector is not { } selector)
            return;
        if (_input.BoundsOf(_image!, _host) is not { } bounds)
        {
            End();
            return;
        }
        _input.Text?.CancelChangedRegion();
        _layer.Show(
            bounds, selector.Rect,
            selector.Area is { } area
                ? UiStrings.Format(UiStrings.Get("ImageMetadataDimensionsFormat"), area.Width, area.Height)
                : "");
    }

    private void Press(UIElement source, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_root);
        if (_selector is not { } selector || !point.Properties.IsLeftButtonPressed || !source.CapturePointer(e.Pointer))
            return;
        _captured = source;
        selector.Press(point.Position.X, point.Position.Y);
        e.Handled = true;
    }

    private void Drag(UIElement source, PointerRoutedEventArgs e)
    {
        if (_selector is not { } selector)
            return;
        Windows.Foundation.Point at = e.GetCurrentPoint(_root).Position;
        if (!ReferenceEquals(source, _captured))
        {
            _layer.ShowCursor(selector.HitTest(at.X, at.Y));
            return;
        }
        selector.Drag(at.X, at.Y);
        Follow();
        e.Handled = true;
    }

    private bool Release(UIElement source)
    {
        if (_selector is not { } selector || !ReferenceEquals(source, _captured))
            return false;
        _captured = null;
        selector.Release();
        // A click with Shift held is not a wish to select anything.
        if (_byDrag && !selector.HasArea)
            End();
        _byDrag = false;
        Follow();
        return true;
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        Windows.Foundation.Point at = e.GetPosition(_root);
        if (_selector?.HitTest(at.X, at.Y) == ImageRegionGrip.Inside)
            _ = CopyAsync();
        e.Handled = true;
    }
}
