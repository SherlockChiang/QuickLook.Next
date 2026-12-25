using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Core;
using Windows.Media.Playback;

namespace QuickLook.Next.App;

/// <summary>
/// UI dispatcher only. Lets the waveform of the playing audio file run along with the player. Playback
/// never waits for it, and a file without one simply keeps the player.
/// </summary>
internal sealed class AudioWaveformPresenter
{
    private readonly AudioWaveformView _view;
    private readonly MediaPlaybackSession _playback;
    private readonly RasterHostSupervisor _host;
    private volatile ShownFile? _shown;
    private bool _moving;

    public AudioWaveformPresenter(AudioWaveformView view, MediaPlaybackSession playback, RasterHostSupervisor host)
    {
        _view = view;
        _playback = playback;
        _host = host;
        view.SeekRequested += Seek;
        playback.PlaybackStateChanged += (_, _) => view.DispatcherQueue.TryEnqueue(FollowPlayback);
        playback.SeekCompleted += OnSeekCompleted;
    }

    public void Show(string path)
    {
        Clear();
        _shown = new ShownFile(path);
        _view.Visibility = Visibility.Visible;
        Load();
    }

    public void Clear()
    {
        if (_shown is { } shown)
        {
            _shown = null;
            shown.Closed.Cancel();
            _host.CloseAudioWaveform(shown.WaveformId);
        }
        _view.Timeline.Clear();
        FollowPlayback();
        _view.Visibility = Visibility.Collapsed;
        _view.Refresh(moving: false);
        _view.SetPosition(0);
    }

    // The decoder has to start where the player did; see AudioWaveformReader.Seek. That is also why
    // levels which are already there are measured again.
    private void OnSeekCompleted(MediaPlaybackSession session, object args)
    {
        ShownFile? shown = _shown;
        TimeSpan position = session.Position;
        _view.DispatcherQueue.TryEnqueue(() =>
        {
            if (shown is null || shown != _shown)
                return;
            shown.OpenAt = position;
            _view.SetPosition(position.TotalSeconds);
            Load();
        });
    }

    // One request at a time. Seeks that arrive meanwhile are answered by the last one.
    private async void Load()
    {
        if (_shown is not { Loading: false } shown)
            return;
        shown.Loading = true;
        try
        {
            while (shown == _shown)
            {
                AudioWaveformLoad next = shown.OpenAt is not null
                    ? AudioWaveformLoad.Open
                    : shown.Unavailable ? AudioWaveformLoad.None : _view.Timeline.NextLoad(_playback.Position.TotalSeconds);
                if (next == AudioWaveformLoad.None)
                    return;

                TimeSpan start = shown.OpenAt ?? _playback.Position;
                shown.OpenAt = null;
                AudioLevels? levels = next == AudioWaveformLoad.Open
                    ? await _host.OpenAudioWaveformAsync(shown.WaveformId, shown.Path, start, shown.Closed.Token)
                    : await _host.ContinueAudioWaveformAsync(shown.WaveformId, shown.Closed.Token);
                if (shown != _shown)
                    return;
                if (levels is not null)
                {
                    _view.Timeline.Add(levels, follows: next == AudioWaveformLoad.Continue);
                    // An answer that does not reach the start must not be asked for again and again.
                    shown.Unavailable = next == AudioWaveformLoad.Open
                        && _view.Timeline.NextLoad(start.TotalSeconds) == AudioWaveformLoad.Open;
                    _view.Refresh(_moving);
                    FollowPlayback();
                }
                else if (next == AudioWaveformLoad.Continue)
                {
                    // The host was restarted or needed for something else.
                    shown.OpenAt ??= _playback.Position;
                }
                else
                {
                    shown.Unavailable = true;
                }
            }
        }
        catch (OperationCanceledException) when (shown.Closed.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            shown.Unavailable = true;
            DiagLog.Write("App", "audio waveform unavailable: " + ex.Message);
        }
        finally
        {
            shown.Loading = false;
        }
    }

    private void FollowPlayback()
    {
        bool moving = _view.Timeline.HasLevels && _playback.PlaybackState == MediaPlaybackState.Playing;
        if (moving != _moving)
        {
            _moving = moving;
            if (moving)
                CompositionTarget.Rendering += OnFrame;
            else
                CompositionTarget.Rendering -= OnFrame;
        }
        if (_view.Timeline.HasLevels)
            _view.SetPosition(_playback.Position.TotalSeconds);
    }

    private void OnFrame(object? sender, object e)
    {
        _view.SetPosition(_playback.Position.TotalSeconds);
        Load();
    }

    private void Seek(double seconds)
    {
        if (!_playback.CanSeek || _playback.NaturalDuration <= TimeSpan.Zero)
            return;
        // Position reads back as the target at once, so the bars do not jump back.
        _playback.Position = TimeSpan.FromSeconds(Math.Min(seconds, _playback.NaturalDuration.TotalSeconds));
        FollowPlayback();
    }

    private sealed class ShownFile(string path)
    {
        public string Path { get; } = path;
        public string WaveformId { get; } = Guid.NewGuid().ToString("N");
        public CancellationTokenSource Closed { get; } = new();
        /// <summary>Where the player started or jumped to; null once the host was asked for it.</summary>
        public TimeSpan? OpenAt { get; set; } = TimeSpan.Zero;
        public bool Loading { get; set; }
        /// <summary>Not tried again before the next seek.</summary>
        public bool Unavailable { get; set; }
    }
}
