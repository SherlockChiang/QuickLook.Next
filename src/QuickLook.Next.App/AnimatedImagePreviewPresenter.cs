using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class AnimatedImagePreviewPresenter : ImageViewPresenter
{
    private const int WaveformUpdateIntervalMilliseconds = 100;

    private readonly Image _image;
    private readonly UIElement _backdropElement;
    private readonly CompositeTransform _transform = new();
    private double _sourceWidth;
    private double _sourceHeight;
    // Width of the original image when frames were downsampled for playback; zero when unknown.
    private int _originalWidth;
    private int _layoutVersion;
    private NativeAnimationFrames? _nativeFrames;
    private WriteableBitmap? _nativeFrameBitmap;
    private int _nativeFrameIndex;
    private AnimationPlaybackTimeline? _nativeFrameTimeline;
    private Stopwatch? _nativeFrameClock;
    private long _nativePlaybackOffsetMilliseconds;
    private bool _nativeRenderingSubscribed;
    private bool _nativeWaveformEnabled;
    private long _lastWaveformUpdateMilliseconds;
    private bool _waveformUpdatePending;
    private int _waveformVersion;
    private Stopwatch? _openWatch;
    private string _currentPath = "";

    public AnimatedImagePreviewPresenter(
        Border previewRoot, Image image, UIElement backdrop, TextBlock zoomText)
        : base(previewRoot, zoomText)
    {
        _image = image;
        _backdropElement = backdrop;
        _image.Stretch = Stretch.Fill;
        _image.RenderTransformOrigin = new Point(0.5, 0.5);
        _image.RenderTransform = _transform;
        PreviewRoot.Loaded += (_, _) => ScheduleLayoutUpdate();
        _image.ImageOpened += (_, _) =>
        {
            if (_openWatch is { } watch)
            {
                watch.Stop();
                DiagLog.Write("App", $"animated image opened {watch.ElapsedMilliseconds}ms; path={_currentPath}");
                _openWatch = null;
            }
            SyncDecodedImageSize();
            ScheduleLayoutUpdate();
        };
    }

    protected override void PlaceBackdrop(SpriteVisual backdrop)
        => ElementCompositionPreview.SetElementChildVisual(_backdropElement, backdrop);

    public bool HasImage => _image.Source is not null;
    public override bool HasContent => HasImage;
    public bool CanTogglePlayback => _nativeFrames?.FrameCount > 1 && _nativeFrameClock is not null;
    public bool IsPlaybackPaused { get; private set; }
    public Action<ImageWaveform>? WaveformChanged { get; init; }

    public PreviewRenderResult RenderNativeFrames(
        string path,
        PreviewReady ready,
        NativeAnimationFrames frames,
        (double Width, double Height) maxContent,
        bool enableWaveform,
        long initialElapsedMilliseconds = 0)
    {
        StopNativePlayback();
        _nativeFrames = frames;
        try
        {
            _layoutVersion++;
            _currentPath = path;
            _openWatch = null;
            _waveformVersion++;
            _waveformUpdatePending = false;
            _nativeWaveformEnabled = enableWaveform
                && !Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase);
            IsPlaybackPaused = false;
            _nativeFrameBitmap = new WriteableBitmap(frames.Width, frames.Height);
            _nativeFrameTimeline = BuildFrameTimeline(frames);
            _nativePlaybackOffsetMilliseconds = Math.Max(0, initialElapsedMilliseconds);
            if (frames.FrameCount > 1)
                _nativeFrameClock = Stopwatch.StartNew();
            _nativeFrameIndex = _nativeFrameTimeline.GetFrameIndex(
                _nativePlaybackOffsetMilliseconds);
            _sourceWidth = Math.Max(1, frames.Width);
            _sourceHeight = Math.Max(1, frames.Height);
            _originalWidth = RasterZoomPolicy.IsPlausibleSource(
                ready.SourceWidth, ready.SourceHeight, (uint)frames.Width, (uint)frames.Height)
                ? ready.SourceWidth
                : 0;
            _lastWaveformUpdateMilliseconds = 0;
            SyncSource();
            PresentNativeFrame(_nativeFrameIndex);
            SetTransparency(frames.HasTransparency());
            BeginView();
            UpdateLayout();
            ScheduleLayoutUpdate();

            if (frames.FrameCount > 1)
            {
                SubscribeNativeRendering();
            }

            return PreviewWindowBounds.FitRaster(
                UiStrings.BuildPreviewStatus(ready.Kind, ready.Title), frames.Width, frames.Height, maxContent);
        }
        catch
        {
            StopNativePlayback();
            throw;
        }
    }

    public void Clear()
    {
        CaptureKeptView();
        _layoutVersion++;
        StopNativePlayback();
        _openWatch = null;
        _currentPath = "";
        _image.Source = null;
        _sourceWidth = 0;
        _sourceHeight = 0;
        _originalWidth = 0;
        SyncSource();
        SetTransparency(false);
        View.ResetRotation();
        FitView();
    }

    public void TogglePlayback()
    {
        if (!CanTogglePlayback || _nativeFrameClock is null)
            return;

        if (IsPlaybackPaused)
        {
            _nativeFrameClock.Start();
            SubscribeNativeRendering();
            IsPlaybackPaused = false;
            AdvanceNativeFrame();
        }
        else
        {
            UnsubscribeNativeRendering();
            _nativeFrameClock.Stop();
            IsPlaybackPaused = true;
        }
    }

    /// <summary>The frame on screen, as decoded for playback.</summary>
    public bool TryCopyFrame(out byte[] bgra, out int width, out int height)
    {
        (bgra, width, height) = ([], 0, 0);
        if (_nativeFrames is not { } frames)
            return false;
        using var stream = new MemoryStream(checked(frames.Width * frames.Height * 4));
        if (!frames.TryWriteFrame(_nativeFrameIndex, stream))
            return false;
        (bgra, width, height) = (stream.ToArray(), frames.Width, frames.Height);
        return true;
    }

    public void PausePlayback()
    {
        if (CanTogglePlayback && !IsPlaybackPaused)
            TogglePlayback();
    }

    protected override void ApplyLayout(ImageViewLayout layout)
    {
        bool sideways = (View.QuarterTurns & 1) != 0;
        double width = sideways ? layout.Height : layout.Width;
        double height = sideways ? layout.Width : layout.Height;
        // Keep the element inside its slot, where XAML does not clip it, and enlarge it when drawing.
        double fitted = Math.Min(1.0, Math.Min(PreviewRoot.ActualWidth / width, PreviewRoot.ActualHeight / height));
        if (!(fitted > 0))
            return;
        _image.Width = width * fitted;
        _image.Height = height * fitted;
        _transform.ScaleX = _transform.ScaleY = 1 / fitted;
        _transform.Rotation = 90 * View.QuarterTurns;
        _transform.TranslateX = layout.Left + layout.Width / 2 - PreviewRoot.ActualWidth / 2;
        _transform.TranslateY = layout.Top + layout.Height / 2 - PreviewRoot.ActualHeight / 2;
    }

    private void AdvanceNativeFrame()
    {
        if (_nativeFrames is null || _nativeFrames.FrameCount == 0)
            return;

        if (_nativeFrameTimeline is null || _nativeFrameClock is null)
            return;

        int frameIndex = _nativeFrameTimeline.GetFrameIndex(GetPlaybackElapsedMilliseconds());
        if (frameIndex != _nativeFrameIndex)
        {
            _nativeFrameIndex = frameIndex;
            PresentNativeFrame(_nativeFrameIndex);
        }
    }

    private void OnNativeFrameRendering(object? sender, object e)
        => AdvanceNativeFrame();

    private void SubscribeNativeRendering()
    {
        if (_nativeRenderingSubscribed)
            return;

        CompositionTarget.Rendering += OnNativeFrameRendering;
        _nativeRenderingSubscribed = true;
    }

    private void UnsubscribeNativeRendering()
    {
        if (!_nativeRenderingSubscribed)
            return;

        CompositionTarget.Rendering -= OnNativeFrameRendering;
        _nativeRenderingSubscribed = false;
    }

    private void PresentNativeFrame(int index)
    {
        NativeAnimationFrames? frames = _nativeFrames;
        if (frames is null || index < 0 || index >= frames.FrameCount)
            return;

        if (_nativeFrameBitmap is null)
            _nativeFrameBitmap = new WriteableBitmap(frames.Width, frames.Height);

        // PixelBuffer is a fixed-size WinRT buffer. Resizing it (SetLength) can throw a
        // COMException, and it must be unmapped before Invalidate asks XAML to consume it.
        using (var stream = _nativeFrameBitmap.PixelBuffer.AsStream())
        {
            stream.Position = 0;
            if (!frames.TryWriteFrame(index, stream))
                return;
        }
        _nativeFrameBitmap.Invalidate();
        if (!ReferenceEquals(_image.Source, _nativeFrameBitmap))
            _image.Source = _nativeFrameBitmap;

        long elapsed = GetPlaybackElapsedMilliseconds();
        if (_nativeWaveformEnabled
            && _nativeFrameClock is not null
            && elapsed - _lastWaveformUpdateMilliseconds >= WaveformUpdateIntervalMilliseconds)
        {
            _lastWaveformUpdateMilliseconds = elapsed;
            QueueWaveformUpdate(frames, index);
        }
    }

    private void QueueWaveformUpdate(NativeAnimationFrames frames, int frameIndex)
    {
        if (!_nativeWaveformEnabled || _waveformUpdatePending || WaveformChanged is null)
            return;

        _waveformUpdatePending = true;
        int version = _waveformVersion;
        _ = Task.Run(() => frames.CreateWaveform(frameIndex)).ContinueWith(task =>
        {
            PreviewRoot.DispatcherQueue.TryEnqueue(() =>
            {
                if (version != _waveformVersion)
                    return;
                _waveformUpdatePending = false;
                if (_nativeWaveformEnabled && task.IsCompletedSuccessfully && task.Result is { } waveform)
                    WaveformChanged?.Invoke(waveform);
            });
        }, TaskScheduler.Default);
    }

    private void StopNativePlayback()
    {
        UnsubscribeNativeRendering();
        NativeAnimationFrames? frames = _nativeFrames;
        _nativeFrames = null;
        _waveformVersion++;
        _waveformUpdatePending = false;
        _nativeWaveformEnabled = false;
        frames?.Dispose();
        _nativeFrameBitmap = null;
        _nativeFrameIndex = 0;
        _nativeFrameTimeline = null;
        _nativeFrameClock = null;
        _nativePlaybackOffsetMilliseconds = 0;
        _lastWaveformUpdateMilliseconds = 0;
        IsPlaybackPaused = false;
    }

    private long GetPlaybackElapsedMilliseconds()
    {
        long elapsed = _nativeFrameClock?.ElapsedMilliseconds ?? 0;
        return _nativePlaybackOffsetMilliseconds > long.MaxValue - elapsed
            ? long.MaxValue
            : _nativePlaybackOffsetMilliseconds + elapsed;
    }

    private static AnimationPlaybackTimeline BuildFrameTimeline(NativeAnimationFrames frames)
    {
        var delays = new int[frames.FrameCount];
        for (int i = 0; i < frames.FrameCount; i++)
            delays[i] = Math.Clamp(frames.GetDelayMilliseconds(i), 20, 1_000);
        return new AnimationPlaybackTimeline(delays);
    }

    public void ScheduleLayoutUpdate()
    {
        if (_image.Source is null)
            return;

        int version = _layoutVersion;
        PreviewRoot.DispatcherQueue.TryEnqueue(() =>
        {
            if (version != _layoutVersion)
                return;

            var layoutWatch = Stopwatch.StartNew();
            UpdateLayout();
            layoutWatch.Stop();
            DiagLog.Write("App", $"animated image layout apply {layoutWatch.ElapsedMilliseconds}ms; path={_currentPath}");
            QueueDelayedLayoutUpdate(50, version);
            QueueDelayedLayoutUpdate(150, version);
        });
    }

    private void QueueDelayedLayoutUpdate(int delayMs, int version)
    {
        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            PreviewRoot.DispatcherQueue.TryEnqueue(() =>
            {
                if (version == _layoutVersion)
                    UpdateLayout();
            });
        }, TaskScheduler.Default);
    }

    private void SyncDecodedImageSize()
    {
        if (_image.Source is not BitmapSource bitmap)
            return;

        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            return;

        if (Math.Abs(_sourceWidth - bitmap.PixelWidth) < 0.1
            && Math.Abs(_sourceHeight - bitmap.PixelHeight) < 0.1)
        {
            return;
        }

        _sourceWidth = bitmap.PixelWidth;
        _sourceHeight = bitmap.PixelHeight;
        SyncSource();
    }

    // Percentages refer to original pixels, matching still images and the header dimensions.
    // The fitted view never enlarges playback frames.
    private void SyncSource()
    {
        double shrink = _originalWidth > 0 && _sourceWidth > 0 ? _sourceWidth / _originalWidth : 1.0;
        View.MaxFitDipScale = shrink;
        View.SetSource(_sourceWidth / shrink, _sourceHeight / shrink);
    }
}
