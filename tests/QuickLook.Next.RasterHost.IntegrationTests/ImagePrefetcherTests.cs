using QuickLook.Next.Contracts;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class ImagePrefetcherTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public void CacheMatchesEveryPartOfTheKey()
    {
        var cache = new DecodedImageCache();
        var image = Image();
        cache.Store(Key("a"), image);
        Assert.Same(image, cache.Find(Key("a")));
        Assert.Null(cache.Find(Key("b")));
        Assert.Null(cache.Find(Key("a") with { LogicalName = "b.png" }));
        Assert.Null(cache.Find(Key("a") with { TargetWidth = 11 }));
        Assert.Null(cache.Find(Key("a") with { TargetHeight = 11 }));
        Assert.Null(cache.Find(Key("a") with { Hdr = true }));
        cache.Clear();
        Assert.Null(cache.Find(Key("a")));
    }

    [Fact]
    public void CacheDropsTheLeastRecentlyUsedImagePastEitherLimit()
    {
        var byCount = new DecodedImageCache(maxEntries: 2, maxBytes: 1000);
        byCount.Store(Key("a"), Image());
        byCount.Store(Key("b"), Image());
        Assert.NotNull(byCount.Find(Key("a")));
        byCount.Store(Key("c"), Image());
        Assert.Null(byCount.Find(Key("b")));
        Assert.NotNull(byCount.Find(Key("a")));
        Assert.NotNull(byCount.Find(Key("c")));

        var byBytes = new DecodedImageCache(maxEntries: 10, maxBytes: 100);
        byBytes.Store(Key("a"), Image(60));
        byBytes.Store(Key("b"), Image(30) with { Rgba16Float = new byte[20] });
        Assert.Null(byBytes.Find(Key("a")));
        Assert.NotNull(byBytes.Find(Key("b")));
        byBytes.Store(Key("c"), Image(101)); // Too large to keep, and not a reason to drop the rest.
        Assert.Null(byBytes.Find(Key("c")));
        Assert.NotNull(byBytes.Find(Key("b")));
    }

    [Fact]
    public async Task OpenJoinsTheRunningDecodeOfTheSameImage()
    {
        var cache = new DecodedImageCache();
        var prefetcher = new ImagePrefetcher(cache, TimeSpan.FromMinutes(1));
        var decode = NewDecode();
        Task<bool> prefetch = prefetcher.RunAsync(Key("a"), _ => decode.Task);
        // The open is already waiting although the prefetch was not awaited first.
        Task<NativeDecodedImage?> open = prefetcher.FindAsync(Key("a"), CancellationToken.None);
        Assert.False(open.IsCompleted);
        var image = Image();
        decode.SetResult(image);
        Assert.Same(image, await open.WaitAsync(Wait));
        Assert.True(await prefetch.WaitAsync(Wait));
        Assert.Same(image, cache.Find(Key("a")));
        Assert.True(await prefetcher.RunAsync(Key("a"), _ => throw new InvalidOperationException("Already kept.")));
    }

    [Fact]
    public async Task OpeningAnotherImageStopsTheRunningDecode()
    {
        var cache = new DecodedImageCache();
        var prefetcher = new ImagePrefetcher(cache);
        Task<bool> prefetch = prefetcher.RunAsync(Key("a"), WaitForCancellationAsync);
        Assert.Null(await prefetcher.FindAsync(Key("b"), CancellationToken.None).WaitAsync(Wait));
        Assert.False(await prefetch.WaitAsync(Wait));
        Assert.Null(cache.Find(Key("a")));
    }

    [Fact]
    public async Task AbandonedDecodeKeepsTheOnlySlotAndIsNeverJoined()
    {
        var cache = new DecodedImageCache();
        var prefetcher = new ImagePrefetcher(cache, TimeSpan.FromMilliseconds(400));
        var stuck = NewDecode();
        int started = 0;
        Task<bool> first = prefetcher.RunAsync(Key("a"), _ => stuck.Task);
        Task<bool> second = prefetcher.RunAsync(Key("b"), _ =>
        {
            Interlocked.Increment(ref started);
            return Task.FromResult<NativeDecodedImage?>(Image());
        });
        Assert.False(await first.WaitAsync(Wait)); // Replaced by the second request.
        Assert.Null(await prefetcher.FindAsync(Key("b"), CancellationToken.None).WaitAsync(Wait));
        Assert.False(await second.WaitAsync(Wait)); // Its deadline passed while it waited.
        Assert.Equal(0, started);

        stuck.SetResult(null);
        Assert.True(await RetryAsync(() => prefetcher.RunAsync(Key("c"), _ => Task.FromResult<NativeDecodedImage?>(Image()))));
    }

    [Fact]
    public async Task FailedCanceledAndExpiredDecodesLeaveTheOpenToDecodeItself()
    {
        var cache = new DecodedImageCache();
        var prefetcher = new ImagePrefetcher(cache, TimeSpan.FromMilliseconds(200));
        Assert.False(await prefetcher.RunAsync(Key("a"), _ => Task.FromResult<NativeDecodedImage?>(null)));
        Assert.False(await prefetcher.RunAsync(Key("a"), _ => throw new InvalidDataException()));

        Task<bool> expired = prefetcher.RunAsync(Key("a"), WaitForCancellationAsync);
        Assert.Null(await prefetcher.FindAsync(Key("a"), CancellationToken.None).WaitAsync(Wait));
        Assert.False(await expired.WaitAsync(Wait));

        var stopping = new ImagePrefetcher(cache, TimeSpan.FromMinutes(1));
        Task<bool> stopped = stopping.RunAsync(Key("s"), WaitForCancellationAsync);
        stopping.Cancel();
        Assert.False(await stopped.WaitAsync(Wait));

        // A new prefetcher: the expired decode above may still be giving its slot back.
        using var closed = new CancellationTokenSource();
        var decode = NewDecode();
        var joined = new ImagePrefetcher(cache, TimeSpan.FromMinutes(1));
        _ = joined.RunAsync(Key("a"), _ => decode.Task);
        Task<NativeDecodedImage?> open = joined.FindAsync(Key("a"), closed.Token);
        closed.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open.WaitAsync(Wait));
        decode.SetResult(null);
    }

    [Fact]
    public async Task PipelineReusesPixelsOnlyForTheSameUnchangedFileAndBox()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ql-reuse-{Guid.NewGuid():N}.png");
        byte[] png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII=");
        try
        {
            await File.WriteAllBytesAsync(path, png);
            var cache = new DecodedImageCache();
            var pipeline = new ImageDecodePipeline(
                new AnimationScheduler(_ => Task.CompletedTask, () => null, _ => { }), cache, new ImagePrefetcher(cache));
            NativeDecodedImage first = await DecodeAsync();
            Assert.Same(first, await DecodeAsync());
            Assert.NotSame(first, await DecodeAsync(width: 32));
            Assert.NotSame(first, await DecodeAsync(reuse: false));
            Assert.Same(first, await DecodeAsync());

            await Task.Delay(50); // File times follow the system clock tick.
            await File.WriteAllBytesAsync(path, png);
            Assert.NotSame(first, await DecodeAsync());

            async Task<NativeDecodedImage> DecodeAsync(uint width = 64, bool reuse = true)
            {
                var source = QuickLook.Next.Core.WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
                string name = Path.GetFileName(path);
                using var session = new RasterPreviewSession(
                    source.Handle, source.Length, name, RetainedRasterOperations.StaticImage);
                Assert.True(session.TryAcquire(RetainedRasterOperations.StaticImage, out var lease));
                using (lease)
                {
                    var probe = new FileProbe(path, ".png", []) { Kind = "image", Size = source.Length };
                    var image = await pipeline.DecodeHandleAsync(
                        new RasterOpen("id", path, probe, width, 64, false), lease!, false, CancellationToken.None, reuse);
                    return Assert.IsType<NativeDecodedImage>(image);
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("a.gif")]
    [InlineData("a.svg")]
    [InlineData("a.ico")]
    public void FormatsThatNeedTheNativeDecoderAreNeverKept(string name)
    {
        string path = Path.GetTempFileName();
        try
        {
            using var handle = File.OpenHandle(path);
            Assert.Null(ImageDecodePipeline.CreateKey(handle, 0, name, 1, 1, false));
            Assert.NotNull(ImageDecodePipeline.CreateKey(handle, 0, "a.png", 1, 1, false));
            Assert.Null(ImageDecodePipeline.CreateKey(handle, 1, "a.png", 1, 1, false));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<bool> RetryAsync(Func<Task<bool>> run)
    {
        for (int attempt = 0; attempt < 20; attempt++)
            if (await run())
                return true;
        return false;
    }

    private static async Task<NativeDecodedImage?> WaitForCancellationAsync(CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return null;
    }

    private static TaskCompletionSource<NativeDecodedImage?> NewDecode()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static DecodedImageKey Key(string identity) => new(identity, "image.png", 10, 10, false);

    private static NativeDecodedImage Image(int bytes = 4) => new(new byte[bytes], 1, 1, 1, 1);
}
