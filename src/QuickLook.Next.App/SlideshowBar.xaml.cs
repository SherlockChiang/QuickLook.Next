using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>The selection bar starts a show. Only this overlay remains on screen while it plays.</summary>
internal sealed partial class SlideshowBar : UserControl
{
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(2) };
    private SelectionSlideshow? _player;
    private CancellationTokenSource? _preparing;
    private readonly MouseMotion _mouse = new();
    private bool _overControls;

    public SlideshowBar()
    {
        InitializeComponent();
        Label(Previous, UiStrings.Get("SlideshowPrevious"));
        Label(Next, UiStrings.Get("SlideshowNext"));
        Label(Exit, UiStrings.Get("SlideshowExit"));
        Controls.PointerEntered += (_, _) => { _overControls = true; Reveal(); };
        Controls.PointerExited += (_, _) => { _overControls = false; Reveal(); };
        Controls.LostFocus += (_, _) => { if (Controls.Visibility == Visibility.Visible) Reveal(); };
        _hide.Tick += (_, _) =>
        {
            _hide.Stop();
            if (!_overControls && _player is { Active: true, Paused: false } && !ContainsKeyboardFocus())
                Controls.Visibility = Visibility.Collapsed;
        };
        Unloaded += (_, _) => Stop();
    }

    public bool Active => _player?.Active == true;

    public void Attach(
        SelectionBar selection, UIElement root, PreviewSession session, PreviewWindowLayout layout,
        ShellNavigationController navigation, Func<bool> ready, Action<bool> setShowing, Action<string> status)
    {
        var player = new SelectionSlideshow(session, navigation.SelectFileAsync, ready);
        _player = player;
        void Unavailable() => status(UiStrings.Get("SlideshowUnavailable"));
        player.Exhausted += Unavailable;
        player.Changed += () =>
        {
            DisplayAwake.Set(player is { Active: true, Paused: false });
            if (player.Active != (Visibility == Visibility.Visible))
            {
                Visibility = player.Active ? Visibility.Visible : Visibility.Collapsed;
                setShowing(player.Active);
                if (!player.Active)
                {
                    _hide.Stop();
                    _overControls = false;
                    layout.ExitFullscreen();
                    return;
                }
                if (!layout.IsFullscreen)
                    layout.ToggleFullscreen();
                if (!layout.IsFullscreen)
                {
                    player.Stop();
                    return;
                }
                Reveal();
            }
            if (!player.Active)
                return;
            if (!player.Moving)
                Counter.Text = $"{player.Number} / {player.Count}";
            PlayIcon.Glyph = player.Paused ? "\uE768" : "\uE769";
            Label(Playback, UiStrings.Get(player.Paused ? "SlideshowResume" : "SlideshowPause"));
            Interval.Content = UiStrings.Format(UiStrings.Get("SlideshowSeconds"), player.Seconds);
            Label(Interval, UiStrings.Format(UiStrings.Get("SlideshowInterval"), player.Seconds));
        };
        selection.SlideshowRequested += async () =>
        {
            if (Active || _preparing is not null || !navigation.BrowsingSelection || !ready()
                || !session.TryBeginFileAction(out var snapshot))
                return;
            using var preparing = CancellationTokenSource.CreateLinkedTokenSource(snapshot.Token);
            _preparing = preparing;
            string[] paths = session.Selection;
            try
            {
                var local = await SelectionSlideshow.LocalImagesAsync(paths, preparing.Token);
                if (!preparing.IsCancellationRequested && session.IsCurrentContent(snapshot)
                    && ReferenceEquals(paths, session.Selection) && !player.Start(paths, local))
                    Unavailable();
            }
            catch (OperationCanceledException) when (preparing.IsCancellationRequested) { }
            catch (Exception ex)
            {
                DiagLog.Write("App", "slideshow start failed: " + ex.GetType().Name);
                player.Stop();
                if (session.IsCurrentContent(snapshot))
                    Unavailable();
            }
            finally { _preparing = null; }
        };
        layout.FullscreenChanged += fullscreen =>
        {
            if (!fullscreen)
                Stop();
        };
        root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (Active && (e.GetCurrentPoint(root).Properties.IsRightButtonPressed
                || e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift)))
                Pause();
        }), true);
        root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            // Each slide reports the resting mouse again.
            if (Active && _mouse.IsReal(e))
                Reveal();
        }), true);
    }

    public void Pause()
    {
        _preparing?.Cancel();
        if (_player is { Active: true, Paused: false })
            Toggle();
    }

    public void OnLoading(string path)
    {
        _preparing?.Cancel();
        _player?.OnLoading(path);
    }

    public bool Stop()
    {
        bool preparing = _preparing is not null;
        _preparing?.Cancel();
        return _player?.Stop() == true || preparing;
    }

    public bool TryKey(VirtualKey key, bool repeat)
    {
        if (!Active)
            return false;
        switch (key)
        {
            case VirtualKey.Space:
                if (!repeat)
                    Toggle();
                break;
            case VirtualKey.Left or VirtualKey.Up or VirtualKey.PageUp:
                if (!repeat)
                    Step(-1);
                break;
            case VirtualKey.Right or VirtualKey.Down or VirtualKey.PageDown:
                if (!repeat)
                    Step(1);
                break;
            case VirtualKey.Tab:
                Reveal();
                return false;
            case VirtualKey.Enter:
                return !ContainsKeyboardFocus();
            case VirtualKey.Delete or VirtualKey.C or VirtualKey.S or VirtualKey.T:
                break;
            default:
                return false;
        }
        return true;
    }

    private void Reveal()
    {
        if (!Active)
            return;
        Controls.Visibility = Visibility.Visible;
        _hide.Stop();
        if (!_overControls && !_player!.Paused)
            _hide.Start();
    }

    // WinUI can move pointer focus to the first visible button as the selection bar disappears.
    private bool ContainsKeyboardFocus()
        => XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is Button { FocusState: FocusState.Keyboard } button
            && (button == Previous || button == Playback || button == Next || button == Interval || button == Exit);

    private static void Label(Button button, string label)
    {
        ToolTipService.SetToolTip(button, label);
        AutomationProperties.SetName(button, label);
    }

    private void Toggle()
    {
        _player!.TogglePause();
        Reveal();
    }

    private void Step(int direction)
    {
        _ = _player!.StepAsync(direction);
        Reveal();
    }

    private void PreviousClick(object sender, RoutedEventArgs e) => Step(-1);
    private void NextClick(object sender, RoutedEventArgs e) => Step(1);
    private void PlaybackClick(object sender, RoutedEventArgs e) => Toggle();
    private void ExitClick(object sender, RoutedEventArgs e) => Stop();
    private void IntervalClick(object sender, RoutedEventArgs e)
    {
        _player!.CycleInterval();
        Reveal();
    }
}
