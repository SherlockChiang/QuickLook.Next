using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ImageDetailTests
{
    private static ImageDetailView View(
        double scale = 1, double left = 0.4, double top = 0.4, double width = 0.2, double height = 0.2,
        int sourceWidth = 6000, int sourceHeight = 4000, uint surfaceWidth = 1000)
        => new(sourceWidth, sourceHeight, surfaceWidth, scale, left, top, left + width, top + height);

    [Fact]
    public void Region_is_wanted_only_when_a_large_image_is_stretched()
    {
        Assert.True(ImageDetailPolicy.IsNeeded(View()));
        Assert.False(ImageDetailPolicy.IsNeeded(View(scale: 0.17)));
        // Four megapixels fit in one whole-image surface, which the larger decode already provides.
        Assert.False(ImageDetailPolicy.IsNeeded(View(sourceWidth: 2000, sourceHeight: 2000)));
        Assert.False(ImageDetailPolicy.IsNeeded(View(width: 0)));
        Assert.False(ImageDetailPolicy.IsNeeded(View(sourceWidth: 0)));
        Assert.Null(ImageDetailPolicy.Plan(View(scale: 0.17)));
    }

    [Fact]
    public void One_hundred_percent_decodes_source_pixels_one_to_one_with_a_panning_margin()
    {
        ImageDetailView view = View();
        ImageRegion region = Assert.IsType<ImageRegion>(ImageDetailPolicy.Plan(view));
        Assert.Equal((6000, 4000), (region.ScaledWidth, region.ScaledHeight));
        Assert.True(region.X <= 2400 - 299 && region.X + region.Width >= 3600 + 299, region.ToString());
        Assert.True(region.Matches(6000, 4000));
        Assert.True(ImageDetailPolicy.Covers(region, view));
        Assert.True(ImageDetailPolicy.Covers(region, view with { Left = 0.36, Right = 0.56 }));
        Assert.False(ImageDetailPolicy.Covers(region, view with { Left = 0.1, Right = 0.3 }));
        // Zooming in further cannot add pixels that the source does not have.
        Assert.True(ImageDetailPolicy.Covers(region, view with { Scale = 4 }));
        ImageRegion half = Assert.IsType<ImageRegion>(ImageDetailPolicy.Plan(View(scale: 0.5)));
        Assert.Equal((3000, 2000), (half.ScaledWidth, half.ScaledHeight));
        Assert.False(ImageDetailPolicy.Covers(half, view));
    }

    [Theory]
    [InlineData(6000, 4000, 1.0, 0, 0, 1, 1)]
    [InlineData(30_000, 20_000, 1.0, 0, 0, 1, 1)]
    [InlineData(1080, 200_000, 1.0, 0, 0.99, 1, 0.01)]
    [InlineData(200_000, 300, 1.0, 0, 0, 1, 1)]
    [InlineData(12_000, 9000, 1.0, 0.68, 0.76, 0.32, 0.24)]
    [InlineData(8001, 5999, 0.7313, 0.333, 0.111, 0.3337, 0.4441)]
    public void Regions_stay_inside_the_image_and_the_budget(
        int width, int height, double scale, double left, double top, double visibleWidth, double visibleHeight)
    {
        ImageDetailView view = View(scale, left, top, visibleWidth, visibleHeight, width, height, surfaceWidth: 100);
        foreach (long budget in new[] { ImageRegion.MaxPixels, ImageRegion.MaxPixels / 2 })
        {
            ImageRegion region = Assert.IsType<ImageRegion>(ImageDetailPolicy.Plan(view, budget));
            Assert.True(region.Matches(width, height), region.ToString());
            Assert.True((long)region.Width * region.Height <= budget, region.ToString());
            Assert.True(ImageDetailPolicy.ContainsView(region, view), region.ToString());
        }
    }

    [Fact]
    public void Malformed_regions_are_rejected()
    {
        var region = new ImageRegion(6000, 4000, 100, 100, 1000, 1000);
        Assert.True(region.Matches(6000, 4000));
        Assert.False(region.Matches(5000, 4000));
        Assert.False(region.Matches(0, 0));
        Assert.False((region with { ScaledHeight = 2000 }).Matches(6000, 4000));
        Assert.False((region with { X = -1 }).IsValid());
        Assert.False((region with { X = 5001 }).IsValid());
        Assert.False((region with { X = int.MaxValue }).IsValid());
        Assert.False((region with { Width = 0 }).IsValid());
        Assert.False((region with { Width = 8193, ScaledWidth = 9000 }).IsValid());
        Assert.False(new ImageRegion(8192, 8192, 0, 0, 8192, 8192).IsValid());

        var open = new PreviewImageRegionOpen("request", 4, true, region);
        Assert.Equal(open, ProtocolJson.Deserialize(ProtocolJson.Serialize(open)));
        var close = new PreviewImageRegionClose("request", 4);
        Assert.Equal(close, ProtocolJson.Deserialize(ProtocolJson.Serialize(close)));
        var error = new PreviewImageRegionError("request", 4);
        Assert.Equal(error, ProtocolJson.Deserialize(ProtocolJson.Serialize(error)));
    }

    [Fact]
    public async Task Newest_view_wins_and_every_discarded_region_is_released()
    {
        var f = new Fixture();
        await f.Controller.ScheduleAsync();
        PreviewImageRegionOpen first = Assert.Single(f.Host.Opened);
        await f.Controller.ScheduleAsync(); // Same view: the running request already covers it.
        Assert.Single(f.Host.Opened);

        f.Target.DetailView = View(left: 0.0);
        await f.Controller.ScheduleAsync();
        Assert.Equal(2, f.Host.Opened.Count);
        Assert.Equal([first.RegionGeneration], f.Host.Closed);

        f.Receive(first); // Late.
        Assert.Null(f.Target.Region);
        Assert.Equal([101], f.ClosedHandles);
        PreviewImageRegionOpen second = f.Host.Opened[1];
        f.Receive(second);
        Assert.Equal(second.Region, f.Target.Region);

        // Panning elsewhere and straight back keeps the shown region and drops the request.
        f.Target.DetailView = View(left: 0.8);
        await f.Controller.ScheduleAsync();
        f.Target.DetailView = View(left: 0.0);
        await f.Controller.ScheduleAsync();
        Assert.Contains(3, f.Host.Closed);
        Assert.Equal(second.Region, f.Target.Region);

        // Zooming out needs no overlay.
        f.Target.DetailView = View(scale: 0.17);
        await f.Controller.ScheduleAsync();
        Assert.Null(f.Target.Region);
        Assert.Contains(second.RegionGeneration, f.Host.Closed);
        Assert.False(f.Controller.Handles("image"));
    }

    [Fact]
    public async Task Failure_falls_back_once_for_this_image_only()
    {
        var f = new Fixture();
        int fallbacks = 0;
        f.Controller.Unavailable += () => fallbacks++;
        await f.Controller.ScheduleAsync();
        f.Controller.OnFailed(new PreviewImageRegionError("image", 99));
        Assert.Equal(0, fallbacks);
        Assert.True(f.Controller.Handles("image"));
        f.Controller.OnFailed(new PreviewImageRegionError("image", 1));
        Assert.Equal(1, fallbacks);
        Assert.False(f.Controller.Handles("image"));
        await f.Controller.ScheduleAsync();
        Assert.Single(f.Host.Opened);

        f.Session.SetRequestId("next");
        Assert.True(f.Controller.Handles("next"));
        await f.Controller.ScheduleAsync();
        Assert.Equal("next", f.Host.Opened[1].RequestId);
    }

    [Fact]
    public async Task Send_failure_releases_the_request_and_falls_back_once()
    {
        var f = new Fixture();
        int fallbacks = 0;
        f.Controller.Unavailable += () => fallbacks++;
        f.Host.Send = _ => throw new IOException("Failed to send");
        await f.Controller.ScheduleAsync();
        await f.Controller.ScheduleAsync();
        Assert.Single(f.Host.Opened);
        Assert.Equal([1L], f.Host.Closed);
        Assert.Equal(1, fallbacks);
        Assert.False(f.Controller.Handles("image"));
    }

    [Fact]
    public async Task Repeated_view_preserves_send_and_late_failure_cannot_cancel_replacement()
    {
        var f = new Fixture();
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Host.Send = token =>
        {
            started.SetResult(token);
            return sending.Task;
        };
        Task first = f.Controller.ScheduleAsync();
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await f.Controller.ScheduleAsync();
        Assert.False(token.IsCancellationRequested);
        f.Host.Send = null;
        f.Target.DetailView = View(left: 0);
        await f.Controller.ScheduleAsync();
        sending.SetException(new IOException("Late failure"));
        await first;
        Assert.Equal([1L], f.Host.Closed);
        f.Receive(f.Host.Opened[1]);
        Assert.NotNull(f.Target.Region);
        Assert.True(f.Controller.Handles("image"));
    }

    [Fact]
    public async Task Cancellation_during_send_releases_without_fallback()
    {
        var f = new Fixture();
        f.Session.Begin("file", PreviewNavigationSource.ExplorerOpen);
        f.Session.SetRequestId("image");
        int fallbacks = 0;
        f.Controller.Unavailable += () => fallbacks++;
        f.Host.Send = token =>
        {
            f.Session.CancelOperation();
            return Task.FromCanceled(token);
        };
        await f.Controller.ScheduleAsync();
        Assert.Equal([1L], f.Host.Closed);
        Assert.Equal(0, fallbacks);
    }

    [Fact]
    public async Task Closing_replacing_or_losing_the_surface_releases_everything()
    {
        var f = new Fixture();
        await f.Controller.ScheduleAsync();
        f.Receive(f.Host.Opened[0]);
        Assert.NotNull(f.Target.Region);

        // An HDR change replaces the whole image, so the old overlay goes and a new one is requested.
        await f.Controller.OnImageReplacedAsync();
        Assert.Null(f.Target.Region);
        Assert.Contains(1, f.Host.Closed);
        f.Target.Reject = true;
        f.Receive(f.Host.Opened[1]);
        Assert.Contains(2, f.Host.Closed);
        Assert.False(f.Controller.Handles("image"));
        f.Target.Reject = false;
        f.Session.SetRequestId("replacement");

        Task pending = f.Controller.ScheduleAsync();
        f.Controller.Clear();
        await pending;
        Assert.Equal(2, f.Host.Opened.Count);

        await f.Controller.ScheduleAsync();
        PreviewImageRegionOpen last = f.Host.Opened[2];
        f.Session.SetRequestId("other");
        f.Receive(last);
        Assert.Null(f.Target.Region);
        f.Host.ImageRegionSupported = false;
        Assert.False(f.Controller.Handles("other"));
    }

    [Fact]
    public async Task New_host_gets_the_lost_request_again_and_keeps_the_shown_region()
    {
        var f = new Fixture();
        await f.Controller.ScheduleAsync();
        f.Receive(f.Host.Opened[0]);
        ImageRegion? shown = f.Target.Region;

        // Nothing is missing on screen, so nothing is asked again.
        await f.Controller.OnHostReplacedAsync("image");
        Assert.Single(f.Host.Opened);
        Assert.Equal(shown, f.Target.Region);

        // The host ends before it answers. Without a reset this view would count as requested forever.
        f.Target.DetailView = View(left: 0);
        await f.Controller.ScheduleAsync();
        await f.Controller.ScheduleAsync();
        Assert.Equal(2, f.Host.Opened.Count);
        await f.Controller.OnHostReplacedAsync("other");
        Assert.Equal(2, f.Host.Opened.Count);
        await f.Controller.OnHostReplacedAsync("image");
        Assert.Equal(3, f.Host.Opened.Count);
        Assert.Equal(f.Host.Opened[1].Region, f.Host.Opened[2].Region);
        Assert.Equal(shown, f.Target.Region);

        // A late answer to the lost request changes nothing.
        f.Controller.OnFailed(new PreviewImageRegionError("image", f.Host.Opened[1].RegionGeneration));
        f.Receive(f.Host.Opened[1]);
        Assert.Equal(shown, f.Target.Region);
        Assert.True(f.Controller.Handles("image"));
        f.Receive(f.Host.Opened[2]);
        Assert.Equal(f.Host.Opened[2].Region, f.Target.Region);
    }

    [Fact]
    public async Task Failure_without_a_host_does_not_outlive_the_restart()
    {
        var f = new Fixture();
        f.Host.Send = _ => throw new IOException("Pipe is broken");
        await f.Controller.ScheduleAsync();
        Assert.False(f.Controller.Handles("image"));

        f.Host.Send = null;
        await f.Controller.OnHostReplacedAsync("image");
        f.Receive(f.Host.Opened[1]);
        Assert.NotNull(f.Target.Region);

        // The next file is already open when the news about the last one arrives.
        f.Session.SetRequestId("next");
        await f.Controller.OnHostReplacedAsync("image");
        Assert.Equal(2, f.Host.Opened.Count);
    }

    private sealed class Fixture
    {
        public PreviewSession Session { get; } = new();
        public Host Host { get; } = new();
        public Target Target { get; } = new() { DetailView = View() };
        public List<nint> ClosedHandles { get; } = [];
        public ImageDetailController Controller { get; }

        public Fixture()
        {
            Session.SetRequestId("image");
            Controller = new ImageDetailController(
                Session, default, () => Host, Target, TimeSpan.FromMilliseconds(1));
        }

        public void Receive(PreviewImageRegionOpen open)
            => Controller.OnSurface(
                new PreviewSurface(open.RequestId, 100 + open.RegionGeneration, (uint)open.Region.Width,
                    (uint)open.Region.Height, 96, PreviewSurfaceFormats.SdrBgra8)
                { RegionGeneration = open.RegionGeneration },
                ClosedHandles.Add);
    }

    private sealed class Host : IImageRegionHost
    {
        public bool HdrDisplayEnabled => false;
        public bool ImageRegionSupported { get; set; } = true;
        public List<PreviewImageRegionOpen> Opened { get; } = [];
        public List<long> Closed { get; } = [];
        public Func<CancellationToken, Task>? Send { get; set; }

        public Task OpenImageRegionAsync(PreviewImageRegionOpen open, CancellationToken cancellationToken)
        {
            Opened.Add(open);
            return Send?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public Task CloseImageRegionAsync(PreviewImageRegionClose close)
        {
            Closed.Add(close.RegionGeneration);
            return Task.CompletedTask;
        }
    }

    private sealed class Target : IImageDetailTarget
    {
        public ImageDetailView? DetailView { get; set; }
        public long MaxDetailPixels => ImageRegion.MaxPixels;
        public ImageRegion? Region { get; private set; }
        public bool Reject { get; set; }

        public bool AttachDetail(PreviewSurface surface, ImageRegion region)
        {
            if (!Reject)
                Region = region;
            return !Reject;
        }

        public void ClearDetail() => Region = null;
    }
}
