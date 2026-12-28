using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;

namespace QuickLook.Next.App;

/// <summary>One lazily opened Windows video timeline per active media file. Never seeks the player.</summary>
internal sealed class VideoFrameReader(string path)
{
    private const int MaxThumbnailWidth = 1024;
    // Many recordings start black.
    private static readonly TimeSpan ThumbnailTime = TimeSpan.FromSeconds(1);
    // Even across fast changes of file, allow at most one additional decoder to seek at a time.
    private static readonly SemaphoreSlim Decoder = new(1, 1);
    private MediaComposition? _composition;

    public Task<NativeRasterImage> ReadAsync(TimeSpan at, int width, int height, CancellationToken token)
        => ReadAsync(at, width, height, VideoFramePrecision.NearestFrame, token);

    /// <summary>A small picture from near the beginning, in the shape of the video.</summary>
    public Task<NativeRasterImage> ReadThumbnailAsync(int height, CancellationToken token)
        => ReadAsync(ThumbnailTime, 0, height, VideoFramePrecision.NearestKeyFrame, token);

    private Task<NativeRasterImage> ReadAsync(
        TimeSpan at, int width, int height, VideoFramePrecision precision, CancellationToken token)
        => Task.Run(async () =>
        {
            await Decoder.WaitAsync(token);
            try
            {
                if (_composition is null)
                {
                    var file = await StorageFile.GetFileFromPathAsync(path).AsTask(token);
                    var clip = await MediaClip.CreateFromFileAsync(file).AsTask(token);
                    token.ThrowIfCancellationRequested();
                    var timeline = new MediaComposition();
                    timeline.Clips.Add(clip);
                    _composition = timeline;
                }
                var position = VideoFramePolicy.Sample(at, _composition.Duration);
                // Without a width Windows follows the shape of the video.
                using var stream = await _composition.GetThumbnailAsync(position, width, height, precision).AsTask(token);
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
                int columns = width == 0 ? (int)Math.Min(decoder.PixelWidth, MaxThumbnailWidth) : width;
                if (!VideoFramePolicy.Matches(columns, decoder.PixelWidth) || !VideoFramePolicy.Matches(height, decoder.PixelHeight))
                    throw new InvalidOperationException($"Unexpected video frame dimensions {decoder.PixelWidth}x{decoder.PixelHeight}, wanted {width}x{height}");
                var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    new BitmapTransform { Bounds = new BitmapBounds { Width = (uint)columns, Height = (uint)height } },
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask(token);
                return new NativeRasterImage(pixels.DetachPixelData(), columns, height);
            }
            finally
            {
                Decoder.Release();
            }
        }, token);
}
