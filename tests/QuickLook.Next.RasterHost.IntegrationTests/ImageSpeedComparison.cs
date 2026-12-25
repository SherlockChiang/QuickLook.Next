using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

/// <summary>
/// Times the same generated images in one or two RasterHost builds. It runs only through
/// tools/compare-image-speed.ps1. The builds take turns, so other load on the computer affects both.
/// </summary>
public sealed class ImageSpeedComparison
{
    private const int WarmUpRounds = 1;
    private const uint BoxWidth = 1300;
    private const uint BoxHeight = 838;

    private sealed record Picture(string Name, string Path);
    private sealed record Sample(string Host, string Picture, string Action, double Milliseconds);

    [Fact]
    public async Task Measure()
    {
        if (Environment.GetEnvironmentVariable("QL_IMAGE_SPEED_REPORT") is not { Length: > 0 } report)
            return;
        string[] hosts = Environment.GetEnvironmentVariable("QL_IMAGE_SPEED_HOSTS")!.Split('|');
        int rounds = int.Parse(Environment.GetEnvironmentVariable("QL_IMAGE_SPEED_ROUNDS")!) + WarmUpRounds;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        string directory = Directory.CreateTempSubdirectory("quicklook-next-image-speed-").FullName;
        var running = new List<Host>();
        var samples = new List<Sample>();
        try
        {
            List<Picture> pictures = await CreatePicturesAsync(directory);
            for (int i = 0; i < hosts.Length; i++)
                running.Add(await Host.StartAsync(i == 0 ? "current" : "reference", hosts[i], timeout.Token));
            for (int round = 0; round < rounds; round++)
            {
                foreach (Picture picture in pictures)
                {
                    // Neither build always goes first.
                    foreach (Host host in round % 2 == 0 ? running : Enumerable.Reverse(running))
                    {
                        foreach ((string action, double milliseconds) in await host.MeasureAsync(picture.Path, timeout.Token))
                        {
                            if (round >= WarmUpRounds)
                                samples.Add(new(host.Name, picture.Name, action, Math.Round(milliseconds, 1)));
                        }
                    }
                }
            }
            foreach (Host host in running)
                await host.StopAsync();
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(samples), timeout.Token);
        }
        finally
        {
            foreach (Host host in running)
                await host.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Fixed content with photo-like detail. Changing it makes older reports incomparable.</summary>
    private static async Task<List<Picture>> CreatePicturesAsync(string directory)
    {
        var pictures = new List<Picture>();
        await AddAsync("photo 12 MP", ".jpg", 4000, 3000);
        await AddAsync("photo 12 MP, sideways", ".jpg", 4000, 3000, 6);
        await AddAsync("photo 48 MP", ".jpg", 8064, 6048);
        await AddAsync("screenshot 1440p", ".png", 2560, 1440, noise: 0);
        await AddAsync("long screenshot", ".png", 1200, 12000, noise: 0);
        string raw = Path.Combine(directory, "raw.nef");
        await File.WriteAllBytesAsync(
            raw, CameraRawPreviewTests.Wrap(await File.ReadAllBytesAsync(pictures[0].Path), orientation: 1));
        pictures.Add(new("RAW, 12 MP preview", raw));
        return pictures;

        async Task AddAsync(string name, string extension, int width, int height, ushort orientation = 1, int noise = 24)
        {
            var random = new Random(20261224);
            var pixels = new byte[width * height * 4];
            if (noise > 0)
                random.NextBytes(pixels);
            for (int y = 0, i = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++, i += 4)
                {
                    int block = (x / 37 + y / 23) % 5 * 30;
                    pixels[i] = (byte)(x * 100 / width + block + pixels[i] * noise / 256);
                    pixels[i + 1] = (byte)(y * 100 / height + block + pixels[i + 1] * noise / 256);
                    pixels[i + 2] = (byte)(60 + block + pixels[i + 2] * noise / 256);
                    pixels[i + 3] = 255;
                }
            }
            using var stream = new InMemoryRandomAccessStream();
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(
                extension == ".png" ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
            if (orientation != 1)
            {
                await encoder.BitmapProperties.SetPropertiesAsync(new Dictionary<string, BitmapTypedValue>
                {
                    ["System.Photo.Orientation"] = new(orientation, Windows.Foundation.PropertyType.UInt16),
                });
            }
            await encoder.FlushAsync();
            stream.Seek(0);
            string path = Path.Combine(directory, $"{pictures.Count}{extension}");
            await using (FileStream file = File.Create(path))
                await stream.AsStreamForRead().CopyToAsync(file);
            pictures.Add(new(name, path));
        }
    }

    private sealed class Host(string name, NamedPipeServerStream pipe, PipeChannel channel, Process process) : IAsyncDisposable
    {
        private readonly Channel<ControlMessage> _received = Channel.CreateUnbounded<ControlMessage>();
        private HostReady _ready = new(0);
        private Task _pump = Task.CompletedTask;
        private bool _stopped;

        public string Name { get; } = name;

        public static async Task<Host> StartAsync(string name, string executable, CancellationToken token)
        {
            string pipeName = $"quicklook_next_image_speed_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
            string sessionToken = RandomNumberGenerator.GetHexString(32);
            var pipe = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            Process process = Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--pipe", pipeName, "--session-token", sessionToken },
            }) ?? throw new InvalidOperationException("RasterHost did not start");
            await pipe.WaitForConnectionAsync(token);
            var host = new Host(name, pipe, new PipeChannel(pipe), process);
            host._pump = host.PumpAsync();
            await host.SendAsync(new Hello(Environment.ProcessId, sessionToken), token);
            host._ready = Assert.IsType<HostReady>(await host.ReceiveAsync(token));
            return host;
        }

        /// <summary>
        /// Time until the picture can be shown when opened directly, when its neighbor was open
        /// before, and when zoomed to 100%. A build that lacks one of these omits it.
        /// </summary>
        public async Task<List<(string Action, double Milliseconds)>> MeasureAsync(string path, CancellationToken token)
        {
            var results = new List<(string, double)>();
            long started = Stopwatch.GetTimestamp();
            string id = await OpenAsync(path, token);
            if (await UntilAsync<PreviewSurface>(token) is null)
                return results;
            results.Add(("open", Elapsed(started)));
            await UntilAsync<PreviewReady>(token);
            await CloseAsync(id, token);

            if (_ready.ImagePrefetchSupported)
                await PrefetchAsync(path, token);
            started = Stopwatch.GetTimestamp();
            id = await OpenAsync(path, token);
            if (await UntilAsync<PreviewSurface>(token) is null)
                return results;
            if (_ready.ImagePrefetchSupported)
                results.Add(("switch to neighbor", Elapsed(started)));

            // Last, because a build without it would otherwise start the other steps from a different state.
            if (await UntilAsync<PreviewReady>(token) is { SourceWidth: > 0, SourceHeight: > 0 } ready
                && _ready.ImageRegionSupported)
            {
                int width = Math.Min((int)BoxWidth, ready.SourceWidth), height = Math.Min((int)BoxHeight, ready.SourceHeight);
                started = Stopwatch.GetTimestamp();
                await SendAsync(new PreviewImageRegionOpen(id, 1, false, new ImageRegion(
                    ready.SourceWidth, ready.SourceHeight,
                    (ready.SourceWidth - width) / 2, (ready.SourceHeight - height) / 2, width, height)), token);
                if (await UntilAsync<PreviewSurface>(token) is { RegionGeneration: 1 })
                    results.Add(("zoom to 100%", Elapsed(started)));
            }
            await CloseAsync(id, token);
            return results;
        }

        private async Task PrefetchAsync(string path, CancellationToken token)
        {
            var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
            using (source.Handle)
            {
                await SendAsync(new PreviewImagePrefetch(
                    NewId(), WindowsHandleTransfer.DuplicateFileToProcess(source.Handle, process.SafeHandle),
                    source.Length, path, Probe(path, source.Length))
                { TargetWidth = BoxWidth, TargetHeight = BoxHeight }, token);
            }
            await UntilAsync<PreviewImagePrefetchReady>(token);
        }

        private async Task<string> OpenAsync(string path, CancellationToken token)
        {
            string id = NewId();
            var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
            using (source.Handle)
            {
                await SendAsync(new PreviewOpenHandle(
                    id, WindowsHandleTransfer.DuplicateFileToProcess(source.Handle, process.SafeHandle),
                    source.Length, path, Probe(path, source.Length))
                { TargetWidth = BoxWidth, TargetHeight = BoxHeight }, token);
            }
            return id;
        }

        private async Task CloseAsync(string id, CancellationToken token)
        {
            await SendAsync(new PreviewClose(id), token);
            // Let optional work of the closed preview end before the next measurement.
            await Task.Delay(100, token);
        }

        /// <summary>The next message of one kind. Null means the build refused the request.</summary>
        private async Task<T?> UntilAsync<T>(CancellationToken token) where T : ControlMessage
        {
            while (true)
            {
                ControlMessage message = await ReceiveAsync(token);
                if (message is PreviewSurface surface)
                    await SendAsync(new PreviewSurfaceRelease(surface.TransferId), token);
                if (message is T expected)
                    return expected;
                if (message is PreviewError or PreviewImageRegionError)
                    return null;
            }
        }

        private Task SendAsync(ControlMessage message, CancellationToken token) => channel.SendAsync(message, token);

        private async Task<ControlMessage> ReceiveAsync(CancellationToken token)
            => await _received.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(15), token);

        // Always read. A host that waits for its optional results to be taken stops taking requests.
        private async Task PumpAsync()
        {
            Exception? failure = null;
            try
            {
                while (await channel.ReceiveAsync() is { } message)
                    _received.Writer.TryWrite(message);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            _received.Writer.TryComplete(failure);
        }

        private static double Elapsed(long started) => Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        private static string NewId() => RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
        private static FileProbe Probe(string path, long length)
            => new(path, Path.GetExtension(path), []) { Kind = "image", Size = length };

        public async Task StopAsync()
        {
            _stopped = true;
            bool exited = await RasterHostProcessTestHelper.CompleteAsync(pipe, process);
            await _pump;
            RasterHostProcessTestHelper.AssertCleanExit(process, exited);
        }

        public async ValueTask DisposeAsync()
        {
            // After a failed measurement only clean up, so the first error stays visible.
            if (!_stopped)
            {
                await RasterHostProcessTestHelper.CompleteAsync(pipe, process);
                await _pump;
            }
            channel.Dispose();
            process.Dispose();
        }
    }
}
