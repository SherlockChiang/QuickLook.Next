using System.Diagnostics;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class ImageDecodePipelineTests
{
    [Theory]
    [InlineData(0xEE, true)]
    [InlineData(0xE1, false)]
    public async Task OnlyAdobeJpegRequiresWindowsForTheRetainedHandle(byte marker, bool systemOnly)
    {
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, [0xFF, 0xD8, 0xFF, marker, 0, 2, 0xFF, 0xDA, 0, 2]);
            using var handle = File.OpenHandle(path);
            Assert.Equal(systemOnly, NativeImageDecoder.RequiresSystemDecoderHandle(handle, 10, "preview.jpg"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SystemOnlyDecodeCanUseTheNativeFallbackBudget()
    {
        var image = new NativeDecodedImage(new byte[4], 1, 1, 1, 1);
        var result = await ImageDecodePipeline.WithSystemTimeoutAsync(async token =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(2200), token);
            return image;
        }, CancellationToken.None, systemOnly: true);
        Assert.Same(image, result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnExhaustedSystemOnlyDeadlineIsTerminal(bool systemOnly)
    {
        var decode = ImageDecodePipeline.WithSystemTimeoutAsync(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        }, CancellationToken.None, systemOnly);
        if (!systemOnly)
        {
            Assert.Null(await decode);
            return;
        }

        await Assert.ThrowsAsync<TimeoutException>(() => decode);
        var error = RasterImagePublisher.CreateImagePreviewError("request", ".heic", timedOut: true);
        Assert.Equal(PreviewErrorCodes.TimedOut, error.Code);
        Assert.Equal("image-decode", error.Phase);
    }

    [Fact]
    public async Task CallerCancellationStillStopsSystemOnlyDecode()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageDecodePipeline.WithSystemTimeoutAsync(
            token =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<NativeDecodedImage?>(token);
            }, cancellation.Token, systemOnly: true));
    }

    [Fact]
    public async Task DecodeThatIgnoresCancellationIsAbandonedAtTheDeadline()
    {
        var finish = new TaskCompletionSource<NativeDecodedImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var elapsed = Stopwatch.StartNew();
            // The native fallback needs its turn before the App watchdog ends the request at 5 s.
            Assert.Null(await ImageDecodePipeline.WithSystemTimeoutAsync(_ => finish.Task, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.InRange(elapsed.Elapsed.TotalSeconds, 1.5, 4.5);
        }
        finally
        {
            finish.SetResult(null);
        }
    }

    [Fact]
    public async Task AbandonedDecodesKeepTheirSlotsUntilTheyReturn()
    {
        var finish = new TaskCompletionSource<NativeDecodedImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var image = new NativeDecodedImage(new byte[4], 1, 1, 1, 1);
        int started = 0;
        bool nextStarted = false;
        Task<NativeDecodedImage?> next;
        try
        {
            using var superseded = new CancellationTokenSource();
            var stuck = Enumerable.Range(0, ImageDecodePipeline.MaxSystemDecodes)
                .Select(_ => ImageDecodePipeline.WithSystemTimeoutAsync(_ =>
                {
                    Interlocked.Increment(ref started);
                    return finish.Task;
                }, superseded.Token, systemOnly: true))
                .ToArray();
            await WaitUntilAsync(() => Volatile.Read(ref started) == ImageDecodePipeline.MaxSystemDecodes);
            superseded.Cancel();
            foreach (var decode in stuck)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => decode.WaitAsync(TimeSpan.FromSeconds(5)));

            next = ImageDecodePipeline.WithSystemTimeoutAsync(_ =>
            {
                Volatile.Write(ref nextStarted, true);
                return Task.FromResult<NativeDecodedImage?>(image);
            }, CancellationToken.None, systemOnly: true);
            await Task.Delay(150);
            Assert.False(Volatile.Read(ref nextStarted));
        }
        finally
        {
            finish.SetResult(null);
        }
        Assert.Same(image, await next.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    [Theory]
    [InlineData(true, true, "system")]
    [InlineData(false, true, "native")]
    [InlineData(true, false, "system,native")]
    [InlineData(false, false, "native,system")]
    public async Task OnlyAMissStartsTheOtherDecoder(bool systemFirst, bool firstSucceeds, string expected)
    {
        var calls = new List<string>();
        var result = new NativeDecodedImage(new byte[4], 1, 1, 1, 1);

        Task<NativeDecodedImage?> Decode(string name)
        {
            calls.Add(name);
            return Task.FromResult<NativeDecodedImage?>(firstSucceeds || calls.Count == 2 ? result : null);
        }

        var image = await ImageDecodePipeline.DecodeInOrderAsync(
            systemFirst, () => Decode("system"), () => Decode("native"), CancellationToken.None);
        Assert.Same(result, image);
        Assert.Equal(expected, string.Join(",", calls));
    }

    [Fact]
    public async Task CancellationBeforeFallbackStopsDecoding()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageDecodePipeline.DecodeInOrderAsync(
            true,
            () =>
            {
                cancellation.Cancel();
                return Task.FromResult<NativeDecodedImage?>(null);
            },
            () => throw new InvalidOperationException("Unexpected fallback."),
            cancellation.Token));
    }

    [Fact]
    public async Task DecoderExceptionIsNotTreatedAsAMiss()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ImageDecodePipeline.DecodeInOrderAsync(
            false,
            () => throw new InvalidOperationException("Unexpected fallback."),
            () => Task.FromException<NativeDecodedImage?>(new InvalidDataException()),
            CancellationToken.None));
    }
}
