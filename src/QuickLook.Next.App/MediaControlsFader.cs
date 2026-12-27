using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace QuickLook.Next.App;

/// <summary>
/// Takes the timeline and the buttons off a playing video, and brings them back for the pointer and the keys.
/// The player could do this itself, but it leaves them on screen for good once one of them has the focus,
/// and shows them again for every file.
/// </summary>
internal sealed class MediaControlsFader
{
    private const long IdleDelay = 2500;
    private const long LeaveDelay = 400;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(200);

    private readonly Grid _panel;
    private readonly MediaSlot[] _slots;
    private readonly Func<object?, bool> _isPicture;
    private readonly DispatcherQueueTimer _timer;
    private MediaSlot? _slot;
    private NativePoint _lastPointer;
    private long _hidesAt;
    private bool _pointerDown;
    private bool _isShown = true;

    /// <param name="isPicture">Tells the picture from the controls on top of it.</param>
    public MediaControlsFader(Grid panel, MediaSlot[] slots, Func<object?, bool> isPicture)
    {
        _panel = panel;
        _slots = slots;
        _isPicture = isPicture;
        _timer = panel.DispatcherQueue.CreateTimer();
        _timer.Interval = CheckInterval;
        _timer.Tick += (_, _) => OnTick();
        panel.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);
        panel.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), handledEventsToo: true);
        panel.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), handledEventsToo: true);
        panel.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnPointerReleased), handledEventsToo: true);
        panel.PointerExited += OnPointerExited;
        foreach (MediaSlot slot in slots)
        {
            slot.PlaybackChanged += OnPlaybackChanged;
            slot.Controls.GotFocus += (_, _) => Wake();
        }
    }

    /// <summary>
    /// Turns to the file that is now shown, or to none. What follows a video whose controls were out of
    /// the way starts without them too.
    /// </summary>
    public void Follow(MediaSlot? slot, bool continues = false)
    {
        _slot = slot;
        _pointerDown = false;
        if (slot is null)
            _timer.Stop();
        else if (!continues || _isShown || !slot.ShowsPicture)
            Wake();
    }

    /// <summary>Shows the controls until nothing happened for a while.</summary>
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
        if (MediaPlaybackPolicy.KeepsControls(slot.ShowsPicture, _pointerDown, HasKeyboardFocus(), HasOpenMenu()))
            HideAfter(IdleDelay);
        if (Environment.TickCount64 >= _hidesAt)
            Show(false);
        else
            slot.Controls.KeepTimelineMoving();
    }

    /// <summary>Both players look the same, so that nothing moves when one replaces the other.</summary>
    private void Show(bool show)
    {
        if (!show)
            _timer.Stop();
        _isShown = show;
        foreach (MediaSlot slot in _slots)
            slot.Controls.ShowBar(show);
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

    /// <summary>Someone who moves through the buttons with Tab has to see where they are.</summary>
    private bool HasKeyboardFocus()
        => FocusManager.GetFocusedElement(_panel.XamlRoot) is Control { FocusState: FocusState.Keyboard } focused
            && !_isPicture(focused);

    private bool HasOpenMenu()
        => VisualTreeHelper.GetOpenPopupsForXamlRoot(_panel.XamlRoot).Any(popup => popup.Child is not ToolTip);

    private readonly record struct NativePoint(int X, int Y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
}
