using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewPresentationControllerTests
{
    private readonly PreviewCoordinator _coordinator = new();
    private readonly PreviewPresentationController _controller;

    public PreviewPresentationControllerTests()
    {
        _controller = new PreviewPresentationController(
            _coordinator, new PdfTextController((_, _, _, _) => throw new InvalidOperationException()));
    }

    [Fact]
    public void MediaWithTextMetadataKeepsItsPlayerAndPdfRequiresRasterRoute()
    {
        using var input = new PreparedPreviewInput("item", new FileProbe("item", "", []), null, 0, "test");
        var ready = new PreviewReady("request", "audio", "track", 1, 1)
        {
            TextContent = "tags",
            MediaPath = "track.wav",
        };
        Assert.Equal(PreviewRenderer.Media, _controller.Prepare(input, ready, PreviewRoute.Media));
        Assert.Equal(PreviewRenderer.Text, _controller.Prepare(input, ready, PreviewRoute.CloudMetadata));
        var pdf = ready with { Kind = "pdf" };
        Assert.Equal(PreviewRenderer.Pdf, _controller.Prepare(input, pdf, PreviewRoute.RasterHost));
        Assert.Equal(PreviewRenderer.Text, _controller.Prepare(input, pdf, PreviewRoute.ParserHost));
    }

    [Fact]
    public void ExplorerFollowUpDoesNotStealFocusForText()
    {
        var ready = new PreviewReady("request", "text", "text", 1, 1) { TextContent = "text" };
        _coordinator.Session.Begin("a.txt", PreviewNavigationSource.ExplorerSwitch);
        Assert.False(_controller.ShouldActivateWindow(ready));
        _coordinator.Session.Begin("b.txt", PreviewNavigationSource.WindowNavigation);
        Assert.True(_controller.ShouldActivateWindow(ready));
    }

    [Fact]
    public async Task SupersededAnimationReleasesLateFramesWithoutClosingReplacement()
    {
        if (!OperatingSystem.IsWindows()) return;
        var closed = new List<string>();
        var session = BeginRaster("old", closed);
        var pending = new TaskCompletionSource<NativeAnimationFrames?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool rendered = false;
        Task upgrade = _controller.TryUpgradeAsync(session, "old", (_, _) => pending.Task, (_, _, _, _) => rendered = true);
        await _coordinator.CloseCurrentAsync("old");
        BeginRaster("next", closed);
        using var frames = CreateFrames();
        pending.SetResult(frames);
        await upgrade;
        Assert.False(rendered);
        Assert.False(frames.TryWriteFrame(0, Stream.Null));
        Assert.Equal(["old"], closed);
        Assert.Equal("next", _coordinator.Session.CurrentRequestId);
    }

    [Fact]
    public async Task AnimationHandoffKeepsTheMappingAndClosesRasterAfterRender()
    {
        if (!OperatingSystem.IsWindows()) return;
        var closed = new List<string>();
        var session = BeginRaster("raster", closed);
        using var frames = CreateFrames();
        NativeAnimationFrames? received = null;
        await _controller.TryUpgradeAsync(session, "raster", (_, _) => Task.FromResult<NativeAnimationFrames?>(frames),
            (_, _, mapping, _) =>
            {
                closed.Add("render");
                received = mapping;
            });
        Assert.Equal(["render", "raster"], closed);
        Assert.Same(frames, received);
        Assert.True(frames.TryWriteFrame(1, Stream.Null));
        Assert.Null(_coordinator.Session.CurrentRequestId);
    }

    private PreviewSessionSnapshot BeginRaster(string id, List<string> closed)
    {
        var session = _coordinator.Session.Begin("same.gif", PreviewNavigationSource.ExplorerOpen);
        _coordinator.Session.CommitPath(session.Path);
        _coordinator.RegisterRaster(id, request =>
        {
            closed.Add(request);
            return Task.CompletedTask;
        });
        return session;
    }

    private static NativeAnimationFrames CreateFrames()
    {
        using var owner = SharedSectionOwner.Create(8);
        return new NativeAnimationFrames(1, 1, owner.MapWritable(), [new(50, 0), new(50, 4)]);
    }
}
