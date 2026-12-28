using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Core;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;

namespace QuickLook.Next.App;

/// <summary>
/// One player and the file it has open. The player is kept for the next file, because a new one adds
/// about 100 ms; the decoder and its video memory go when the file is closed.
/// </summary>
internal sealed class MediaSlot
{
    private sealed class OpenFile(string path, bool isVideo, MediaPlaybackItem item)
    {
        public string Path { get; } = path;
        public bool IsVideo { get; } = isVideo;
        public MediaPlaybackItem Item { get; } = item;
        public Stopwatch Watch { get; } = Stopwatch.StartNew();
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MediaFacts? Facts { get; set; }
        public bool HasFailed { get; set; }
    }

    // MF_E_SHUTDOWN: a decoder that gave up takes the session with it until the next file.
    private const int SessionGone = unchecked((int)0xC00D3E85);
    // E_FAIL: a player answers this until its file has arrived, which can take a moment after Open.
    private const int SessionEmpty = unchecked((int)0x80004005);

    private readonly MediaPlayerElement _element;
    private readonly DispatcherQueue _dispatcher;
    private bool _attached;
    private bool _watchesFrames;
    // Player events arrive on worker threads and may belong to a file that is already gone.
    private volatile OpenFile? _file;

    public event Action<MediaSlot>? Opened;
    public event Action<MediaSlot>? Failed;
    public event Action<MediaSlot>? PlaybackChanged;
    public event Action<MediaSlot>? PositionChanged;

    public MediaSlot(MediaPlayerElement element)
    {
        _element = element;
        _dispatcher = element.DispatcherQueue;
        // Without its own controls the element would create the player only for the first file.
        if (element.MediaPlayer is null)
            element.SetMediaPlayer(new MediaPlayer { AutoPlay = true });
    }

    public MediaPlayerElement Element => _element;
    public string? Path => _file?.Path;
    public MediaFacts? Facts => _file?.Facts;
    public PreviewFailure Failure { get; private set; }
    public bool HasFailed => _file is { HasFailed: true };
    /// <summary>Whether something would vanish from the screen if this file were closed.</summary>
    public bool ShowsPicture => Facts is { Width: > 0, LacksVideoDecoder: false };
    public bool IsPlaying => PlaybackState == MediaPlaybackState.Playing;
    public bool IsPaused => PlaybackState == MediaPlaybackState.Paused;
    /// <summary>Whether the file is meant to play. Waiting for it, which is no pause, does not change that.</summary>
    public bool WantsToPlay { get; private set; }
    /// <summary>Tells whether someone chose another picture in the meantime.</summary>
    public int SeekCount { get; private set; }
    /// <summary>Whether the player waits for the file.</summary>
    public bool IsBusy => PlaybackState is MediaPlaybackState.Opening or MediaPlaybackState.Buffering;
    /// <summary>Reads back as the last target right after a seek.</summary>
    public TimeSpan Position => ReadSession(session => session.Position, TimeSpan.Zero);
    public TimeSpan Duration => _file is null ? TimeSpan.Zero : ReadSession(session => session.NaturalDuration, TimeSpan.Zero);
    public bool CanSeek => _file is not null && ReadSession(session => session.CanSeek, false);
    public MediaPlaybackItem? Item => _file?.Item;
    public MediaPlaybackAudioTrackList? AudioTracks => _file is { Facts: not null } file ? file.Item.AudioTracks : null;
    /// <summary>The places of the tracks that Windows can draw over the picture.</summary>
    public IReadOnlyList<int> Subtitles => _file is { Facts: not null } file
        ? [.. Enumerable.Range(0, file.Item.TimedMetadataTracks.Count).Where(index =>
            file.Item.TimedMetadataTracks[index].TimedMetadataKind
                is TimedMetadataKind.Caption or TimedMetadataKind.Subtitle or TimedMetadataKind.ImageSubtitle)]
        : [];
    /// <summary>Ends with the first picture on screen, or with false when there will be none.</summary>
    public Task<bool> Started => _file?.Started.Task ?? Task.FromResult(false);

    public MediaPlayer Player
    {
        get
        {
            MediaPlayer player = _element.MediaPlayer;
            if (!_attached)
            {
                _attached = true;
                player.MediaOpened += (_, _) => Post(OnOpened);
                player.MediaFailed += (_, args) => OnFailed(args.Error, args.ExtendedErrorCode?.HResult ?? 0);
                player.PlaybackSession.PlaybackStateChanged += (session, _) =>
                {
                    if (session.PlaybackState == MediaPlaybackState.Playing)
                        Post(file => LogPhase(file, "playing"));
                    Post(_ =>
                    {
                        // Media keys reach the player without passing through here.
                        if (IsPlaying || IsPaused)
                            WantsToPlay = IsPlaying;
                        PlaybackChanged?.Invoke(this);
                    });
                };
                player.PlaybackSession.PositionChanged += (_, _) => Post(_ => PositionChanged?.Invoke(this));
            }
            return player;
        }
    }

    public double Rate
    {
        get => ReadSession(session => session.PlaybackRate, 1.0);
        set => Player.PlaybackSession.PlaybackRate = value;
    }

    public void TogglePlayback()
    {
        if (!WantsToPlay)
        {
            Play();
            return;
        }
        WantsToPlay = false;
        Player.Pause();
    }

    public void Play()
    {
        WantsToPlay = true;
        Player.Play();
    }

    public void SeekTo(TimeSpan position)
    {
        SeekCount++;
        Player.PlaybackSession.Position = position;
    }

    public void Open(string path, bool isVideo)
    {
        Close();
        MediaPlayer player = Player;
        player.Volume = MediaPlaybackPolicy.NormalizeVolume(AppSettings.Current.MediaVolume);
        player.IsMuted = AppSettings.Current.MediaMuted;
        var file = new OpenFile(path, isVideo, new MediaPlaybackItem(MediaSource.CreateFromUri(new Uri(path))));
        _file = file;
        WantsToPlay = true;
        // Out of sight, but laid out: a collapsed player would show its first picture too late.
        _element.Opacity = 0;
        _element.IsHitTestVisible = false;
        _element.Visibility = Visibility.Visible;
        Canvas.SetZIndex(_element, 0);
        _element.Source = file.Item;
    }

    public void Show()
    {
        _element.Opacity = 1;
        _element.IsHitTestVisible = true;
        _element.Visibility = Visibility.Visible;
        Canvas.SetZIndex(_element, 1);
    }

    /// <summary>Lets the next slot cover this one.</summary>
    public void SendBack()
    {
        _element.IsHitTestVisible = false;
        Canvas.SetZIndex(_element, 0);
    }

    public void Close()
    {
        WatchFrames(false);
        _element.Visibility = Visibility.Collapsed;
        if (_file is not { } file)
            return;
        _file = null;
        file.Started.TrySetResult(false);
        Player.Pause();
        _element.Source = null;
        file.Item.Source.Dispose();
    }

    private void OnOpened(OpenFile file)
    {
        LogPhase(file, "opened");
        file.Facts = ReadFacts(file);
        if (file.Facts.LacksVideoDecoder)
        {
            Fail(file, "no decoder");
            return;
        }
        Opened?.Invoke(this);
        if (file == _file && file.Facts.Width > 0)
            WatchFrames(true);
        else
            file.Started.TrySetResult(true);
    }

    private void OnFrame(object? sender, object e)
    {
        if (_file is not { } file || file.Started.Task.IsCompleted)
        {
            WatchFrames(false);
            return;
        }
        if (!ReadSession(
                session => MediaPlaybackPolicy.HasFirstPicture(
                    session.Position, session.NaturalDuration, session.PlaybackState == MediaPlaybackState.Playing),
                false))
            return;
        WatchFrames(false);
        LogPhase(file, "first picture");
        file.Started.TrySetResult(true);
    }

    private void WatchFrames(bool watch)
    {
        if (watch == _watchesFrames)
            return;
        _watchesFrames = watch;
        if (watch)
            CompositionTarget.Rendering += OnFrame;
        else
            CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFailed(MediaPlayerError error, int code)
        => Post(file => Fail(file, $"{error} 0x{code:X8}"));

    private void Fail(OpenFile file, string reason)
    {
        DiagLog.Write("App", $"media playback failed: {reason}; video={file.Facts?.VideoCodec}; audio={file.Facts?.AudioCodec}");
        Failure = new PreviewFailure(
            PreviewFailureKind.MediaUnsupported,
            CanRetry: false,
            (file.IsVideo ? file.Facts?.VideoCodec : file.Facts?.AudioCodec)
                ?? System.IO.Path.GetExtension(file.Path).TrimStart('.').ToUpperInvariant(),
            Phase: "media-playback");
        file.HasFailed = true;
        file.Started.TrySetResult(false);
        Failed?.Invoke(this);
    }

    private MediaFacts ReadFacts(OpenFile file)
    {
        MediaPlaybackItem item = file.Item;
        VideoTrack? video = file.IsVideo && item.VideoTracks.Count > 0
            ? item.VideoTracks[Math.Max(0, item.VideoTracks.SelectedIndex)]
            : null;
        AudioTrack? audio = SelectPlayableAudio(item.AudioTracks);
        VideoEncodingProperties? picture = video?.GetEncodingProperties();
        MediaRatio? rate = picture?.FrameRate;
        return new MediaFacts
        {
            Width = video is null ? 0 : ReadSession(session => session.NaturalVideoWidth, 0u),
            Height = video is null ? 0 : ReadSession(session => session.NaturalVideoHeight, 0u),
            DurationSeconds = ReadSession(session => session.NaturalDuration, TimeSpan.Zero).TotalSeconds,
            FrameRate = rate is { Numerator: > 0, Denominator: > 0 } ? (double)rate.Numerator / rate.Denominator : 0,
            VideoCodec = MediaFacts.CodecName(picture?.Subtype),
            AudioCodec = MediaFacts.CodecName(audio?.GetEncodingProperties().Subtype),
            LacksVideoDecoder = video is not null && IsUnsupported(video.SupportInfo.DecoderStatus),
            LacksAudioDecoder = audio is not null && IsUnsupported(audio.SupportInfo.DecoderStatus),
        };
    }

    /// <summary>Windows starts with the first track, even if it can only decode a later one.</summary>
    private static AudioTrack? SelectPlayableAudio(MediaPlaybackAudioTrackList tracks)
    {
        if (tracks.Count == 0)
            return null;
        int selected = Math.Max(0, tracks.SelectedIndex);
        if (!IsUnsupported(tracks[selected].SupportInfo.DecoderStatus))
            return tracks[selected];
        for (int index = 0; index < tracks.Count; index++)
        {
            if (IsUnsupported(tracks[index].SupportInfo.DecoderStatus))
                continue;
            tracks.SelectedIndex = index;
            return tracks[index];
        }
        return tracks[selected];
    }

    private static bool IsUnsupported(MediaDecoderStatus status)
        => status is MediaDecoderStatus.UnsupportedSubtype or MediaDecoderStatus.UnsupportedEncoderProperties;

    private MediaPlaybackState PlaybackState
        => _file is null ? MediaPlaybackState.None : ReadSession(session => session.PlaybackState, MediaPlaybackState.None);

    private T ReadSession<T>(Func<MediaPlaybackSession, T> read, T fallback)
    {
        try { return read(Player.PlaybackSession); }
        catch (Exception ex) when (ex.HResult is SessionGone or SessionEmpty) { return fallback; }
    }

    private static void LogPhase(OpenFile file, string phase)
        => DiagLog.Write("App", $"media {phase} {file.Watch.ElapsedMilliseconds}ms");

    private void Post(Action<OpenFile> action)
    {
        if (_file is not { } file)
            return;
        _dispatcher.TryEnqueue(() =>
        {
            if (file == _file)
                action(file);
        });
    }
}
