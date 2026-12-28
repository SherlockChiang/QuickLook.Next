using System.Collections.Concurrent;
using QuickLook.Next.Core;
using Windows.Media.Ocr;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class ImageTextTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    // 420 x 110 pixels, black on white: "Invoice 1280.50 for two", "Press Space to close".
    private const string Picture =
        "iVBORw0KGgoAAAANSUhEUgAAAaQAAABuAQMAAABShvUQAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAGUExURQAAAP//" +
        "/6XZn90AAAAJcEhZcwAADsMAAA7DAcdvqGQAAAK1SURBVFjD7dfPa9swFAdwtz7oqH9gROxP2C1lnTXYPzLYoeeRSwsh6his7FL3" +
        "2EIW/R1jF4ceTNmo/4R6GCZ2WowOkairt6c0SfcjdpMedpl1MELmA+b7nuA5gAesSdCqVrWqVQDsr1fNit+pGyCOGe62HIV8bVVW" +
        "W4bkzOETUn9wdY+arXFly0LFFdgCMn8g11HvodI6yyrQegP1caZSVOV9KnqpK8NkUjGwXklVgbKwNeFP3LbgEVmtnh/YnMpgQr2y" +
        "aqES9thtR1E3XK06OzZNR1GhUNmKoiKosjimIKPodbla8R2bqZFQGlVpCKrQK5kxVKOeXa3ErpZ6CJlXRVlIBaVXXHGQj0Z7VaNK" +
        "QlSZTwPMUg2HqlbtLRVTFlW1VB++1KpoprBA1ok/1Nk6ymeeZb5qc3VxUas4nWWI6gbjQGW8khmqz9+1rVWzek3BYvRFKp+VpfL1" +
        "QnX+tSzrFJv1BgFrgn28Kbsh3pQsYRzeFoUJ65Q0XI4N9apPjYjwbkI2ERzOlcYLukptvlrVqla1qlWt+gdKNqtA3O4rspGaj3qT" +
        "pRJrKD4flPV0fujWUvHtXsFGKnuQunyVO5KgOuVjCCfC0AQglIkjE9GgXhz2ySEUcMKCKky4oYGoQhn0ScLr1TFj3WkHfxaO4t39" +
        "61i6QcTN9SjqTuOGGbvD+RlO2obH6eAAZOYGglsYiR3c19crGgivHE68rofhuD5IDUM4Wwa1SrlB8Ehg/EdS5T0I6EINRUDrvxBV" +
        "h44BcOINflUj2qwEpAabQ37r9PynzpVMV0d4pzSWFtXgN6UbFY50qH7o+NJnCIsMuZaNin3SA6HU0bGv19WiXk91fNWkDrskgJyc" +
        "sO1+mDA37419krAmlfTpGzDslL8TJOfgAyVyXNG8vqPuVkObt2pNte5qVav+O/UTStVsZSQujgsAAAAASUVORK5CYII=";
    private static readonly ImageRegion Whole = new(420, 110, 0, 0, 420, 110);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"quicklook-next-text-{Guid.NewGuid():N}.png");
    private readonly ConcurrentQueue<ControlMessage> _messages = new();
    private readonly ConcurrentBag<Task> _workers = [];
    private readonly RasterPreviewSession _source;

    public ImageTextTests()
    {
        File.WriteAllBytes(_path, Convert.FromBase64String(Picture));
        (Microsoft.Win32.SafeHandles.SafeFileHandle handle, long length) = WindowsHandleTransfer.OpenPinnedReadOnlyFile(_path);
        _source = new RasterPreviewSession(handle, length, _path, RetainedRasterOperations.StaticImage);
    }

    public void Dispose()
    {
        _source.Dispose();
        File.Delete(_path);
    }

    [Fact]
    public async Task Reads_the_lines_and_where_they_are()
    {
        // Which languages there are depends on the Windows the test runs on.
        if (ImageTextRecognizer.CreateEngines() is (null, null))
        {
            Assert.Null(await ImageTextRecognizer.RecognizeAsync(Lease(), Whole, 0, CancellationToken.None));
            return;
        }

        ImageText text = (await ImageTextRecognizer.RecognizeAsync(Lease(), Whole, 0, CancellationToken.None))!;
        Assert.True(text.IsValid());
        Assert.Equal((420, 110), (text.Width, text.Height));
        Assert.Equal(2, text.Lines.Count);
        if (HasEnglish)
            Assert.Equal("Invoice 1280.50 for two\r\nPress Space to close", ImageTextMerger.Join(text.Lines));
        ImageTextWord first = text.Lines[0].Words[0], last = text.Lines[1].Words[^1];
        Assert.InRange(first.X, 30, 80);
        Assert.InRange(first.Y, 20, 36);
        Assert.InRange(last.X, 200, 260);
        Assert.InRange(last.Y, 70, 86);
    }

    [Fact]
    public async Task Reads_only_the_part_that_was_asked_for()
    {
        if (!HasEnglish)
            return;
        ImageText text = (await ImageTextRecognizer.RecognizeAsync(
            Lease(), new ImageRegion(420, 110, 0, 55, 420, 55), 0, CancellationToken.None))!;
        Assert.Equal("Press Space to close", ImageTextMerger.Join(text.Lines));
        Assert.InRange(text.Lines[0].Words[0].Y, 15, 31);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Pixels_are_turned_as_the_image_is_shown(int quarterTurns)
    {
        // One dark pixel in the upper left corner of 40 x 20 white ones, too few to be worth enlarging twice.
        byte[] bgra = Enumerable.Repeat((byte)255, 40 * 20 * 4).ToArray();
        bgra[0] = bgra[1] = bgra[2] = 0;
        (byte[] gray, int width, int height) = ImageTextPixels.Prepare(bgra, 40, 20, quarterTurns);
        Assert.Equal(quarterTurns == 2 ? (80, 40) : (40, 80), (width, height));
        int darkest = Array.IndexOf(gray, gray.Min());
        (int x, int y) = quarterTurns switch { 1 => (width - 1, 0), 2 => (width - 1, height - 1), _ => (0, height - 1) };
        Assert.Equal((x, y), (darkest % width, darkest / width));
    }

    [Theory]
    [InlineData(0, 255)]   // Black drawing on nothing.
    [InlineData(255, 0)]   // White drawing on nothing.
    public void Transparent_background_contrasts_with_what_is_drawn(byte drawn, byte background)
    {
        byte[] bgra = new byte[8 * 8 * 4];
        for (int i = 0; i < 16; i++)
            (bgra[i * 4], bgra[i * 4 + 1], bgra[i * 4 + 2], bgra[i * 4 + 3]) = (drawn, drawn, drawn, 255);
        (byte[] gray, _, _) = ImageTextPixels.Prepare(bgra, 8, 8, 0);
        Assert.InRange(gray[0] - drawn, -1, 1);
        Assert.InRange(gray[^1] - background, -1, 1);
    }

    [Fact]
    public async Task Newer_request_replaces_the_older_and_close_ends_it()
    {
        var started = new SemaphoreSlim(0);
        var scheduler = Create(async (_, _, _, token) =>
        {
            started.Release();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            return null;
        });
        scheduler.Start(new PreviewImageTextOpen("first", "preview", Whole, 0), Lease());
        Assert.True(await started.WaitAsync(Timeout));
        Task first = Assert.Single(_workers);
        scheduler.Start(new PreviewImageTextOpen("second", "preview", Whole, 0), Lease());
        Assert.True(await started.WaitAsync(Timeout));
        await first.WaitAsync(Timeout);
        scheduler.Close("first"); // It is gone already and must not take the second along.
        Assert.False(_workers.Single(worker => worker != first).IsCompleted);
        scheduler.Close("second");
        await Task.WhenAll(_workers).WaitAsync(Timeout);
        Assert.Empty(_messages);
    }

    [Fact]
    public async Task Slow_cancellation_blocks_the_next_read_and_superseded_waiters_release_their_handles()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<int>();
        var scheduler = Create(async (_, _, turns, _) =>
        {
            calls.Enqueue(turns);
            if (turns == 0)
            {
                started.SetResult();
                await finish.Task; // Simulate an in-flight decoder that cannot yet acknowledge cancellation.
            }
            return null;
        });
        var first = Lease();
        var replaced = Lease();
        var last = Lease();
        scheduler.Start(new PreviewImageTextOpen("first", "preview", Whole, 0), first);
        await started.Task.WaitAsync(Timeout);
        try
        {
            Task active = Assert.Single(_workers);
            scheduler.Start(new PreviewImageTextOpen("replaced", "preview", Whole, 1), replaced);
            Task waiting = _workers.Single(task => task != active);
            scheduler.Start(new PreviewImageTextOpen("last", "preview", Whole, 2), last);
            await waiting.WaitAsync(Timeout);
            Assert.True(replaced.Handle.IsClosed);
            Assert.False(last.Handle.IsClosed);
            Assert.Equal([0], calls.ToArray());
        }
        finally
        {
            finish.SetResult();
            await Task.WhenAll(_workers).WaitAsync(Timeout);
        }
        Assert.Equal([0, 2], calls.ToArray());
        Assert.True(first.Handle.IsClosed);
        Assert.True(last.Handle.IsClosed);
        Assert.Equal("last", Assert.IsType<PreviewImageTextReady>(Assert.Single(_messages)).RequestId);
    }

    [Theory]
    [InlineData(3000, 10, 'X', 80)]
    [InlineData(1, 30000, '文', 200)]
    public async Task Valid_but_oversized_text_keeps_a_readable_prefix_that_fits_the_pipe(
        int lineCount, int words, char letter, int length)
    {
        var word = new ImageTextWord(new string(letter, length), 500, 5, 1, 1);
        var line = new ImageTextLine(0, Enumerable.Repeat(word, words).ToArray());
        var text = new ImageText(1500, 30000, Enumerable.Repeat(line, lineCount).ToArray());
        Assert.True(text.IsValid());
        var scheduler = Create((_, _, _, _) => Task.FromResult<ImageText?>(text));
        scheduler.Start(new PreviewImageTextOpen("request", "preview", Whole, 0), Lease());
        await Task.WhenAll(_workers).WaitAsync(Timeout);
        var reply = Assert.IsType<PreviewImageTextReady>(Assert.Single(_messages));
        Assert.True(reply.Text!.Truncated);
        Assert.True(reply.Text.IsValid());
        Assert.Equal(word, reply.Text.Lines[0].Words[0]);
        Assert.InRange(reply.Text.Lines.Sum(l => l.Words.Count), 1, lineCount * words - 1);
        using var stream = new MemoryStream();
        using var pipe = new PipeChannel(stream);
        await pipe.SendAsync(reply);
        stream.Position = 0;
        var received = Assert.IsType<PreviewImageTextReady>(await pipe.ReceiveAsync());
        Assert.True(received.Text!.Truncated);
        Assert.Equal(reply.Text.Lines.Count, received.Text.Lines.Count);
    }

    [Fact]
    public void Short_text_passes_without_truncation()
    {
        var text = new ImageText(100, 100, [new ImageTextLine(0, [new ImageTextWord("你好", 10, 10, 4, 4)])]);
        var reply = new PreviewImageTextReady("read", "preview", text);
        Assert.Same(reply, ImageTextReply.Fit(reply, default));
        Assert.False(text.Truncated);
    }

    [Fact]
    public async Task Failure_and_impossible_text_are_errors_of_the_request()
    {
        var scheduler = Create((_, _, _, _) => throw new InvalidDataException());
        scheduler.Start(new PreviewImageTextOpen("broken", "preview", Whole, 0), Lease());
        await Task.WhenAll(_workers).WaitAsync(Timeout);
        Assert.Equal("broken", Assert.IsType<PreviewError>(Assert.Single(_messages)).RequestId);

        _messages.Clear();
        scheduler = Create((_, _, _, _) => Task.FromResult<ImageText?>(new ImageText(10, 10,
            [new ImageTextLine(0, [new ImageTextWord("far", 500, 5, 1, 1)])])));
        scheduler.Start(new PreviewImageTextOpen("beside", "preview", Whole, 0), Lease());
        await Task.WhenAll(_workers).WaitAsync(Timeout);
        Assert.Equal("beside", Assert.IsType<PreviewError>(Assert.Single(_messages)).RequestId);
    }

    private static bool HasEnglish => ImageTextRecognizer.CreateEngines().Alphabetic?.RecognizerLanguage.LanguageTag
        .StartsWith("en", StringComparison.OrdinalIgnoreCase) == true;

    private ImageTextScheduler Create(
        Func<RetainedRasterSourceLease, ImageRegion, int, CancellationToken, Task<ImageText?>> recognize)
        => new(message =>
        {
            _messages.Enqueue(message);
            return Task.CompletedTask;
        }, recognize, _workers.Add);

    private RetainedRasterSourceLease Lease()
    {
        Assert.True(_source.TryAcquire(RetainedRasterOperations.StaticImage, out RetainedRasterSourceLease? lease));
        return lease!;
    }
}
