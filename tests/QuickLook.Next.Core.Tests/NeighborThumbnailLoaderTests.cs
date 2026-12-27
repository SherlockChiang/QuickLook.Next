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
        _host.Reply = _ => Task.FromResult<NativeRasterImage?>(null);
        Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        _host.Reply = _ => Task.FromResult<NativeRasterImage?>(Image);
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
        _host.Reply = _ => Task.FromResult<NativeRasterImage?>(Image);
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
    }

    [Fact]
    public async Task FileThatNoHostReceivedIsTriedAgain()
    {
        _host.Reply = _ => throw new InvalidOperationException("RasterHost is unavailable.");
        Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        _host.Reply = _ => Task.FromResult<NativeRasterImage?>(Image);
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        Assert.All(_host.Sources, source => Assert.True(source.IsClosed));
    }

    [Fact]
    public async Task FileInUseIsTriedAgain()
    {
        _host.Reply = _ => Task.FromResult<NativeRasterImage?>(Image);
        using (File.Open(_path, FileMode.Open, FileAccess.Write, FileShare.None))
            Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
    }

    [Fact]
    public async Task CloudFilesAndOldHostsAreLeftAlone()
    {
        _host.Reply = _ => Task.FromResult<NativeRasterImage?>(Image);
        Assert.Null(await _loader.LoadAsync(Snapshot(1) with { IsLocal = false }, CancellationToken.None));
        _host.NeighborThumbnailSupported = false;
        Assert.Null(await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
        Assert.Equal(0, _opened);
        _host.NeighborThumbnailSupported = true;
        Assert.Same(Image, await _loader.LoadAsync(Snapshot(1), CancellationToken.None));
    }

    [Fact]
    public void MessagesRoundTrip()
    {
        var request = new PreviewNeighborThumbnail("id", 5, 9, "a.png", new FileProbe("a.png", ".png", []) { Size = 9 });
        var parsed = Assert.IsType<PreviewNeighborThumbnail>(ProtocolJson.Deserialize(ProtocolJson.Serialize(request)));
        Assert.Equal(request with { Probe = parsed.Probe }, parsed);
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
        public Func<CancellationToken, Task<NativeRasterImage?>> Reply { get; set; } = _ => Task.FromResult<NativeRasterImage?>(null);

        public async Task<NativeRasterImage?> MakeThumbnailAsync(
            string path, FileProbe probe, SafeFileHandle source, CancellationToken cancellationToken)
        {
            using (source)
            {
                Assert.False(source.IsClosed);
                Sources.Add(source);
                return await Reply(cancellationToken);
            }
        }
    }
}
