using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>
/// Recognizing the text of the shown image. It is marked on the image, where the mouse selects it like
/// text; or the text of a selected part is copied at once. RasterHost reads it with Windows itself.
/// </summary>
internal sealed class ImageTextController
{
    private readonly ImageTextLayer _layer;
    private readonly FrameworkElement _host;
    private readonly PreviewImageInput _input;
    private readonly AnimatedImagePreviewPresenter _animated;
    private readonly PreviewSession _session;
    private readonly CancellationToken _lifetime;
    private readonly Func<RasterHostSupervisor> _getHost;
    private readonly Action<string> _showStatus;
    private readonly Action<string> _setClipboard;
    private readonly Action<FrameworkElement, string, AutomationNotificationKind, AutomationNotificationProcessing> _announce;
    private ImageViewPresenter? _image;
    private CancellationTokenSource? _reading;
    private ImageTextRegion? _readingRegion;
    private ImageTextSelector? _selector;
    private ImageText? _text;
    private int _turns;
    private Windows.Foundation.Point? _pressed;
    private bool _dragging;

    /// <param name="host">The parent of the layer and of the images.</param>
    public ImageTextController(
        ImageTextLayer layer, FrameworkElement host, PreviewImageInput input,
        RasterPreviewPresenter raster, AnimatedImagePreviewPresenter animated,
        PreviewSession session, CancellationToken lifetime, Func<RasterHostSupervisor> getHost, Action<string> showStatus,
        Action<FrameworkElement, string, AutomationNotificationKind, AutomationNotificationProcessing> announce)
    {
        (_layer, _host, _input, _animated) = (layer, host, input, animated);
        (_session, _lifetime, _getHost, _showStatus, _announce) = (session, lifetime, getHost, showStatus, announce);
        _setClipboard = static text =>
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        };
        raster.ViewChanged += Follow;
        layer.CopyRequested += () => TryCopy();
        layer.CloseRequested += End;
        layer.PointerPressed += OnPointerPressed;
        layer.PointerMoved += OnPointerMoved;
        layer.PointerReleased += (_, e) =>
        {
            Release();
            layer.ReleasePointerCapture(e.Pointer);
        };
        layer.PointerCanceled += (_, _) => Release();
        layer.PointerCaptureLost += (_, _) => Release();
        layer.DoubleTapped += OnDoubleTapped;
    }

    public bool IsActive => _image is not null;

    /// <summary>With a part of the image selected, its text is copied. Otherwise the text of the image shows or goes.</summary>
    public void Toggle()
    {
        if (IsActive)
            End();
        else if (ReferenceEquals(_input.Active, _animated))
            _showStatus(UiStrings.Get("ImageTextAnimation"));
        else if (_input.Active is not ImageViewPresenter image)
            return;
        else if (_input.Selection?.CaptureTextRegion() is { } region)
            _ = CopyRegionAsync(region);
        else
            _ = ShowAsync(image);
    }

    /// <summary>Copies the selected text, or all of it.</summary>
    public bool TryCopy()
    {
        if (!IsActive)
            return false;
        if (_selector is { } selector)
            Copy(selector.Text, _text!.Truncated);
        return true;
    }

    public bool TrySelectAll()
    {
        if (!IsActive)
            return false;
        _selector?.SelectAll();
        ShowSelection();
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
        _reading?.Cancel();
        if (!IsActive)
            return;
        (_image, _reading, _readingRegion, _selector, _text, _pressed) = (null, null, null, null, null, null);
        _layer.Hide();
    }

    private async Task ShowAsync(ImageViewPresenter image)
    {
        _input.Selection?.End();
        _reading?.Cancel();
        (_image, _turns, _selector, _text) = (image, image.View.QuarterTurns, null, null);
        _layer.ShowBusy();
        _layer.ShowCursor(overText: false);
        Follow();
        (int width, int height) = image.View.SourcePixels;
        (bool current, ImageText? text) = await ReadAsync(
            ImageTextBudget.Region(width, height, 0, 0, width, height), _turns);
        if (!current)
            return;
        if (text is null)
        {
            End();
            return;
        }
        (_text, _selector) = (text, new ImageTextSelector(text));
        _layer.ShowLines(_selector.Boxes(selected: false), _selector.Text);
        ShowSelection();
        _announce(
            _layer, Describe(text),
            AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent);
    }

    // Cancel at the first change, even if a later edit or rotation restores the original rectangle.
    public void CancelChangedRegion()
    {
        if (_readingRegion is { } region && _input.Selection?.CaptureTextRegion() != region)
            _reading?.Cancel();
    }

    private async Task CopyRegionAsync(ImageTextRegion region)
    {
        (bool current, ImageText? text) = await ReadAsync(region.Region, region.QuarterTurns, region);
        if (!current || text is null || _input.Selection?.CaptureTextRegion() != region)
            return;
        Copy(ImageTextMerger.Join(text.Lines), text.Truncated);
        _input.Selection?.End();
    }

    /// <returns>Whether anyone still waits for it, and the text unless there is none, which the user is told.</returns>
    private async Task<(bool Current, ImageText? Text)> ReadAsync(
        ImageRegion region, int quarterTurns, ImageTextRegion? selection = null)
    {
        _reading?.Cancel();
        if (_session.CurrentRequestId is not { } requestId)
            return (true, null);
        int generation = _session.Generation;
        CancellationToken session = _session.Token;
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(session, _lifetime);
        (_reading, _readingRegion) = (reading, selection);
        string message = "ImageTextNone";
        ImageText? text = null;
        try
        {
            text = await _getHost().ReadImageTextAsync(requestId, region, quarterTurns, reading.Token);
            if (text is null)
                message = "ImageTextUnavailable";
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "text recognition failed: " + ex.GetType().Name + ": " + ex.Message);
            message = "ImageTextFailed";
        }
        bool latest = ReferenceEquals(_reading, reading);
        if (latest)
            (_reading, _readingRegion) = (null, null);
        if (!latest || reading.IsCancellationRequested || !_session.IsCurrent(generation, session))
            return (false, null);
        if (selection is not null && _input.Selection?.CaptureTextRegion() != selection)
            return (false, null);
        if (text is { Lines.Count: > 0 })
            return (true, text);
        _showStatus(UiStrings.Get(message));
        return (true, null);
    }

    private void Copy(string text, bool truncated)
    {
        try
        {
            _setClipboard(text);
            _showStatus(UiStrings.Format(UiStrings.Get(truncated ? "ImageTextPartialCopiedFormat" : "ImageTextCopiedFormat"), Count(text)));
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "copy recognized text failed: " + ex.GetType().Name);
            _showStatus(UiStrings.Get("ImageTextFailed"));
        }
    }

    private static string Describe(ImageText text) => UiStrings.Format(
        UiStrings.Get(text.Truncated ? "ImageTextPartialFormat" : "ImageTextLinesFormat"), text.Lines.Count);

    private static int Count(string text) => text.Count(c => !char.IsWhiteSpace(c));

    /// <summary>The marks belong to the image, so they go where it goes. Turned, it may read differently.</summary>
    private void Follow()
    {
        if (_image is not { } image)
            return;
        if (_input.BoundsOf(image, _host) is not { } bounds)
        {
            End();
            return;
        }
        if (_turns != image.View.QuarterTurns)
        {
            _ = ShowAsync(image);
            return;
        }
        ImageViewLayout layout = image.View.Layout();
        _layer.Follow(
            bounds, layout, layout.Width / (_text?.Width ?? layout.Width), layout.Height / (_text?.Height ?? layout.Height),
            part =>
            {
                if (_selector is not { } selector)
                    return false;
                (double left, double top) = ToText(new Windows.Foundation.Point(part.Left, part.Top));
                (double right, double bottom) = ToText(new Windows.Foundation.Point(part.Right, part.Bottom));
                return selector.Touches(left, top, right, bottom);
            });
    }

    private void ShowSelection()
    {
        if (_selector is not { } selector)
            return;
        _layer.ShowSelection(
            selector.Boxes(selected: true),
            selector.HasSelection
                ? UiStrings.Format(UiStrings.Get("ImageTextSelectedFormat"), Count(selector.Text))
                : Describe(_text!),
            UiStrings.Get(selector.HasSelection ? "CopySelectedImageText" : "CopyAllImageText"));
        Follow();
    }

    private (double X, double Y) ToText(Windows.Foundation.Point point)
    {
        ImageViewLayout layout = _image!.View.Layout();
        return ((point.X - layout.Left) * _text!.Width / layout.Width, (point.Y - layout.Top) * _text.Height / layout.Height);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_layer);
        if (_selector is not { } selector || !point.Properties.IsLeftButtonPressed || !_layer.CapturePointer(e.Pointer))
            return;
        (_pressed, _dragging) = (point.Position, false);
        (double x, double y) = ToText(point.Position);
        selector.Press(x, y, extend: e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift));
        ShowSelection();
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_selector is not { } selector)
            return;
        Windows.Foundation.Point at = e.GetCurrentPoint(_layer).Position;
        (double x, double y) = ToText(at);
        if (_pressed is not { } pressed)
        {
            _layer.ShowCursor(selector.IsOver(x, y));
            return;
        }
        // A hand rarely holds a mouse quite still while it clicks.
        _dragging |= Math.Abs(at.X - pressed.X) >= 4 || Math.Abs(at.Y - pressed.Y) >= 4;
        if (_dragging)
        {
            selector.Drag(x, y);
            ShowSelection();
        }
        e.Handled = true;
    }

    private void Release() => _pressed = null;

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_selector is not { } selector)
            return;
        (double x, double y) = ToText(e.GetPosition(_layer));
        selector.SelectLine(x, y);
        ShowSelection();
    }
}
