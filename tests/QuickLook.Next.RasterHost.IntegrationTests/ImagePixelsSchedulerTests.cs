using System.Collections.Concurrent;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class ImagePixelsSchedulerTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly List<Task> _workers = [];
    private readonly ConcurrentQueue<ControlMessage> _messages = new();
    private string _path = "";
    private RasterPreviewSession? _source;

    public async Task InitializeAsync()
    {
        _path = await ImageRegionDecodeTests.CreateImageAsync(".jpg", 3000, 2000, 6);
        var (handle, length) = WindowsHandleTransfer.OpenPinnedReadOnlyFile(_path);
        _source = new RasterPreviewSession(handle, length, _path, RetainedRasterOperations.StaticImage);
    }

    public Task DisposeAsync()
    {
        _source?.Dispose();
        File.Delete(_path);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Whole_photo_is_copied_upright_at_its_own_size()
    {
        ImagePixelsScheduler scheduler = Create(ImageDecodePipeline.DecodeFullSizeAsync);
        scheduler.Start(new PreviewImagePixelsOpen("copy", "preview"), Lease());
        await Task.WhenAll(_workers).WaitAsync(Timeout);

        var ready = Assert.IsType<PreviewImagePixelsReady>(Assert.Single(_messages));
        Assert.Equal(("copy", "preview", 2000, 3000), (ready.RequestId, ready.PreviewRequestId, ready.Width, ready.Height));
        using (SharedSectionView view = Map(ready))
        {
            // Turned a quarter clockwise, the source's left edge is on top and its blue ramp runs down.
            int middle = 1000 * 4;
            Assert.InRange(view.Bytes[middle], 0, 12);
            Assert.InRange(view.Bytes[2999 * 2000 * 4 + middle], 243, 255);
        }
        scheduler.Close("another copy");
        using (Map(ready)) { }
        scheduler.Close("copy");
        Assert.ThrowsAny<Exception>(() => Map(ready).Dispose());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The part comes from a smaller decode of the whole image.
    public async Task Part_of_a_photo_has_the_pixels_of_the_whole_copy(bool scaled)
    {
        ImageRegion region = scaled
            ? new ImageRegion(1000, 1500, 200, 300, 400, 250)
            : new ImageRegion(2000, 3000, 700, 1100, 613, 401);
        ImagePixelsScheduler scheduler = Create(ImageDecodePipeline.DecodeFullSizeAsync);
        scheduler.Start(new PreviewImagePixelsOpen("whole", "preview"), Lease());
        await Task.WhenAll(_workers).WaitAsync(Timeout);
        var whole = Assert.IsType<PreviewImagePixelsReady>(Assert.Single(_messages));
        byte[] all;
        using (SharedSectionView view = Map(whole))
            all = view.Bytes.ToArray();
        _messages.Clear();

        scheduler.Start(new PreviewImagePixelsOpen("part", "preview", region), Lease());
        await Task.WhenAll(_workers).WaitAsync(Timeout);
        var part = Assert.IsType<PreviewImagePixelsReady>(Assert.Single(_messages));
        Assert.Equal((region.Width, region.Height), (part.Width, part.Height));
        using SharedSectionView shown = Map(part);
        int step = scaled ? 2 : 1;
        for (int y = 0; y < region.Height; y += 7)
        {
            for (int x = 0; x < region.Width; x += 7)
            {
                int at = (y * region.Width + x) * 4;
                for (int channel = 0; channel < 3; channel++)
                {
                    // The photo has a checkerboard: one pixel beside the right place would differ by about 100.
                    int sum = 0;
                    for (int i = 0; i < step * step; i++)
                        sum += all[(((region.Y + y) * step + i / step) * 2000 + (region.X + x) * step + i % step) * 4 + channel];
                    int expected = sum / (step * step);
                    Assert.InRange(shown.Bytes[at + channel], expected - (scaled ? 8 : 0), expected + (scaled ? 8 : 0));
                }
            }
        }
    }

    [Theory]
    [InlineData(2000, 2000, 0, 0, 100, 100)] // Not the shape of the photo.
    [InlineData(4000, 6000, 0, 0, 100, 100)] // Larger than the photo.
    public async Task Part_that_does_not_belong_to_the_photo_is_refused(
        int scaledWidth, int scaledHeight, int x, int y, int width, int height)
    {
        ImagePixelsScheduler scheduler = Create(ImageDecodePipeline.DecodeFullSizeAsync);
        scheduler.Start(
            new PreviewImagePixelsOpen("copy", "preview", new ImageRegion(scaledWidth, scaledHeight, x, y, width, height)), Lease());
        await Task.WhenAll(_workers).WaitAsync(Timeout);
        Assert.Equal("copy", Assert.IsType<PreviewError>(Assert.Single(_messages)).RequestId);
    }

    [Fact]
    public async Task Newer_copy_and_close_stop_the_older_one_silently()
    {
        var started = new ConcurrentQueue<TaskCompletionSource<CancellationToken>>(
            [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)]);
        TaskCompletionSource<CancellationToken>[] tokens = [.. started];
        ImagePixelsScheduler scheduler = Create(async (_, _, token) =>
        {
            started.TryDequeue(out var signal);
            signal!.SetResult(token);
            await Task.Delay(Timeout, token);
            return null;
        });

        scheduler.Start(new PreviewImagePixelsOpen("first", "preview"), Lease());
        CancellationToken first = await tokens[0].Task.WaitAsync(Timeout);
        scheduler.Start(new PreviewImagePixelsOpen("second", "preview"), Lease());
        CancellationToken second = await tokens[1].Task.WaitAsync(Timeout);
        Assert.True(first.IsCancellationRequested);
        Assert.False(second.IsCancellationRequested);
        scheduler.Close("second");
        await Task.WhenAll(_workers).WaitAsync(Timeout);
        Assert.True(second.IsCancellationRequested);
        Assert.Empty(_messages);
    }

    [Fact]
    public async Task Undecodable_image_reports_one_failure()
    {
        ImagePixelsScheduler scheduler = Create((_, _, _) => Task.FromResult<NativeDecodedImage?>(null));
        scheduler.Start(new PreviewImagePixelsOpen("copy", "preview"), Lease());
        await Task.WhenAll(_workers).WaitAsync(Timeout);
        Assert.Equal("copy", Assert.IsType<PreviewError>(Assert.Single(_messages)).RequestId);
    }

    private ImagePixelsScheduler Create(
        Func<RetainedRasterSourceLease, ImageRegion?, CancellationToken, Task<NativeDecodedImage?>> decode)
        => new(message =>
        {
            _messages.Enqueue(message);
            return Task.CompletedTask;
        }, decode, _workers.Add);

    private RetainedRasterSourceLease Lease()
    {
        Assert.True(_source!.TryAcquire(RetainedRasterOperations.StaticImage, out RetainedRasterSourceLease? lease));
        return lease!;
    }

    private static SharedSectionView Map(PreviewImagePixelsReady ready)
        => SharedSectionView.DuplicateAndMapReadOnly(
            System.Diagnostics.Process.GetCurrentProcess().SafeHandle, ready.SectionHandle, ready.Width * ready.Height * 4);
}
