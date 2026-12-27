using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace QuickLook.Next.App;

/// <summary>
/// Takes the bar off a playing video, and brings it back for the pointer and the keys.
/// </summary>
internal sealed class MediaControlsFader
{
    private const long IdleDelay = 2500;
    private const long LeaveDelay = 400;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(200);

    private readonly Grid _panel;
    private readonly MediaTransportBar _bar;
    private readonly Func<object?, bool> _isPicture;
    private readonly DispatcherQueueTimer _timer;
    private MediaSlot? _slot;
    private NativePoint _lastPointer;
    private object? _passedFocus;
    private long _hidesAt;
    private bool _pointerDown;
    private bool _isShown = true;

    /// <param name="isPicture">Tells the picture from the controls on top of it.</param>
    public MediaControlsFader(
        Grid panel, MediaTransportBar bar, IEnumerable<MediaSlot> slots, Func<object?, bool> isPicture)
    {
        _panel = panel;
        _bar = bar;
        _isPicture = isPicture;
        _timer = panel.DispatcherQueue.CreateTimer();
        _timer.Interval = CheckInterval;
        _timer.Tick += (_, _) => OnTick();
        panel.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);
        panel.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), handledEventsToo: true);
        panel.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), handledEventsToo: true);
        panel.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnPointerReleased), handledEventsToo: true);
        panel.PointerExited += OnPointerExited;
        bar.GotFocus += (_, _) => Wake();
        FocusManager.GotFocus += (_, _) => _passedFocus = null;
        foreach (MediaSlot slot in slots)
            slot.PlaybackChanged += OnPlaybackChanged;
    }

    /// <summary>
    /// Turns to the file that is now shown. What follows a video whose bar was out of the way starts
    /// without it too.
    /// </summary>
    public void Follow(MediaSlot slot, bool continues)
    {
        _slot = slot;
        _pointerDown = false;
        _bar.Follow(slot);
        if (!continues || _isShown || !slot.ShowsPicture)
            Wake();
    }

    /// <summary>The bar stays as it is while the last picture waits for the next one.</summary>
    public void Hold()
    {
        _slot = null;
        _timer.Stop();
        _bar.Freeze();
    }

    public void Close()
    {
        _slot = null;
        _timer.Stop();
        _bar.Close();
    }

    /// <summary>Shows the bar until nothing happened for a while.</summary>
    public void Wake()
    {
        if (_slot is null)
            return;
        Show(true);
        HideAfter(IdleDelay);
        _timer.Start();
    }

    private void HideAfter(long delay) => _hidesAt = Environment.TickCount64 + delay;

    private void OnTick()
    {
        if (_slot is not { IsPlaying: true } slot)
        {
            // Playback starts the wait again.
            _timer.Stop();
            return;
        }
        if (MediaPlaybackPolicy.KeepsControls(slot.ShowsPicture, _pointerDown, IsKeyboardInBar(), HasOpenMenu()))
            HideAfter(IdleDelay);
        if (Environment.TickCount64 >= _hidesAt)
            Show(false);
    }

    private void Show(bool show)
    {
        if (!show)
            _timer.Stop();
        if (_isShown == show)
            return;
        _isShown = show;
        _bar.Show(show);
    }

    private void OnPlaybackChanged(MediaSlot slot)
    {
        if (slot != _slot)
            return;
        if (slot.IsPaused)
            Wake();
        else if (_isShown && slot.IsPlaying)
            Wake();
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        _pointerDown = e.Pointer.IsInContact;
        // The picture also reports a pointer that rests while the window changes below it.
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse)
        {
            if (!GetCursorPos(out NativePoint at) || at == _lastPointer)
                return;
            _lastPointer = at;
        }
        Wake();
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _pointerDown = true;
        _passedFocus = FocusManager.GetFocusedElement(_panel.XamlRoot);
        Wake();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _pointerDown = false;
        Wake();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        Point at = e.GetCurrentPoint(_panel).Position;
        if (new Rect(0, 0, _panel.ActualWidth, _panel.ActualHeight).Contains(at))
            return;
        if (_isShown && _slot is not null)
            HideAfter(LeaveDelay);
    }

    /// <summary>
    /// Whether an element was reached with Tab. A button keeps that state when it is clicked afterwards,
    /// although the mouse is in use by then.
    /// </summary>
    public bool HasKeyboardFocus(object? element)
        => element is Control { FocusState: FocusState.Keyboard } && !ReferenceEquals(element, _passedFocus);

    /// <summary>Someone who moves through the buttons with Tab has to see where they are.</summary>
    private bool IsKeyboardInBar()
        => FocusManager.GetFocusedElement(_panel.XamlRoot) is { } focused
            && HasKeyboardFocus(focused) && !_isPicture(focused);

    private bool HasOpenMenu()
        => VisualTreeHelper.GetOpenPopupsForXamlRoot(_panel.XamlRoot).Any(popup => popup.Child is not ToolTip);

    private readonly record struct NativePoint(int X, int Y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
}
