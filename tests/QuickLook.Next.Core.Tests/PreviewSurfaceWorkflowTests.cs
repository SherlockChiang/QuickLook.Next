using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewSurfaceWorkflowTests
{
    [Fact]
    public void MissingCompositorReportsFailureAndClosesSharedHandle()
    {
        var session = new PreviewSession();
        session.SetRequestId("req-1");
        var host = new FakeRefreshHost();
        var refresh = new ImageRefreshController(session, default, () => host, () => true, () => null);
        var closedHandles = new List<nint>();
        string? failureRequest = null;
        bool attached = false;

        PreviewSurfaceWorkflow.DispatchSurface(
            session,
            refresh,
            new PreviewSurface("req-1", 42, 100, 100, 96, "BGRA8"),
            ensureCompositor: () => false,
            hasPdfPresenter: () => true,
            attachPdf: _ => { attached = true; return (true, null); },
            hasRasterPresenter: () => true,
            attachRaster: _ => { attached = true; return (true, null); },
            onRasterAttached: _ => attached = true,
            showSurfaceFailure: (id, _) => failureRequest = id,
            onPdfAttachFailed: _ => { },
            closeSharedHandle: closedHandles.Add);

        Assert.False(attached);
        Assert.Equal("req-1", failureRequest);
        Assert.Equal([42], closedHandles);
    }

    [Fact]
    public void StaleRequestAndRejectedRefreshCloseSharedHandleWithoutAttaching()
    {
        var session = new PreviewSession();
        session.SetRequestId("current");
        var host = new FakeRefreshHost();
        var refresh = new ImageRefreshController(session, default, () => host, () => true, () => null);
        refresh.Begin("current", false);

        var closedHandles = new List<nint>();
        bool attached = false;

        PreviewSurfaceWorkflow.DispatchSurface(
            session,
            refresh,
            new PreviewSurface("stale", 77, 10, 10, 96, "BGRA8"),
            ensureCompositor: () => true,
            hasPdfPresenter: () => true,
            attachPdf: _ => { attached = true; return (true, null); },
            hasRasterPresenter: () => true,
            attachRaster: _ => { attached = true; return (true, null); },
            onRasterAttached: _ => { },
            showSurfaceFailure: (_, _) => { },
            onPdfAttachFailed: _ => { },
            closeSharedHandle: closedHandles.Add);

        // Unrequested refresh generation (> 0) must be rejected by ImageRefreshController.CanAccept.
        PreviewSurfaceWorkflow.DispatchSurface(
            session,
            refresh,
            new PreviewSurface("current", 88, 10, 10, 96, "BGRA8") { ImageGeneration = 5 },
            ensureCompositor: () => true,
            hasPdfPresenter: () => true,
            attachPdf: _ => { attached = true; return (true, null); },
            hasRasterPresenter: () => true,
            attachRaster: _ => { attached = true; return (true, null); },
            onRasterAttached: _ => { },
            showSurfaceFailure: (_, _) => { },
            onPdfAttachFailed: _ => { },
            closeSharedHandle: closedHandles.Add);

        Assert.False(attached);
        Assert.Equal([77, 88], closedHandles);
        Assert.Contains(new PreviewImageRefreshClose("current", 5), host.Closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PdfSurfaceOwnershipTransfersToPresenterAndReportsAttachFailures(bool attachSucceeds)
    {
        var session = new PreviewSession();
        session.SetRequestId("pdf-1");
        var host = new FakeRefreshHost();
        var refresh = new ImageRefreshController(session, default, () => host, () => true, () => null);
        var closedHandles = new List<nint>();
        string? pdfError = null;

        PreviewSurfaceWorkflow.DispatchSurface(
            session,
            refresh,
            new PreviewSurface("pdf-1", 91, 800, 1000, 96, "BGRA8", PageIndex: 0),
            ensureCompositor: () => true,
            hasPdfPresenter: () => true,
            attachPdf: _ => attachSucceeds ? (true, null) : (false, "bad-pdf-surface"),
            hasRasterPresenter: () => false,
            attachRaster: _ => (false, null),
            onRasterAttached: _ => { },
            showSurfaceFailure: (_, _) => { },
            onPdfAttachFailed: err => pdfError = err,
            closeSharedHandle: closedHandles.Add);

        Assert.Empty(closedHandles);
        Assert.Equal(attachSucceeds ? null : "bad-pdf-surface", pdfError);
    }

    [Fact]
    public void MissingPresentersCloseSharedHandle()
    {
        var session = new PreviewSession();
        session.SetRequestId("req-1");
        var host = new FakeRefreshHost();
        var refresh = new ImageRefreshController(session, default, () => host, () => true, () => null);
        var closedHandles = new List<nint>();

        PreviewSurfaceWorkflow.DispatchSurface(
            session,
            refresh,
            new PreviewSurface("req-1", 101, 10, 10, 96, "BGRA8", PageIndex: 1),
            ensureCompositor: () => true,
            hasPdfPresenter: () => false,
            attachPdf: _ => (true, null),
            hasRasterPresenter: () => false,
            attachRaster: _ => (true, null),
            onRasterAttached: _ => { },
            showSurfaceFailure: (_, _) => { },
            onPdfAttachFailed: _ => { },
            closeSharedHandle: closedHandles.Add);

        PreviewSurfaceWorkflow.DispatchSurface(
            session,
            refresh,
            new PreviewSurface("req-1", 102, 10, 10, 96, "BGRA8"),
            ensureCompositor: () => true,
            hasPdfPresenter: () => false,
            attachPdf: _ => (true, null),
            hasRasterPresenter: () => false,
            attachRaster: _ => (true, null),
            onRasterAttached: _ => { },
            showSurfaceFailure: (_, _) => { },
            onPdfAttachFailed: _ => { },
            closeSharedHandle: closedHandles.Add);

        Assert.Equal([101, 102], closedHandles);
    }

    [Fact]
    public async Task RasterInitialFailureShowsErrorWhileRefreshAttachCommitsOrIgnoresFailure()
    {
        var session = new PreviewSession();
        session.SetRequestId("img-1");
        var host = new FakeRefreshHost();
        var refresh = new ImageRefreshController(session, default, () => host, () => true, () => (1000, 1000));
        refresh.Begin("img-1", false);
        await refresh.ScheduleZoomAsync();

        var closedHandles = new List<nint>();
        var failures = new List<(string Id, string? Error)>();
        var attached = new List<long>();

        // Initial surface failure triggers showSurfaceFailure without double-closing handle.
        PreviewSurfaceWorkflow.DispatchSurface(
            session,
            refresh,
            new PreviewSurface("img-1", 201, 10, 10, 96, "BGRA8"),
            ensureCompositor: () => true,
            hasPdfPresenter: () => false,
            attachPdf: _ => (false, null),
            hasRasterPresenter: () => true,
            attachRaster: _ => (false, "initial-fail"),
            onRasterAttached: s => attached.Add(s.ImageGeneration),
            showSurfaceFailure: (id, err) => failures.Add((id, err)),
            onPdfAttachFailed: _ => { },
            closeSharedHandle: closedHandles.Add);

        Assert.Single(failures);
        Assert.Equal(("img-1", "initial-fail"), failures[0]);
        Assert.Empty(closedHandles);

        // Refresh surface attach failure does NOT show failure panel and releases refresh generation.
        PreviewSurfaceWorkflow.DispatchSurface(
            session,
            refresh,
            new PreviewSurface("img-1", 202, 1000, 1000, 96, "BGRA8") { ImageGeneration = 1 },
            ensureCompositor: () => true,
            hasPdfPresenter: () => false,
            attachPdf: _ => (false, null),
            hasRasterPresenter: () => true,
            attachRaster: _ => (false, "refresh-fail"),
            onRasterAttached: s => attached.Add(s.ImageGeneration),
            showSurfaceFailure: (id, err) => failures.Add((id, err)),
            onPdfAttachFailed: _ => { },
            closeSharedHandle: closedHandles.Add);

        Assert.Single(failures);
        Assert.Contains(new PreviewImageRefreshClose("img-1", 1), host.Closed);

        // Request next refresh generation via HDR change and succeed -> commits without releasing.
        host.HdrDisplayEnabled = true;
        await refresh.ScheduleDisplayAsync();
        host.Closed.Clear();
        PreviewSurfaceWorkflow.DispatchSurface(
            session,
            refresh,
            new PreviewSurface("img-1", 203, 1000, 1000, 96, "BGRA8") { ImageGeneration = 2, IsHdr = true },
            ensureCompositor: () => true,
            hasPdfPresenter: () => false,
            attachPdf: _ => (false, null),
            hasRasterPresenter: () => true,
            attachRaster: _ => (true, null),
            onRasterAttached: s => attached.Add(s.ImageGeneration),
            showSurfaceFailure: (id, err) => failures.Add((id, err)),
            onPdfAttachFailed: _ => { },
            closeSharedHandle: closedHandles.Add);

        Assert.Equal([2L], attached);
        Assert.Empty(host.Closed);
        Assert.Empty(closedHandles);
    }

    [Theory]
    [InlineData(@"C:\images\loop.gif", true)]
    [InlineData(@"C:\images\LOOP.GIF", true)]
    [InlineData(@"C:\images\photo.png", false)]
    [InlineData(null, false)]
    public void IsGifPathMatchesOnlyGifExtensions(string? path, bool expected)
        => Assert.Equal(expected, PreviewSurfaceWorkflow.IsGifPath(path));

    private sealed class FakeRefreshHost : IImageRefreshHost
    {
        public bool HdrDisplayEnabled { get; set; }
        public bool ImageRefreshSupported => true;
        public List<PreviewImageRefreshClose> Closed { get; } = [];

        public Task RefreshImageAsync(PreviewImageRefresh refresh, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task CloseImageRefreshAsync(PreviewImageRefreshClose close)
        {
            Closed.Add(close);
            return Task.CompletedTask;
        }
    }
}
