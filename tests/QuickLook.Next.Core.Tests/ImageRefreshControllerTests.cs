using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ImageRefreshControllerTests
{
    [Fact]
    public async Task DisplayAndZoomShareGenerationsAndKeepBothRequestedChanges()
    {
        var session = new PreviewSession();
        session.SetRequestId("image");
        var host = new Host();
        var controller = new ImageRefreshController(session, default, () => host, () => true, () => (2000, 1000));
        controller.Begin("image", false);

        // The WinUI dispatcher serializes both debounce continuations. Keep both timers
        // pending together without letting the test runner execute their callbacks in parallel.
        var dispatcher = new ConcurrentExclusiveSchedulerPair();
        await Task.Factory.StartNew(
            () => Task.WhenAll(controller.ScheduleDisplayAsync(), controller.ScheduleZoomAsync()),
            CancellationToken.None, TaskCreationOptions.DenyChildAttach, dispatcher.ExclusiveScheduler).Unwrap();
        dispatcher.Complete();
        Assert.Equal(2, host.Sent.Count);
        Assert.Equal([1L, 2L], host.Sent.Select(request => request.ImageGeneration));
        Assert.True(host.Sent[1].HdrDisplayEnabled);
        Assert.Equal(2000u, host.Sent[1].TargetWidth);
        Assert.Equal(1000u, host.Sent[1].TargetHeight);

        var surface = new PreviewSurface("image", 0, 1, 1, 96, "BGRA8") { ImageGeneration = 2 };
        Assert.False(controller.CanAccept(surface with { ImageGeneration = 1 }));
        Assert.True(controller.CanAccept(surface));
        controller.Commit(surface);
        host.HdrDisplayEnabled = false;
        await controller.ScheduleDisplayAsync();
        controller.Commit(surface with { ImageGeneration = 3 });
        Assert.Equal(new PreviewImageRefreshClose("image", 2), Assert.Single(host.Closed));
    }

    [Fact]
    public async Task ResetCancelsBothPendingRefreshesBeforeReuse()
    {
        var session = new PreviewSession();
        session.SetRequestId("same");
        var host = new Host();
        var controller = new ImageRefreshController(session, default, () => host, () => true, () => (500, 500));
        controller.Begin("same", false);
        Task display = controller.ScheduleDisplayAsync();
        Task zoom = controller.ScheduleZoomAsync();
        controller.Begin("same", false);
        await Task.WhenAll(display, zoom);
        Assert.Empty(host.Sent);
    }

    [Fact]
    public async Task NavigationDiscardsDelayedRefresh()
    {
        var session = new PreviewSession();
        session.Begin("a.png", PreviewNavigationSource.ExplorerOpen);
        session.SetRequestId("old");
        var host = new Host();
        var controller = new ImageRefreshController(session, default, () => host, () => true, () => null);
        controller.Begin("old", false);
        Task display = controller.ScheduleDisplayAsync();
        session.Begin("b.png", PreviewNavigationSource.ExplorerSwitch);
        await display;
        Assert.Empty(host.Sent);
        session.CancelOperation();
    }

    [Fact]
    public async Task NewHostIsAskedAgainOnlyForWhatTheLostHostDidNotDeliver()
    {
        var session = new PreviewSession();
        session.SetRequestId("image");
        var host = new Host { HdrDisplayEnabled = false };
        var target = (1000u, 500u);
        var controller = new ImageRefreshController(session, default, () => host, () => true, () => target);
        controller.Begin("image", false);
        await controller.ScheduleZoomAsync();
        var surface = new PreviewSurface("image", 0, 1, 1, 96, "BGRA8") { ImageGeneration = 1 };
        controller.Commit(surface);
        await ReplaceHostAsync();
        Assert.Single(host.Sent); // Everything asked for is on screen.

        // A display change and a deeper zoom are both lost with the host.
        host.HdrDisplayEnabled = true;
        await controller.ScheduleDisplayAsync();
        target = (3000u, 1500u);
        await controller.ScheduleZoomAsync();
        await controller.ScheduleZoomAsync();
        Assert.Equal(3, host.Sent.Count);
        controller.OnFailed(new PreviewImageRefreshError("image", 3));
        await ReplaceHostAsync();
        PreviewImageRefresh last = host.Sent[^1];
        Assert.Equal((5L, true, 3000u, 1500u), (last.ImageGeneration, last.HdrDisplayEnabled, last.TargetWidth, last.TargetHeight));
        Assert.False(controller.CanAccept(surface with { ImageGeneration = 3 }));
        Assert.True(controller.CanAccept(surface with { ImageGeneration = 5 }));

        async Task ReplaceHostAsync()
        {
            var dispatcher = new ConcurrentExclusiveSchedulerPair();
            await Task.Factory.StartNew(
                () => controller.OnHostReplacedAsync("image"),
                CancellationToken.None, TaskCreationOptions.DenyChildAttach, dispatcher.ExclusiveScheduler).Unwrap();
            dispatcher.Complete();
        }
    }

    private sealed class Host : IImageRefreshHost
    {
        public bool HdrDisplayEnabled { get; set; } = true;
        public bool ImageRefreshSupported => true;
        public List<PreviewImageRefresh> Sent { get; } = [];
        public List<PreviewImageRefreshClose> Closed { get; } = [];

        public Task RefreshImageAsync(PreviewImageRefresh refresh, CancellationToken cancellationToken)
        {
            Sent.Add(refresh);
            return Task.CompletedTask;
        }

        public Task CloseImageRefreshAsync(PreviewImageRefreshClose close)
        {
            Closed.Add(close);
            return Task.CompletedTask;
        }
    }
}
