using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Threading.Channels;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class ImageRegionDecodeTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Fitted_photo_shows_the_same_picture_as_the_full_size_one(int orientation)
    {
        string path = await CreateImageAsync(".jpg", 1200, 800, (ushort)orientation);
        try
        {
            using var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path).Handle;
            long length = new FileInfo(path).Length;
            async Task<NativeDecodedImage> Decode(uint box) => Assert.IsType<NativeDecodedImage>(
                await SystemImageDecoder.TryDecodeHandleAsync(source, length, "photo.jpg", default, box, box));
            NativeDecodedImage full = await Decode(0);
            NativeDecodedImage fitted = await Decode(600);

            bool sideways = orientation >= 5;
            Assert.Equal(sideways ? (800, 1200) : (1200, 800), (full.Width, full.Height));
            Assert.Equal(sideways ? (400, 600) : (600, 400), (fitted.Width, fitted.Height));
            long difference = 0;
            for (int y = 0; y < fitted.Height; y++)
            {
                for (int x = 0; x < fitted.Width * 4; x++)
                {
                    int column = x / 4 * 8 + x % 4, row = y * 2 * full.Width * 4;
                    int average = (full.Bgra[row + column] + full.Bgra[row + column + 4]
                        + full.Bgra[row + full.Width * 4 + column] + full.Bgra[row + full.Width * 4 + column + 4]) / 4;
                    difference += Math.Abs(average - fitted.Bgra[y * fitted.Width * 4 + x]);
                }
            }
            double mean = (double)difference / fitted.Bgra.Length;
            Assert.True(mean < 3, $"mean difference {mean:0.0}");
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(".jpg", 1)]
    [InlineData(".jpg", 3)]
    [InlineData(".jpg", 5)]
    [InlineData(".jpg", 6)]
    [InlineData(".jpg", 8)]
    [InlineData(".png", 1)]
    public async Task Region_matches_the_same_part_of_the_whole_image(string extension, int orientation)
    {
        string path = await CreateImageAsync(extension, 1200, 800, (ushort)orientation);
        try
        {
            using var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path).Handle;
            long length = new FileInfo(path).Length;
            Task<NativeDecodedImage?> Decode(uint box, ImageRegion? region) => SystemImageDecoder.TryDecodeHandleAsync(
                source, length, Path.GetFileName(path), default, box, box, region: region);

            // At full size and scaled down, as used between "fit" and 100%.
            foreach (uint box in new uint[] { 0, 700 })
            {
                NativeDecodedImage whole = Assert.IsType<NativeDecodedImage>(await Decode(box, null));
                foreach ((int x, int y) in new[] { (0, 0), (123, 77), (whole.Width - 200, whole.Height - 150) })
                {
                    var region = new ImageRegion(whole.Width, whole.Height, x, y, 200, 150);
                    NativeDecodedImage part = Assert.IsType<NativeDecodedImage>(await Decode(0, region));
                    Assert.Equal((200, 150, whole.OriginalWidth, whole.OriginalHeight),
                        (part.Width, part.Height, part.OriginalWidth, part.OriginalHeight));
                    int worst = 0;
                    for (int row = 0; row < 150; row++)
                        for (int column = 0; column < 200 * 4; column++)
                            worst = Math.Max(worst, Math.Abs(
                                part.Bgra[row * 200 * 4 + column] - whole.Bgra[((y + row) * whole.Width + x) * 4 + column]));
                    Assert.True(worst <= 1, $"box={box} at {x},{y}: difference {worst}");
                }
            }
            // A region for another size never reaches the codec.
            Assert.Null(await Decode(0, new ImageRegion(2400, 1600, 0, 0, 100, 100)));
            Assert.Null(await Decode(0, new ImageRegion(600, 600, 0, 0, 100, 100)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Host_publishes_the_newest_region_and_reports_refusals_without_ending_the_preview()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_region_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string photo = await CreateImageAsync(".jpg", 4000, 3000, 6);
        string vector = photo + ".svg";
        await File.WriteAllTextAsync(
            vector, "<svg xmlns='http://www.w3.org/2000/svg' width='4000' height='3000'/>", timeout.Token);
        using Process host = Process.Start(new ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        bool hostExited = false;
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.True(Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token)).ImageRegionSupported);
            // Read all the time, as RasterHostSupervisor does. The host holds its publish gate while it sends,
            // and an open or a close waits for that gate, so unread extras of an image would stop both sides.
            var received = Channel.CreateUnbounded<ControlMessage>();
            _ = ReadAllAsync();

            string svgId = "";
            string id = await OpenAsync(photo);
            var region = new ImageRegion(3000, 4000, 500, 700, 1600, 900);
            for (long generation = 1; generation <= 6; generation++)
            {
                await RequestAsync(id, generation, region with { X = (int)generation * 100 });
                PreviewSurface shown = Assert.IsType<PreviewSurface>(await NextReplyAsync());
                Assert.Equal((id, generation, 1600u, 900u, 0L),
                    (shown.RequestId, shown.RegionGeneration, shown.Width, shown.Height, shown.ImageGeneration));
                await channel.SendAsync(new PreviewImageRegionClose(id, generation), timeout.Token);
                // More generations than the host may keep at once, so release has to work.
                await Task.Delay(300, timeout.Token);
            }

            // Several requests in a row: older ones may finish or be dropped, the newest must arrive.
            for (long generation = 7; generation <= 9; generation++)
                await RequestAsync(id, generation, region with { Y = (int)generation * 100 });
            PreviewSurface newest;
            do newest = Assert.IsType<PreviewSurface>(await NextReplyAsync());
            while (newest.RegionGeneration != 9);

            await RequestAsync(id, 10, region with { X = 2900 });
            Assert.Equal(new PreviewImageRegionError(id, 10), await NextReplyAsync());
            await RequestAsync(id, 11, new ImageRegion(4000, 3000, 0, 0, 100, 100)); // Not the oriented size.
            Assert.Equal(new PreviewImageRegionError(id, 11), await NextReplyAsync());
            await RequestAsync(id, 11, region); // Generations never repeat.
            Assert.Equal(new PreviewImageRegionError(id, 11), await NextReplyAsync());
            string other = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await RequestAsync(other, 1, region);
            Assert.Equal(new PreviewImageRegionError(other, 1), await NextReplyAsync());

            // Copying decodes the whole photo and leaves the preview alone.
            string copyId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await channel.SendAsync(new PreviewImagePixelsOpen(copyId, id), timeout.Token);
            var copy = Assert.IsType<PreviewImagePixelsReady>(await NextReplyAsync());
            Assert.Equal((copyId, id, 3000, 4000), (copy.RequestId, copy.PreviewRequestId, copy.Width, copy.Height));
            using (SharedSectionView pixels = SharedSectionView.DuplicateAndMapReadOnly(
                host.SafeHandle, copy.SectionHandle, 3000 * 4000 * 4))
                Assert.Equal(255, pixels.Bytes[^1]);
            await channel.SendAsync(new PreviewImagePixelsClose(copyId), timeout.Token);
            await channel.SendAsync(new PreviewImagePixelsOpen(copyId, other), timeout.Token);
            Assert.Equal(copyId, Assert.IsType<PreviewError>(await NextReplyAsync()).RequestId);

            // So does reading its text, of which this photo has none.
            await channel.SendAsync(new PreviewImageTextOpen(copyId, id, new ImageRegion(3000, 4000, 0, 0, 600, 400), 0), timeout.Token);
            var read = Assert.IsType<PreviewImageTextReady>(await NextReplyAsync());
            Assert.Equal((copyId, id), (read.RequestId, read.PreviewRequestId));
            foreach (var refused in new PreviewImageTextOpen[]
            {
                new(copyId, other, new ImageRegion(3000, 4000, 0, 0, 600, 400), 0),
                new(copyId, id, new ImageRegion(3000, 4000, 2900, 0, 600, 400), 0),
                new(copyId, id, new ImageRegion(3000, 4000, 0, 0, 600, 400), 4),
                new(copyId, id, null!, 0),
            })
            {
                await channel.SendAsync(refused, timeout.Token);
                Assert.Equal(copyId, Assert.IsType<PreviewError>(await NextReplyAsync()).RequestId);
            }
            await channel.SendAsync(new PreviewClose(id), timeout.Token);

            // The native decoder has no partial decode; the App then asks for a larger whole image.
            svgId = await OpenAsync(vector);
            await RequestAsync(svgId, 1, new ImageRegion(4000, 3000, 0, 0, 100, 100));
            Assert.Equal(new PreviewImageRegionError(svgId, 1), await NextReplyAsync());
            await channel.SendAsync(new PreviewClose(svgId), timeout.Token);

            // A host that replaces a lost one gets the shown image without drawing it again, and the
            // very next message can already use it.
            string shownId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await SendOpenAsync(shownId, photo, "image", retainOnly: true);
            await RequestAsync(shownId, 1, region);
            PreviewSurface sharpened = Assert.IsType<PreviewSurface>(await NextReplyAsync(strict: true));
            Assert.Equal((shownId, 1L), (sharpened.RequestId, sharpened.RegionGeneration));
            await channel.SendAsync(new PreviewImagePixelsOpen(copyId, shownId), timeout.Token);
            Assert.Equal(3000, Assert.IsType<PreviewImagePixelsReady>(await NextReplyAsync(strict: true)).Width);
            await channel.SendAsync(new PreviewImagePixelsClose(copyId), timeout.Token);
            await channel.SendAsync(new PreviewImageRefresh(shownId, 1, false) { TargetWidth = 900, TargetHeight = 900 }, timeout.Token);
            Assert.Equal((1L, 900u), await NextReplyAsync(strict: true) is PreviewSurface refreshed
                ? (refreshed.ImageGeneration, refreshed.Height) : default);
            await channel.SendAsync(new PreviewClose(shownId), timeout.Token);
            await RequestAsync(shownId, 2, region);
            Assert.Equal(new PreviewImageRegionError(shownId, 2), await NextReplyAsync(strict: true));
            File.Delete(photo); // Closing released the file.

            // Only images can be kept this way.
            string refusedId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await SendOpenAsync(refusedId, vector, "pdf", retainOnly: true);
            Assert.Equal(refusedId, Assert.IsType<PreviewError>(await NextReplyAsync(strict: true)).RequestId);
            File.Delete(vector);
            Assert.False(host.HasExited);

            Task RequestAsync(string requestId, long generation, ImageRegion area)
                => channel.SendAsync(new PreviewImageRegionOpen(requestId, generation, false, area), timeout.Token);

            // Only reads: a release sent from here could wait for the host while it waits for a reader.
            async Task ReadAllAsync()
            {
                try
                {
                    while (await channel.ReceiveAsync(timeout.Token) is { } message)
                        received.Writer.TryWrite(message);
                    received.Writer.Complete();
                }
                catch (Exception exception)
                {
                    received.Writer.Complete(exception);
                }
            }

            async Task<ControlMessage> ReceiveAsync()
                => await received.Reader.WaitToReadAsync(timeout.Token) && received.Reader.TryRead(out ControlMessage? message)
                    ? message
                    : throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed during region test");

            async Task<ControlMessage> NextReplyAsync(bool strict = false)
            {
                while (true)
                {
                    ControlMessage message = await ReceiveAsync();
                    if (message is PreviewSurface surface)
                        await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                    // Extras of the previous image can still be on their way.
                    if (message is PreviewImageThumbnail { RequestId: var late } && late == svgId
                        || message is PreviewImageWaveform { RequestId: var later } && later == svgId)
                        continue;
                    if (strict || message is PreviewSurface { RegionGeneration: > 0 } or PreviewImageRegionError or PreviewImagePixelsReady or PreviewImageTextReady or PreviewError)
                        return message;
                }
            }

            async Task SendOpenAsync(string requestId, string path, string kind, bool retainOnly = false)
            {
                var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
                using (source.Handle)
                {
                    await channel.SendAsync(new PreviewOpenHandle(
                        requestId, WindowsHandleTransfer.DuplicateFileToProcess(source.Handle, host.SafeHandle),
                        source.Length, path,
                        new FileProbe(path, Path.GetExtension(path), []) { Kind = kind, Size = source.Length })
                    {
                        TargetWidth = 800,
                        TargetHeight = 600,
                        RetainOnly = retainOnly,
                    }, timeout.Token);
                }
            }

            async Task<string> OpenAsync(string path)
            {
                string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                await SendOpenAsync(requestId, path, "image");
                while (true)
                {
                    ControlMessage message = await ReceiveAsync();
                    if (message is PreviewSurface surface)
                        await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                    if (message is PreviewError error)
                        throw new Xunit.Sdk.XunitException(error.Message);
                    if (message is PreviewReady)
                        return requestId;
                }
            }
        }
        finally
        {
            try { hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host); }
            finally
            {
                foreach (string path in new[] { photo, vector })
                    try { File.Delete(path); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    internal static async Task<string> CreateImageAsync(string extension, int width, int height, ushort orientation = 1)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0, i = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++, i += 4)
            {
                pixels[i] = (byte)(x * 255 / width);
                pixels[i + 1] = (byte)(y * 255 / height);
                pixels[i + 2] = (byte)((x / 16 + y / 16) % 2 * 200);
                pixels[i + 3] = 255;
            }
        }
        using var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(
            extension == ".png" ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        if (orientation != 1)
        {
            await encoder.BitmapProperties.SetPropertiesAsync(new Dictionary<string, BitmapTypedValue>
            {
                ["System.Photo.Orientation"] = new(orientation, Windows.Foundation.PropertyType.UInt16),
            });
        }
        await encoder.FlushAsync();
        stream.Seek(0);
        string path = Path.Combine(Path.GetTempPath(), $"quicklook-next-region-{Guid.NewGuid():N}{extension}");
        await using FileStream file = File.Create(path);
        await stream.AsStreamForRead().CopyToAsync(file);
        return path;
    }
}
