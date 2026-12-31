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
    public void FileWithoutContentGetsACardWhereverItCameFrom()
    {
        using var input = new PreparedPreviewInput("item", new FileProbe("item", "", []), null, 0, "test");
        var ready = new PreviewReady("request", "unknown", "data.bin", 1, 1)
        {
            Card = new PreviewCard(null, null, LetterSample: false, [], []),
        };
        Assert.Equal(PreviewRenderer.Card, _controller.Prepare(input, ready, PreviewRoute.ParserHost));
        Assert.Equal(PreviewRenderer.Card, _controller.Prepare(input, ready, PreviewRoute.NativeThenRaster));
        _coordinator.Session.Begin("data.bin", PreviewNavigationSource.WindowNavigation);
        Assert.True(_controller.ShouldActivateWindow(ready));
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
        var raster = new PreviewReady("old", "image", session.Path, 1, 1);
        Task upgrade = _controller.TryUpgradeAsync(session, raster, (_, _) => pending.Task, (_, _, _, _) => rendered = true);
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
        var raster = new PreviewReady("raster", "image", session.Path, 128, 96)
        {
            SourceWidth = 2048,
            SourceHeight = 1536,
        };
        PreviewReady? animated = null;
        await _controller.TryUpgradeAsync(session, raster, (_, _) => Task.FromResult<NativeAnimationFrames?>(frames),
            (ready, _, mapping, _) =>
            {
                closed.Add("render");
                animated = ready;
                received = mapping;
            });
        Assert.Equal(["render", "raster"], closed);
        Assert.NotNull(animated);
        Assert.Equal((2048, 1536), (animated.SourceWidth, animated.SourceHeight));
        Assert.Equal((1d, 1d), (animated.PreferredWidth, animated.PreferredHeight));
        Assert.Same(frames, received);
        Assert.True(frames.TryWriteFrame(1, Stream.Null));
        Assert.Null(_coordinator.Session.CurrentRequestId);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("render")]
    [InlineData("reveal")]
    [InlineData("current")]
    public void Raster_presentation_stops_at_the_first_superseded_UI_handoff(string changeAt)
    {
        var session = BeginRaster("raster", []);
        using var input = new PreparedPreviewInput(session.Path, new FileProbe(session.Path, ".gif", []), null, 0, "test");
        var ready = new PreviewReady("raster", "image", "image", 1, 1);
        var view = new View();
        void Replace() => _coordinator.Session.SetRequestId("new");
        if (changeAt == "before") Replace();
        if (changeAt == "render") view.OnRender = Replace;
        if (changeAt == "reveal") view.OnReveal = Replace;

        _controller.Present(view, session, input, ready, new(PreviewRoute.RasterHost, true), (id, token) =>
        {
            view.Events.Add($"extract:{id}");
            return Task.FromResult<NativeAnimationFrames?>(null);
        });

        string[] expected = changeAt switch
        {
            "before" => [],
            "render" => ["render:Raster"],
            "reveal" => ["render:Raster", "reveal:True"],
            _ => ["render:Raster", "reveal:True", "extract:raster"],
        };
        Assert.Equal(expected, view.Events);
    }

    [Fact]
    public void Cloud_metadata_only_commits_the_pending_generation_once_without_activation()
    {
        var state = _coordinator.Session;
        var view = new View();
        var ready = new PreviewReady("cloud", "unknown", "cloud", 1, 1) { TextContent = "metadata" };
        var old = state.Begin("cloud.dat", PreviewNavigationSource.ExplorerOpen);
        var current = state.Begin(old.Path, PreviewNavigationSource.ExplorerOpen);

        _controller.PresentCloudMetadata(view, old, ready);
        Assert.Empty(view.Events);
        Assert.Null(state.CurrentPath);
        Assert.Equal(current.Path, state.PendingPath);

        _controller.PresentCloudMetadata(view, current, ready);
        _controller.PresentCloudMetadata(view, current, ready);
        Assert.Equal(["render:Text", "reveal:False"], view.Events);
        Assert.Equal(current.Path, state.CurrentPath);
        Assert.Null(state.PendingPath);
    }

    [Fact]
    public void A_new_navigation_during_metadata_render_suppresses_the_previous_reveal()
    {
        var state = _coordinator.Session;
        var session = state.Begin("cloud.dat", PreviewNavigationSource.ExplorerOpen);
        var view = new View { OnRender = () => state.Begin("next.txt", PreviewNavigationSource.ExplorerSwitch) };
        var ready = new PreviewReady("cloud", "unknown", "cloud", 1, 1) { TextContent = "metadata" };

        _controller.PresentCloudMetadata(view, session, ready);

        Assert.Equal(["render:Text"], view.Events);
        Assert.Equal("next.txt", state.PendingPath);
    }

    private sealed class View : IPreviewPresentationView
    {
        public List<string> Events { get; } = [];
        public Action? OnRender { get; set; }
        public Action? OnReveal { get; set; }

        public void Render(PreviewRenderer renderer, PreviewReady ready)
        {
            Events.Add($"render:{renderer}");
            OnRender?.Invoke();
        }

        public void Reveal(bool activate)
        {
            Events.Add($"reveal:{activate}");
            OnReveal?.Invoke();
        }

        public void RenderAnimation(PreviewReady ready, string path, NativeAnimationFrames frames, long elapsed)
            => throw new NotSupportedException();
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
