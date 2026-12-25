using System.Diagnostics;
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
/// Plays the previewed media file. One player serves every file, because creating a new one adds
/// about 100 ms to each switch; the decoder and its video memory go when the source is cleared.
/// </summary>
internal sealed class MediaPreviewPresenter
{
    private readonly MediaPlayerElement _mediaElement;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string> _showStatus;
    private readonly AudioWaveformPresenter _waveform;
    private string? _currentPath;
    private PreviewReady? _ready;
    // Player events arrive on worker threads and may belong to a file that is already gone.
    private int _version;
    private Stopwatch? _openWatch;

    public event Action<string>? MediaFailed;
    /// <summary>The player knows the video size better than the file's index did.</summary>
    public event Action<PreviewReady>? VideoSizeCorrected;

    public MediaPreviewPresenter(
        MediaPlayerElement mediaElement,
        AudioWaveformView waveform,
        RasterHostSupervisor rasterHost,
        Action<string> showStatus)
    {
        _mediaElement = mediaElement;
        _dispatcher = mediaElement.DispatcherQueue;
        _showStatus = showStatus;
        MediaPlayer player = mediaElement.MediaPlayer;
        _waveform = new AudioWaveformPresenter(waveform, player.PlaybackSession, rasterHost);
        player.Volume = MediaPlaybackPolicy.NormalizeVolume(AppSettings.Current.MediaVolume);
        player.IsMuted = AppSettings.Current.MediaMuted;
        player.MediaOpened += (_, _) => Post(OnOpened);
        player.MediaFailed += (_, args) =>
        {
            DiagLog.Write("App", "media playback failed: " + args.ErrorMessage);
            Post(NotifyFailed);
        };
        player.PlaybackSession.PlaybackStateChanged += (session, _) =>
        {
            if (session.PlaybackState == MediaPlaybackState.Playing)
                Post(OnPlaying);
        };
        mediaElement.AddHandler(UIElement.TappedEvent, new TappedEventHandler(OnTapped), handledEventsToo: true);
        mediaElement.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler(OnDoubleTapped), handledEventsToo: true);
    }

    public bool IsActive => _currentPath is not null && _mediaElement.Visibility == Visibility.Visible;

    public PreviewRenderResult Render(PreviewReady ready, (double Width, double Height) maxContent)
    {
        Clear();
        _currentPath = ready.MediaPath;
        _ready = ready;
        _openWatch = Stopwatch.StartNew();

        try
        {
            var uri = new Uri(ready.MediaPath!);
            _mediaElement.Source = Windows.Media.Core.MediaSource.CreateFromUri(uri);
            if (ready.ShowsWaveform)
                _waveform.Show(ready.MediaPath!);
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "media load failed: " + ex);
            NotifyFailed();
        }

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
        bool hadMedia = _currentPath is not null;
        _version++;
        _currentPath = null;
        _ready = null;
        _openWatch = null;
        _waveform.Clear();
        if (_mediaElement.MediaPlayer is { } player)
        {
            player.Pause();
            if (hadMedia)
                AppSettings.SaveMediaSound(MediaPlaybackPolicy.NormalizeVolume(player.Volume), player.IsMuted);
        }
        var source = _mediaElement.Source;
        _mediaElement.Source = null;
        if (source is IDisposable disposableSource)
            disposableSource.Dispose();
    }

    public bool TryHandleKey(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
    {
        if (!IsActive)
            return false;
        var (command, amount) = MediaPlaybackPolicy.Resolve((int)key, controlDown, shiftDown);
        if (repeat && !MediaPlaybackPolicy.ActsWhileHeld(command))
            return command != MediaKeyCommand.None;
        switch (command)
        {
            case MediaKeyCommand.Seek:
                Seek(amount);
                return true;
            case MediaKeyCommand.ChangeRate:
                ChangeRate(amount);
                return true;
            case MediaKeyCommand.ToggleMute:
                _mediaElement.MediaPlayer.IsMuted = !_mediaElement.MediaPlayer.IsMuted;
                _mediaElement.TransportControls.Show();
                return true;
            case MediaKeyCommand.TogglePlayback:
                TogglePlayback();
                return true;
            default:
                return false;
        }
    }

    private void Seek(int seconds)
    {
        MediaPlaybackSession session = _mediaElement.MediaPlayer.PlaybackSession;
        if (!session.CanSeek || session.NaturalDuration <= TimeSpan.Zero)
            return;
        // Position already reads back as the last target, so the steps of a held key add up.
        session.Position = MediaPlaybackPolicy.SeekTarget(session.Position, session.NaturalDuration, seconds);
        _mediaElement.TransportControls.Show();
    }

    private void ChangeRate(int steps)
    {
        MediaPlaybackSession session = _mediaElement.MediaPlayer.PlaybackSession;
        double rate = MediaPlaybackPolicy.NextRate(session.PlaybackRate, steps);
        session.PlaybackRate = rate;
        _showStatus(UiStrings.Format(UiStrings.Get("PlaybackSpeedFormat"), rate.ToString("0.##")));
    }

    private void TogglePlayback()
    {
        MediaPlayer player = _mediaElement.MediaPlayer;
        if (player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
            player.Pause();
        else
            player.Play();
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsActive && IsPicture(e.OriginalSource))
            TogglePlayback();
    }

    // The first click of a double click already toggled playback; undo it.
    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsActive && IsPicture(e.OriginalSource))
            TogglePlayback();
    }

    /// <summary>Whether a click landed on the picture and not on the player's own controls.</summary>
    private bool IsPicture(object? source)
    {
        for (var element = source as DependencyObject;
             element is not null && !ReferenceEquals(element, _mediaElement);
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase or RangeBase or CommandBar
                or FrameworkElement { Name: "ControlPanel_ControlPanelVisibilityStates_Border" })
                return false;
        }
        return true;
    }

    private void OnOpened()
    {
        LogOpenPhase("opened");
        MediaPlaybackSession session = _mediaElement.MediaPlayer.PlaybackSession;
        if (_ready is not { } ready || !MediaPlaybackPolicy.CorrectsSize(
                ready.SourceWidth, ready.SourceHeight, session.NaturalVideoWidth, session.NaturalVideoHeight))
            return;
        _ready = ready with
        {
            SourceWidth = (int)session.NaturalVideoWidth,
            SourceHeight = (int)session.NaturalVideoHeight,
        };
        VideoSizeCorrected?.Invoke(_ready);
    }

    private void OnPlaying()
    {
        LogOpenPhase("playing");
        _openWatch = null;
    }

    private void LogOpenPhase(string phase)
    {
        if (_openWatch is { } watch)
            DiagLog.Write("App", $"media {phase} {watch.ElapsedMilliseconds}ms");
    }

    private void Post(Action action)
    {
        int version = Volatile.Read(ref _version);
        _dispatcher.TryEnqueue(() =>
        {
            if (version == _version && _currentPath is not null)
                action();
        });
    }

    private void NotifyFailed()
    {
        _waveform.Clear();
        if (!string.IsNullOrWhiteSpace(_currentPath))
            MediaFailed?.Invoke(_currentPath);
    }
}
