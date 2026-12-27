using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;

namespace QuickLook.Next.App;

/// <summary>One lazily opened Windows video timeline per active media file. Never seeks the player.</summary>
internal sealed class VideoFrameReader(string path)
{
    // Even across fast changes of file, allow at most one additional decoder to seek at a time.
    private static readonly SemaphoreSlim Decoder = new(1, 1);
    private MediaComposition? _composition;

    public Task<NativeRasterImage> ReadAsync(TimeSpan at, int width, int height, CancellationToken token)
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
                using var stream = await _composition.GetThumbnailAsync(
                    position, width, height, VideoFramePrecision.NearestFrame).AsTask(token);
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
                if (!VideoFramePolicy.Matches(width, decoder.PixelWidth) || !VideoFramePolicy.Matches(height, decoder.PixelHeight))
                    throw new InvalidOperationException($"Unexpected video frame dimensions {decoder.PixelWidth}x{decoder.PixelHeight}, wanted {width}x{height}");
                var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    new BitmapTransform { Bounds = new BitmapBounds { Width = (uint)width, Height = (uint)height } },
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask(token);
                return new NativeRasterImage(pixels.DetachPixelData(), width, height);
            }
            finally
            {
                Decoder.Release();
            }
        }, token);
}
