using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class NeighborThumbnailLoaderTests : IDisposable
{
    private static readonly NativeRasterImage Image = new(new byte[4], 1, 1);
    private readonly string _path = Path.GetTempFileName();
    private readonly Host _host = new();
    private readonly NeighborThumbnailLoader _loader;
    private int _opened;

    public NeighborThumbnailLoaderTests()
        => _loader = new NeighborThumbnailLoader(_host, path =>
        {
            _opened++;
            var source = WindowsHandleTransfer.OpenReadOnlyFile(path);
            return Task.FromResult<PreparedPreviewInput?>(new PreparedPreviewInput(
                path, new FileProbe(path, ".png", []) { Kind = "image" }, source.Handle, source.Length, "test"));
        });

    public void Dispose() => File.Delete(_path);

    [Fact]
    public async Task FileWithoutThumbnailIsNotSentAgainUntilItChanges()
    {
        _host.Reply = _ => Task.FromResult<NeighborThumbnail?>(null);
        Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        _host.Reply = _ => Task.FromResult<NeighborThumbnail?>(new(Image));
        Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        Assert.Equal(1, _opened);
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(2), CancellationToken.None));
        // The thumbnail cache may evict it later.
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(2), CancellationToken.None));
        Assert.All(_host.Sources, source => Assert.True(source.IsClosed));
    }

    [Fact]
    public async Task LeavingTheImageSaysNothingAboutTheFile()
    {
        using var left = new CancellationTokenSource();
        _host.Reply = async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        };
        Task<NativeRasterImage?> load = _loader.LoadAsync(Snapshot(1), left.Token);
        left.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.WaitAsync(TimeSpan.FromSeconds(10)));
        _host.Reply = _ => Task.FromResult<NeighborThumbnail?>(new(Image));
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
    }

    [Fact]
    public async Task FileThatNoHostReceivedIsTriedAgain()
    {
        _host.Reply = _ => throw new InvalidOperationException("RasterHost is unavailable.");
        Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        _host.Reply = _ => Task.FromResult<NeighborThumbnail?>(new(Image));
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        Assert.All(_host.Sources, source => Assert.True(source.IsClosed));
    }

    [Fact]
    public async Task FileInUseIsTriedAgain()
    {
        _host.Reply = _ => Task.FromResult<NeighborThumbnail?>(new(Image));
        using (File.Open(_path, FileMode.Open, FileAccess.Write, FileShare.None))
            Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
    }

    [Fact]
    public async Task CloudFilesAndOldHostsAreLeftAlone()
    {
        _host.Reply = _ => Task.FromResult<NeighborThumbnail?>(new(Image));
        Assert.Null(await _loader.LoadAsync(Snapshot(1) with { IsLocal = false }, CancellationToken.None));
        _host.NeighborThumbnailSupported = false;
        Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        Assert.Equal(0, _opened);
        _host.NeighborThumbnailSupported = true;
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
    }

    [Fact]
    public async Task HostGetsOneFileAtATimeAndEverySizeHasItsOwnResult()
    {
        var first = new TaskCompletionSource<NeighborThumbnail?>();
        _host.Reply = _ => first.Task;
        Task<NativeRasterImage?> strip = _loader.LoadAsync(Snapshot(1), CancellationToken.None);
        Task<NeighborThumbnail?> tile = _loader.LoadAsync(Snapshot(1), PreviewImageThumbnail.TileEdge, CancellationToken.None);
        await Task.Yield();
        Assert.Single(_host.Sources);
        _host.Reply = _ => Task.FromResult<NeighborThumbnail?>(new(Image, 40, 30));
        // The strip has no thumbnail of this file. That says nothing about a larger one.
        first.SetResult(null);
        Assert.Null(await strip);
        Assert.Equal(new NeighborThumbnail(Image, 40, 30), await tile);
        Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
    }

    [Fact]
    public async Task WaitingFileCanBeCanceledWithoutBeingForgotten()
    {
        var first = new TaskCompletionSource<NeighborThumbnail?>();
        _host.Reply = _ => first.Task;
        Task<NativeRasterImage?> running = _loader.LoadAsync(Snapshot(1), CancellationToken.None);
        using var left = new CancellationTokenSource();
        Task<NativeRasterImage?> waiting = _loader.LoadAsync(Snapshot(2), left.Token);
        left.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        first.SetResult(new(Image));
        Assert.Same(Image, await running);
        _host.Reply = _ => Task.FromResult<NeighborThumbnail?>(new(Image));
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(2), CancellationToken.None));
    }

    [Theory]
    [InlineData(256, 256, 1, 40, 30, true, 40)]  // picture and size
    [InlineData(256, 256, 1, 0, 0, true, 0)]     // page of a PDF
    [InlineData(96, 256, 1, 40, 30, false, 0)]   // more than was asked for
    [InlineData(0, 0, 0, 40, 30, true, 40)]      // only the size
    [InlineData(0, 0, 0, 40, -1, false, 0)]
    [InlineData(0, 0, 0, int.MaxValue, 30, false, 0)]
    [InlineData(256, 0, 0, 40, 30, false, 0)]
    public void ReplyIsChecked(int asked, int width, int height, int sourceWidth, int sourceHeight, bool usable, int shownWidth)
    {
        var sent = width == 0 ? null : new PreviewImageThumbnail("id", width, height, new byte[width * height * 4]);
        var reply = NeighborThumbnail.From(
            new PreviewNeighborThumbnailReady("id", sent) { SourceWidth = sourceWidth, SourceHeight = sourceHeight }, asked);
        Assert.Equal(usable, reply is not null);
        Assert.Equal(shownWidth, reply?.SourceWidth ?? 0);
        Assert.Equal(usable && asked > 0, reply?.Picture is not null);
    }

    [Fact]
    public void MessagesRoundTrip()
    {
        var request = new PreviewNeighborThumbnail("id", 5, 9, "a.png", new FileProbe("a.png", ".png", []) { Size = 9 });
        var parsed = Assert.IsType<PreviewNeighborThumbnail>(ProtocolJson.Deserialize(ProtocolJson.Serialize(request)));
        Assert.Equal(request with { Probe = parsed.Probe }, parsed);
        Assert.Equal(PreviewImageThumbnail.MaxEdge, parsed.Edge);
        var none = new PreviewNeighborThumbnailReady("id", null);
        Assert.Equal(none, ProtocolJson.Deserialize(ProtocolJson.Serialize(none)));
        var ready = new PreviewNeighborThumbnailReady("id", new PreviewImageThumbnail("id", 1, 1, [1, 2, 3, 4]));
        var received = Assert.IsType<PreviewNeighborThumbnailReady>(ProtocolJson.Deserialize(ProtocolJson.Serialize(ready)));
        Assert.True(received.Thumbnail!.HasValidPixels());
        Assert.Equal([1, 2, 3, 4], received.Thumbnail.Bgra);
    }

    private ThumbnailFileSnapshot Snapshot(long modified) => new(_path, modified, 0, IsLocal: true);

    private sealed class Host : INeighborThumbnailHost
    {
        public bool NeighborThumbnailSupported { get; set; } = true;
        public List<SafeFileHandle> Sources { get; } = [];
        public Func<CancellationToken, Task<NeighborThumbnail?>> Reply { get; set; } = _ => Task.FromResult<NeighborThumbnail?>(null);

        public int Running { get; private set; }

        public async Task<NeighborThumbnail?> MakeThumbnailAsync(
            string path, FileProbe probe, SafeFileHandle source, int edge, CancellationToken cancellationToken)
        {
            using (source)
            {
                Assert.False(source.IsClosed);
                Sources.Add(source);
                Assert.Equal(1, ++Running);
                try { return await Reply(cancellationToken); }
                finally { Running--; }
            }
        }
    }
}
