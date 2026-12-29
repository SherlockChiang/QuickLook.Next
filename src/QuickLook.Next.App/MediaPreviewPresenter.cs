using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    // A file that needs longer, such as one on a slow share, is shown while it still opens; the bar tells so.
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
    private readonly MediaTransportBar _bar;
    private readonly MediaControlsFader _controls;
    private readonly DispatcherQueueTimer _holdTimer;
    private readonly DispatcherQueueTimer _coveredTimer;
    private MediaSlot? _shown;
    private MediaSlot? _covered;
    private MediaSlot? _prepared;
    private PreviewReady? _ready;
    private bool _repeats;
    private bool _knowsFrame;
    private CancellationTokenSource? _frameSearch;
    private bool _isFullscreen;
    private bool _reportsMissingSound;

    public event Action<string, PreviewFailure>? MediaFailed;
    /// <summary>The player opened the file after it was shown, and knows more about it than its index did.</summary>
    public event Action<PreviewReady>? DetailsKnown;
    /// <summary>The next video takes longer than a still picture of the last one may stay.</summary>
    public event Action? HoldExpired;

    public MediaPreviewPresenter(
        Grid panel,
        MediaTransportBar bar,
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
            slot.PlaybackChanged += OnPlaybackChanged;
        }
        _bar = bar;
        waveform.SeekRequested += _ => bar.Engage();
        bar.FullscreenRequested += toggleFullscreen;
        bar.CopyClicked += () => TryCopyFrame();
        panel.ActualThemeChanged += (_, _) => bar.RefreshTheme();
        _controls = new MediaControlsFader(panel, bar, _slots, IsPicture);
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
        _controls.Hold();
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
        _controls.Close();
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
        if (isFullscreen && IsActive)
            _bar.Engage();
        _isFullscreen = isFullscreen;
        ShowFullscreenState();
    }

    /// <summary>Something covers the player, which would otherwise be heard without being seen.</summary>
    public void PauseCovered()
    {
        if (IsActive && _shown is { WantsToPlay: true } shown)
            shown.TogglePlayback();
    }

    /// <summary>Escape leads out of a full-screen video first, and out of the preview after that.</summary>
    public bool TryLeaveFullscreen()
    {
        if (!_isFullscreen || _shown is not { ShowsPicture: true })
            return false;
        _toggleFullscreen();
        return true;
    }

    public event Action? CloseRequested;

    public bool TryHandleKey(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
    {
        var (command, amount) = MediaPlaybackPolicy.Resolve((int)key, controlDown, shiftDown, _bar.Engaged);
        if (IsHolding)
        {
            // Whoever pauses too early for the next video must not close the preview instead.
            if (command == MediaKeyCommand.ClosePreview && !repeat)
                CloseRequested?.Invoke();
            return command is MediaKeyCommand.TogglePlayback or MediaKeyCommand.ClosePreview;
        }
        if (!IsActive)
            return false;
        if (repeat && !MediaPlaybackPolicy.ActsWhileHeld(command))
            return command != MediaKeyCommand.None;
        if (command is MediaKeyCommand.Seek or MediaKeyCommand.ChangeRate or MediaKeyCommand.ToggleMute
            or MediaKeyCommand.TogglePlayback || (command == MediaKeyCommand.StepFrame && _shown!.ShowsPicture))
            _bar.Engage();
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
                ShowChange();
                return true;
            case MediaKeyCommand.ClosePreview:
                CloseRequested?.Invoke();
                return true;
            case MediaKeyCommand.CopyFrame:
                return TryCopyFrame();
            case MediaKeyCommand.TogglePlayback:
                shown.TogglePlayback();
                return true;
            default:
                return false;
        }
    }

    private void Open(MediaSlot slot, string path, bool isVideo)
    {
        slot.Open(path, isVideo);
        slot.Player.IsLoopingEnabled = _repeats;
    }

    /// <summary>The bar is told what a key did, and comes back to show it.</summary>
    private void ShowChange()
    {
        _bar.Refresh();
        _controls.Wake();
    }

    private void Seek(MediaSlot shown, int seconds)
    {
        if (!shown.CanSeek || shown.Duration <= TimeSpan.Zero)
            return;
        // Position already reads back as the last target, so the steps of a held key add up.
        shown.SeekTo(MediaPlaybackPolicy.SeekTarget(shown.Position, shown.Duration, seconds));
        ShowChange();
    }

    /// <summary>
    /// Moves by one frame. A paused picture runs on for up to 0.4 s, which the position does not tell, so
    /// only the player's own step knows where it is.
    /// </summary>
    private void StepFrame(MediaSlot shown, int direction)
    {
        if (!shown.ShowsPicture || _frameSearch is not null)
            return;
        double rate = shown.CanSeek ? _ready?.FrameRate ?? 0 : 0;
        if (shown.IsPlaying)
        {
            // The next frame is the one that is due now.
            shown.Player.Pause();
            if (direction < 0 && rate > 0)
                shown.SeekTo(MediaPlaybackPolicy.PreviousFrame(shown.Position, rate));
        }
        else if (rate <= 0)
        {
            if (direction > 0)
                shown.Player.StepForwardOneFrame();
            else
                shown.Player.StepBackwardOneFrame();
        }
        else if (direction < 0 && _knowsFrame)
        {
            // The player's own step back always goes 1/24 s.
            shown.SeekTo(MediaPlaybackPolicy.PreviousFrame(shown.Position, rate));
        }
        else
        {
            StepFromPicture(shown, direction, rate);
        }
        ShowChange();
    }

    private async void StepFromPicture(MediaSlot shown, int direction, double rate)
    {
        TimeSpan told = shown.Position;
        if (await FindPictureAsync(shown, rate) is not { } picture)
            return;
        if (direction < 0)
            shown.SeekTo(MediaPlaybackPolicy.PreviousFrame(picture, rate));
        else if (shown.Position == told)
            shown.SeekTo(MediaPlaybackPolicy.NextFrame(told, shown.Duration, rate));
        _knowsFrame = true;
        ShowChange();
    }

    /// <summary>
    /// The time of the picture on screen, which goes one frame on for that. Null when the file was left, or
    /// when someone played on or chose another picture in the meantime.
    /// </summary>
    private async Task<TimeSpan?> FindPictureAsync(MediaSlot shown, double rate)
    {
        using var search = new CancellationTokenSource();
        _frameSearch = search;
        TimeSpan told = shown.Position;
        int seeks = shown.SeekCount;
        shown.Player.StepForwardOneFrame();
        try
        {
            // The answer takes a few milliseconds. Now and then the player leaves the step out.
            for (int wait = 0; wait < 10 && shown.Position == told; wait++)
                await Task.Delay(10, search.Token);
        }
        catch (OperationCanceledException)
        {
        }
        // The file was left in between, and a step in the next one may already search again.
        if (search.IsCancellationRequested)
            return null;
        _frameSearch = null;
        if (shown.IsPlaying || shown.SeekCount != seeks)
            return null;
        return shown.Position == told ? told : MediaPlaybackPolicy.PreviousFrame(shown.Position, rate);
    }

    public bool CanCopyFrame => IsActive && _shown is { ShowsPicture: true };

    public bool TryCopyFrame()
    {
        if (!CanCopyFrame)
            return false;
        CopyFrame(_shown!);
        return true;
    }

    /// <summary>Copies what is on screen, which after a pause is a few frames later than the player tells.</summary>
    private async void CopyFrame(MediaSlot shown)
    {
        string? path = shown.Path;
        TimeSpan at = shown.Position;
        double rate = shown.CanSeek ? _ready?.FrameRate ?? 0 : 0;
        if (shown.IsPaused && !_knowsFrame && _frameSearch is null && rate > 0)
        {
            TimeSpan? picture = await FindPictureAsync(shown, rate);
            if (shown != _shown || shown.Path != path)
                return;
            if (picture is { } found)
            {
                if (shown.Position != at)
                    shown.SeekTo(found);
                _knowsFrame = true;
                at = found;
            }
        }
        _bar.CopyFrame(at);
    }

    private void ChangeRate(MediaSlot shown, int steps)
    {
        double rate = MediaPlaybackPolicy.NextRate(shown.Rate, steps);
        shown.Rate = rate;
        _bar.Refresh();
        _showStatus(UiStrings.Format(UiStrings.Get("PlaybackSpeedFormat"), rate.ToString("0.##")));
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsActive && IsPicture(e.OriginalSource))
        {
            _bar.Engage();
            _shown!.TogglePlayback();
        }
    }

    // The first click of a double click already toggled playback; undo it.
    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!IsActive || !IsPicture(e.OriginalSource))
            return;
        _shown!.TogglePlayback();
        if (_shown.ShowsPicture)
            _toggleFullscreen();
    }

    public bool HasKeyboardFocus(object? element) => _controls.HasKeyboardFocus(element);

    /// <summary>Whether a click landed on the picture and not on the bar.</summary>
    private bool IsPicture(object? source)
    {
        for (var element = source as DependencyObject;
             element is not null && !ReferenceEquals(element, _panel);
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is MediaTransportBar)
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
        ShowChange();
        ReportMissingSound(slot);
        DetailsKnown?.Invoke(_ready);
    }

    private void OnPlaybackChanged(MediaSlot slot)
    {
        if (slot == _shown && slot.IsPlaying)
            _knowsFrame = false;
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
        _bar.ShowFullscreen(_isFullscreen);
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
        _controls.Close();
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
        _frameSearch?.Cancel();
        _frameSearch = null;
        _knowsFrame = false;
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
