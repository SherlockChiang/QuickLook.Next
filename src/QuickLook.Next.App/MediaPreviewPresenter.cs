using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Core;
using Windows.Media.Playback;
using VirtualKey = Windows.System.VirtualKey;

namespace QuickLook.Next.App;

/// <summary>
/// Plays the previewed media file. The next video opens in a second player out of sight and takes over
/// once its first picture is there. Until then the last one stands still, so nothing goes dark between them.
/// </summary>
internal sealed class MediaPreviewPresenter
{
    // A file that needs longer, such as one on a slow share, is left to the player and its progress bar.
    private static readonly TimeSpan PrepareLimit = TimeSpan.FromSeconds(2);
    // After this the picture of the last file would look like an answer, so the loading view takes over.
    private static readonly TimeSpan HoldLimit = TimeSpan.FromMilliseconds(700);

    // Two players are not always drawn in the same frame, so the covered one goes a little later.
    private static readonly TimeSpan CoveredLifetime = TimeSpan.FromMilliseconds(80);

    private readonly Grid _panel;
    private readonly Thickness _panelMargin;
    private readonly MediaSlot[] _slots;
    private readonly Action<string?> _showStatus;
    private readonly Action _toggleFullscreen;
    private readonly AudioWaveformPresenter _waveform;
    private readonly MediaControlsFader _controls;
    private readonly DispatcherQueueTimer _holdTimer;
    private readonly DispatcherQueueTimer _coveredTimer;
    private MediaSlot? _shown;
    private MediaSlot? _covered;
    private MediaSlot? _prepared;
    private PreviewReady? _ready;
    private bool _repeats;
    private bool _isFullscreen;
    private bool _reportsMissingSound;

    public event Action<string, PreviewFailure>? MediaFailed;
    /// <summary>The player opened the file after it was shown, and knows more about it than its index did.</summary>
    public event Action<PreviewReady>? DetailsKnown;
    /// <summary>The next video takes longer than a still picture of the last one may stay.</summary>
    public event Action? HoldExpired;

    public MediaPreviewPresenter(
        Grid panel,
        AudioWaveformView waveform,
        RasterHostSupervisor rasterHost,
        Action<string?> showStatus,
        Action toggleFullscreen)
    {
        _panel = panel;
        _panelMargin = panel.Margin;
        _showStatus = showStatus;
        _toggleFullscreen = toggleFullscreen;
        _slots = [.. panel.Children.OfType<MediaPlayerElement>().Select(element => new MediaSlot(element))];
        // Sound is never prepared out of sight, so it always plays in the first slot.
        _waveform = new AudioWaveformPresenter(waveform, _slots[0].Player.PlaybackSession, rasterHost);
        foreach (MediaSlot slot in _slots)
        {
            slot.Opened += OnOpened;
            slot.Failed += OnFailed;
            slot.Controls.FullscreenRequested += toggleFullscreen;
        }
        _controls = new MediaControlsFader(panel, _slots, IsPicture);
        panel.AddHandler(UIElement.TappedEvent, new TappedEventHandler(OnTapped), handledEventsToo: true);
        panel.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler(OnDoubleTapped), handledEventsToo: true);
        _holdTimer = CreateTimer(HoldLimit, EndHold);
        _coveredTimer = CreateTimer(CoveredLifetime, CloseCovered);
    }

    private DispatcherQueueTimer CreateTimer(TimeSpan interval, Action elapsed)
    {
        DispatcherQueueTimer timer = _panel.DispatcherQueue.CreateTimer();
        timer.Interval = interval;
        timer.IsRepeating = false;
        timer.Tick += (_, _) => elapsed();
        return timer;
    }

    /// <summary>The last video stands still until the next one has a picture.</summary>
    public bool IsHolding { get; private set; }

    public bool IsActive => _shown is not null && !IsHolding && _panel.Visibility == Visibility.Visible;

    /// <summary>Keeps the shown video on screen for a file that is about to be opened, if there is one.</summary>
    public bool TryHold()
    {
        CloseCovered();
        _prepared?.Close();
        _prepared = null;
        if (_shown is not { ShowsPicture: true } shown || _panel.Visibility != Visibility.Visible)
            return false;
        _controls.Follow(null);
        shown.Player.Pause();
        LeaveShown();
        IsHolding = true;
        _holdTimer.Start();
        return true;
    }

    /// <summary>Opens a video out of sight and returns when its first picture is there.</summary>
    /// <returns>What the player knows about it so far, or null if it needs longer.</returns>
    public async Task<MediaFacts?> PrepareAsync(string path, CancellationToken token)
    {
        MediaSlot slot = _slots.First(candidate => candidate != _shown);
        _prepared = slot;
        _panel.Visibility = Visibility.Visible;
        Open(slot, path, isVideo: true);
        try
        {
            // The next request closes this slot, so a canceled one has nothing left to clean up.
            if (!await slot.Started.WaitAsync(PrepareLimit, token) && _prepared == slot)
                throw new PreviewFailedException(slot.Failure);
        }
        catch (TimeoutException)
        {
            DiagLog.Write("App", "media not ready in time; shown while it loads");
        }
        token.ThrowIfCancellationRequested();
        return slot.Facts;
    }

    public PreviewRenderResult Render(PreviewReady ready, (double Width, double Height) maxContent)
    {
        string path = ready.MediaPath!;
        MediaSlot slot;
        if (_prepared is { } prepared && prepared.Path == path && !ready.ShowsWaveform)
        {
            slot = prepared;
        }
        else
        {
            // Every picture was prepared, so this file only has sound.
            Clear();
            slot = _slots[0];
            Open(slot, path, isVideo: false);
        }

        CloseCovered();
        _covered = _shown;
        _covered?.SendBack();
        _coveredTimer.Start();
        StopHolding();
        _prepared = null;
        _shown = slot;
        _ready = ready;
        slot.Show();
        ShowFullscreenState();
        _controls.Follow(slot, continues: _covered is not null);
        if (ready.ShowsWaveform)
            _waveform.Show(path);
        ReportMissingSound(slot);
        // Some decoders give up right after the first picture, before anyone listened for it.
        if (slot.HasFailed)
            _panel.DispatcherQueue.TryEnqueue(() => OnFailed(slot));
        return Measure(ready, maxContent);
    }

    public static PreviewRenderResult Measure(PreviewReady ready, (double Width, double Height) maxContent)
    {
        var (width, height) = MediaPlaybackPolicy.FitContent(
            ready.SourceWidth, ready.SourceHeight, ready.PreferredWidth, ready.PreferredHeight, maxContent);
        return new PreviewRenderResult(UiStrings.BuildPreviewStatus(ready.Kind, ready.Title), width, height);
    }

    public void Clear()
    {
        LeaveShown();
        StopHolding();
        _controls.Follow(null);
        _shown = null;
        _covered = null;
        _prepared = null;
        _ready = null;
        _waveform.Clear();
        foreach (MediaSlot slot in _slots)
            slot.Close();
    }

    public void FollowFullscreen(bool isFullscreen)
    {
        _isFullscreen = isFullscreen;
        ShowFullscreenState();
    }

    /// <summary>Escape leads out of a full-screen video first, and out of the preview after that.</summary>
    public bool TryLeaveFullscreen()
    {
        if (!_isFullscreen || _shown is not { ShowsPicture: true })
            return false;
        _toggleFullscreen();
        return true;
    }

    public bool TryHandleKey(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
    {
        var (command, amount) = MediaPlaybackPolicy.Resolve((int)key, controlDown, shiftDown);
        // Whoever pauses too early for the next video must not close the preview instead.
        if (IsHolding)
            return command == MediaKeyCommand.TogglePlayback;
        if (!IsActive)
            return false;
        if (repeat && !MediaPlaybackPolicy.ActsWhileHeld(command))
            return command != MediaKeyCommand.None;
        MediaSlot shown = _shown!;
        switch (command)
        {
            case MediaKeyCommand.Seek:
                Seek(shown, amount);
                return true;
            case MediaKeyCommand.StepFrame:
                StepFrame(shown, amount);
                return true;
            case MediaKeyCommand.ChangeRate:
                ChangeRate(shown, amount);
                return true;
            case MediaKeyCommand.ToggleMute:
                shown.Player.IsMuted = !shown.Player.IsMuted;
                _controls.Wake();
                return true;
            case MediaKeyCommand.TogglePlayback:
                TogglePlayback(shown);
                return true;
            default:
                return false;
        }
    }

    private void Open(MediaSlot slot, string path, bool isVideo)
    {
        slot.Open(path, isVideo);
        slot.Player.IsLoopingEnabled = _repeats;
        slot.Controls.ShowRepeats(_repeats);
    }

    private void Seek(MediaSlot shown, int seconds)
    {
        MediaPlaybackSession session = shown.Player.PlaybackSession;
        if (!session.CanSeek || session.NaturalDuration <= TimeSpan.Zero)
            return;
        // Position already reads back as the last target, so the steps of a held key add up.
        session.Position = MediaPlaybackPolicy.SeekTarget(session.Position, session.NaturalDuration, seconds);
        _controls.Wake();
    }

    private void StepFrame(MediaSlot shown, int direction)
    {
        if (!shown.ShowsPicture)
            return;
        MediaPlaybackSession session = shown.Player.PlaybackSession;
        // The player's own step back goes 1/24 s, whatever the video's rate is.
        if (direction > 0)
            shown.Player.StepForwardOneFrame();
        else if (_ready is { FrameRate: > 0 } ready && session.CanSeek)
        {
            shown.Player.Pause();
            session.Position = MediaPlaybackPolicy.PreviousFrame(session.Position, ready.FrameRate);
        }
        else
            shown.Player.StepBackwardOneFrame();
        _controls.Wake();
    }

    private void ChangeRate(MediaSlot shown, int steps)
    {
        MediaPlaybackSession session = shown.Player.PlaybackSession;
        double rate = MediaPlaybackPolicy.NextRate(session.PlaybackRate, steps);
        session.PlaybackRate = rate;
        _showStatus(UiStrings.Format(UiStrings.Get("PlaybackSpeedFormat"), rate.ToString("0.##")));
    }

    private static void TogglePlayback(MediaSlot shown)
    {
        if (shown.Player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
            shown.Player.Pause();
        else
            shown.Player.Play();
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsActive && IsPicture(e.OriginalSource))
            TogglePlayback(_shown!);
    }

    // The first click of a double click already toggled playback; undo it.
    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!IsActive || !IsPicture(e.OriginalSource))
            return;
        TogglePlayback(_shown!);
        if (_shown!.ShowsPicture)
            _toggleFullscreen();
    }

    /// <summary>Whether a click landed on the picture and not on the player's own controls.</summary>
    private bool IsPicture(object? source)
    {
        for (var element = source as DependencyObject;
             element is not null && !ReferenceEquals(element, _panel);
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase or RangeBase or CommandBar
                or FrameworkElement { Name: VideoTransportControls.BarName })
                return false;
        }
        return true;
    }

    private void OnOpened(MediaSlot slot)
    {
        if (slot != _shown || _ready is not { } ready || slot.Facts is not { } facts)
            return;
        _ready = facts.ApplyTo(ready, UiStrings.Get("MediaSilentCodecFormat"));
        ShowFullscreenState();
        _controls.Wake();
        ReportMissingSound(slot);
        DetailsKnown?.Invoke(_ready);
    }

    private void OnFailed(MediaSlot slot)
    {
        if (slot != _shown || !slot.HasFailed || slot.Path is not { } path)
            return;
        PreviewFailure failure = slot.Failure;
        Clear();
        MediaFailed?.Invoke(path, failure);
    }

    private void ReportMissingSound(MediaSlot slot)
    {
        if (slot.Facts is not { LacksAudioDecoder: true } facts)
            return;
        _reportsMissingSound = true;
        _showStatus(UiStrings.Format(UiStrings.Get("MediaSilentNoticeFormat"), facts.AudioCodec ?? "?"));
    }

    /// <summary>A picture fills the whole screen, while a sound keeps the look of the window.</summary>
    private void ShowFullscreenState()
    {
        if (_shown is not { } shown)
            return;
        bool fills = _isFullscreen && shown.ShowsPicture;
        _panel.Margin = fills ? default : _panelMargin;
        _panel.Background = fills ? new SolidColorBrush(Colors.Black) : null;
        shown.Controls.ShowFullscreen(available: shown.ShowsPicture, active: _isFullscreen);
    }

    private void CloseCovered()
    {
        _covered?.Close();
        _covered = null;
    }

    private void EndHold()
    {
        if (!IsHolding)
            return;
        StopHolding();
        _shown?.Close();
        _shown = null;
        _ready = null;
        HoldExpired?.Invoke();
    }

    private void StopHolding()
    {
        _holdTimer.Stop();
        IsHolding = false;
    }

    /// <summary>What was set for one file applies to the next, whichever player that uses.</summary>
    private void LeaveShown()
    {
        if (_reportsMissingSound)
            _showStatus(null);
        _reportsMissingSound = false;
        if (_shown?.Path is null)
            return;
        MediaPlayer player = _shown.Player;
        _repeats = player.IsLoopingEnabled;
        foreach (MediaSlot slot in _slots)
            slot.Element.Stretch = _shown.Element.Stretch;
        AppSettings.SaveMediaSound(MediaPlaybackPolicy.NormalizeVolume(player.Volume), player.IsMuted);
    }
}
