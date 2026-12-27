using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ImagePrefetchControllerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ql-prefetch-").FullName;
    private readonly PreviewSession _session = new();
    private readonly Host _host = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly string[] _images;

    public ImagePrefetchControllerTests()
    {
        _images = [.. Enumerable.Range(0, 6).Select(index => Path.Combine(_folder, $"{index}.png"))];
        foreach (string image in _images)
            File.WriteAllBytes(image, [1, 2, 3]);
    }

    public void Dispose()
    {
        _session.CancelOperation();
        _lifetime.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task DecodesTheTravelDirectionFirst()
    {
        var controller = Create();
        await ShowAsync(controller, 2);
        Assert.Equal([_images[3], _images[1]], _host.TakeRequested());
        await ShowAsync(controller, 1);
        Assert.Equal([_images[0], _images[2]], _host.TakeRequested());
        await ShowAsync(controller, 4); // A jump keeps the last direction.
        Assert.Equal([_images[3], _images[5]], _host.TakeRequested());
        await ShowAsync(controller, 5);
        Assert.Equal([_images[0], _images[4]], _host.TakeRequested());
        Assert.All(_host.Sources, source => Assert.True(source.IsClosed));
    }

    [Fact]
    public async Task OnlyOneNeighborIsDecodedAtATimeAndNavigationDropsTheRest()
    {
        var controller = Create();
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.Reply = (_, token) => pending.Task.WaitAsync(token);
        Task first = ShowAsync(controller, 2);
        await WaitUntilAsync(() => _host.Sources.Count == 1);
        Assert.False(first.IsCompleted);
        _session.Begin(_images[3], PreviewNavigationSource.WindowNavigation);
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([_images[3]], _host.TakeRequested());

        // Being superseded says nothing about the file, so it is still worth another try.
        _host.Reply = (_, _) => Task.FromResult(true);
        await ShowAsync(controller, 2);
        Assert.Contains(_images[3], _host.TakeRequested());
    }

    [Fact]
    public async Task LateNeighborLookupIsDiscarded()
    {
        var lookup = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = Create(findNeighbor: (_, _) => lookup.Task);
        Task schedule = ShowAsync(controller, 2);
        _session.Begin(_images[4], PreviewNavigationSource.ExplorerSwitch);
        lookup.SetResult(_images[3]);
        await schedule.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(_host.TakeRequested());
    }

    [Fact]
    public async Task FileTheHostCouldNotPrefetchIsNotSentAgain()
    {
        var controller = Create();
        _host.Reply = (path, _) => Task.FromResult(path != _images[3]);
        await ShowAsync(controller, 2);
        Assert.Equal([_images[3], _images[1]], _host.TakeRequested());
        await ShowAsync(controller, 2);
        Assert.Equal([_images[1]], _host.TakeRequested());
    }

    [Fact]
    public async Task FileThatNoHostReceivedIsSentAgain()
    {
        var controller = Create();
        _host.Reply = (_, _) => throw new InvalidOperationException("RasterHost is unavailable.");
        await ShowAsync(controller, 2);
        Assert.Equal([_images[3], _images[1]], _host.TakeRequested());
        _host.Reply = (_, _) => Task.FromResult(true);
        await ShowAsync(controller, 2);
        Assert.Equal([_images[3], _images[1]], _host.TakeRequested());
    }

    [Fact]
    public async Task UnreadableNeighborDoesNotStopTheOtherOne()
    {
        var controller = Create();
        using (File.Open(_images[3], FileMode.Open, FileAccess.Write, FileShare.None))
            await ShowAsync(controller, 2);
        Assert.Equal([_images[1]], _host.TakeRequested());
        File.Delete(_images[1]);
        await ShowAsync(controller, 2);
        Assert.Equal([_images[3]], _host.TakeRequested());
    }

    [Fact]
    public async Task NothingRunsForAStaleRequestAnOldHostOrAfterShutdown()
    {
        var controller = Create();
        await ShowAsync(controller, 2);
        _host.TakeRequested();
        await controller.ScheduleAsync("other");
        _host.ImagePrefetchSupported = false;
        await ShowAsync(controller, 2);
        _host.ImagePrefetchSupported = true;
        _lifetime.Cancel();
        await ShowAsync(controller, 2);
        Assert.Empty(_host.TakeRequested());
    }

    [Fact]
    public async Task TwoImagesAreDecodedOnce()
    {
        var controller = Create(findNeighbor: (_, _) => Task.FromResult<string?>(_images[1]));
        await ShowAsync(controller, 0);
        Assert.Equal([_images[1]], _host.TakeRequested());
    }

    [Theory]
    [InlineData("image", false, false, true)]
    [InlineData("image", true, false, false)]
    [InlineData("image", true, true, true)]
    [InlineData("text", false, false, false)]
    public void OnlyStaticImagesArePreparedAndTheirFilesStayDeletable(
        string kind, bool animated, bool reducedMotion, bool expected)
    {
        var probe = new Probe(kind, animated);
        using PreparedPreviewInput? input = ImagePrefetchController.OpenNeighbor(probe, _images[0], reducedMotion);
        Assert.Equal(expected, input is not null);
        File.Delete(_images[0]);
        Assert.Null(ImagePrefetchController.OpenNeighbor(probe, Path.Combine(_folder, "missing.png"), reducedMotion));
    }

    [Fact]
    public void MessagesRoundTrip()
    {
        var request = new PreviewImagePrefetch("id", 5, 9, "a.png", new FileProbe("a.png", ".png", []) { Size = 9 })
        {
            TargetWidth = 640,
            TargetHeight = 480,
            HdrDisplayEnabled = true,
        };
        var decoded = Assert.IsType<PreviewImagePrefetch>(ProtocolJson.Deserialize(ProtocolJson.Serialize(request)));
        Assert.Equal(request with { Probe = decoded.Probe }, decoded);
        var ready = new PreviewImagePrefetchReady("id", true);
        Assert.Equal(ready, ProtocolJson.Deserialize(ProtocolJson.Serialize(ready)));
    }

    private ImagePrefetchController Create(Func<int, CancellationToken, Task<string?>>? findNeighbor = null)
    {
        var probe = new Probe("image", animated: false);
        return new(
            _session, _lifetime.Token, _host,
            findNeighbor ?? ((delta, _) => Task.FromResult(
                ImageFilmstripPlanner.GetRelativePath(_images, _session.CurrentPath!, delta))),
            path => Task.Run(() => ImagePrefetchController.OpenNeighbor(probe, path, reducedMotion: false)),
            () => (800, 600));
    }

    private Task ShowAsync(ImagePrefetchController controller, int index)
    {
        _session.Begin(_images[index], PreviewNavigationSource.WindowNavigation);
        _session.CommitPath(_images[index]);
        string requestId = Guid.NewGuid().ToString("n");
        _session.SetRequestId(requestId);
        return controller.ScheduleAsync(requestId);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class Host : IImagePrefetchHost
    {
        private readonly List<string> _requested = [];

        public bool ImagePrefetchSupported { get; set; } = true;
        public List<SafeFileHandle> Sources { get; } = [];
        public Func<string, CancellationToken, Task<bool>> Reply { get; set; } = (_, _) => Task.FromResult(true);

        public string[] TakeRequested()
        {
            string[] requested = [.. _requested];
            _requested.Clear();
            return requested;
        }

        public async Task<bool> PrefetchImageAsync(
            string path, FileProbe probe, SafeFileHandle source,
            uint targetWidth, uint targetHeight, CancellationToken cancellationToken)
        {
            using (source)
            {
                Assert.Equal((800u, 600u), (targetWidth, targetHeight));
                Assert.False(source.IsClosed);
                _requested.Add(path);
                Sources.Add(source);
                return await Reply(path, cancellationToken);
            }
        }
    }

    private sealed class Probe(string kind, bool animated) : IPreviewFileProbe
    {
        public bool SupportsHandleProbe => true;
        public FileProbe? ProbeFile(string path) => throw new InvalidOperationException("A prefetch has no path fallback.");
        public FileProbe? ProbeFileHandle(SafeFileHandle sourceHandle, long expectedLength, string logicalPath)
            => new(logicalPath, Path.GetExtension(logicalPath), [])
            {
                Kind = kind,
                Size = expectedLength,
                IsAnimated = animated,
            };
    }
}
