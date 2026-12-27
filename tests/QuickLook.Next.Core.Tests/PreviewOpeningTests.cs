using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewOpeningTests
{
    [Fact]
    public void PinnedProbeAndHostShareOneHandleAndTransferItOnce()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            var probe = new Probe("image", pinned: true);
            using var input = new PreviewInputPreparer(probe).Prepare(path, metadataOnly: false);
            using SafeFileHandle source = input.TakeSource();
            Assert.Same(probe.Source, source);
            Assert.Equal(3, input.Length);
            Assert.True(input.IsPinned);
            Assert.Throws<InvalidOperationException>(() => input.TakeSource());
            input.Dispose();
            Assert.False(source.IsClosed);
            Assert.Equal(0, probe.PathCalls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MismatchedHandleProbeClosesSourceWithoutPathRetry()
    {
        string path = Path.GetTempFileName();
        try
        {
            var probe = new Probe("image", pinned: true) { LengthAdjustment = 1 };
            Assert.Throws<InvalidDataException>(() => new PreviewInputPreparer(probe).Prepare(path, false));
            Assert.True(probe.Source?.IsClosed);
            Assert.Equal(0, probe.PathCalls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task PdfTextRemainsReadableAfterRasterAndInputReleaseTheirHandles()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pdf");
        byte[]? extracted = null;
        var controller = new PdfTextController((lease, length, _, _) =>
        {
            extracted = new byte[length];
            RandomAccess.Read(lease, extracted, 0);
            return Task.FromResult<PdfTextDocument?>(null);
        });
        try
        {
            File.WriteAllBytes(path, [4, 2, 1]);
            using (var input = new PreviewInputPreparer(new Probe("pdf", pinned: true)).Prepare(path, false))
            {
                input.RetainPdfTextSource();
                input.TakeSource().Dispose();
                input.TransferPdfTextSource(controller);
            }
            Assert.Equal(PdfTextLoadStatus.Idle, controller.State.LoadStatus);
            Assert.Null(extracted);
            await controller.EnsureLoadedAsync(CancellationToken.None);
            Assert.Equal(new byte[] { 4, 2, 1 }, extracted);
        }
        finally
        {
            controller.Clear();
            File.Delete(path);
        }
    }

    [Fact]
    public void MetadataOnlyNeverReadsTheSource()
    {
        var probe = new Probe("image", pinned: true);
        using var input = new PreviewInputPreparer(probe).Prepare("placeholder.png", metadataOnly: true);
        Assert.False(input.IsPinned);
        Assert.Null(probe.Source);
        Assert.Equal(0, probe.PathCalls);
    }

    [Fact]
    public async Task SwitchingDuringHostStartupReleasesOldInputAndIgnoresLateStartup()
    {
        string path = Path.GetTempFileName();
        var coordinator = new PreviewCoordinator();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Target(new Probe("text", pinned: true)) { Startup = blocked.Task };
        var next = new Target(new Probe("image")) { Native = new PreviewReady("local", "image", "B", 1, 1) };
        try
        {
            Task opening = coordinator.OpenAsync(old, path, PreviewNavigationSource.ExplorerOpen);
            await old.Starting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await coordinator.OpenAsync(next, "b.jpg", PreviewNavigationSource.ExplorerSwitch);
            blocked.SetResult();
            await opening;

            Assert.True(old.Probe.Source?.IsClosed);
            Assert.Empty(old.Hosts);
            Assert.Empty(old.Failures);
            Assert.Equal(["local"], next.Presented);
            Assert.Empty(next.Hosts);
            Assert.Equal("b.jpg", coordinator.Session.CurrentPath);
            Assert.Same(next.Probe.Result, coordinator.CurrentProbe);
        }
        finally
        {
            blocked.TrySetResult();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task NativeMissUsesRasterOnceAndCloseDetachesBeforeHiding()
    {
        var coordinator = new PreviewCoordinator();
        var target = new Target(new Probe("image"));
        await coordinator.OpenAsync(target, "a.jpg", PreviewNavigationSource.ExplorerOpen);
        Assert.Equal([PreviewRoute.NativeThenRaster], target.LocalRoutes);
        Assert.Equal([PreviewRoute.RasterHost], target.Hosts);
        Assert.Same(target.Probe.Result, target.HostProbe);
        Assert.Equal(["host"], target.Presented);
        Assert.Null(coordinator.ParserRequestId);
        await coordinator.ClosePreviewAsync(
            () => Assert.Equal("host", coordinator.Session.CurrentRequestId),
            () => Assert.Null(coordinator.Session.CurrentRequestId));
        Assert.Equal(["host"], target.Closed);
        Assert.Null(coordinator.Session.ActivePath);
        Assert.Null(coordinator.CurrentProbe);
    }

    [Fact]
    public async Task ParserFailureNeverFallsThroughToRaster()
    {
        var coordinator = new PreviewCoordinator();
        var target = new Target(new Probe("text")) { Completion = Task.FromResult<ControlMessage>(new PreviewError("host", "failed")) };
        await coordinator.OpenAsync(target, "a.txt", PreviewNavigationSource.ExplorerOpen);
        Assert.Equal([PreviewRoute.ParserHost], target.Hosts);
        Assert.Empty(target.LocalRoutes);
        Assert.Empty(target.Presented);
        Assert.Equal(PreviewFailureKind.Content, Assert.Single(target.Failures).Kind);
        Assert.Equal("host", coordinator.ParserRequestId);
    }

    [Fact]
    public async Task TimeoutIsRetryableAndMismatchedResponseCannotBePresented()
    {
        var coordinator = new PreviewCoordinator();
        var target = new Target(new Probe("image")) { Completion = Task.FromException<ControlMessage>(new TimeoutException()) };
        await coordinator.OpenAsync(target, "a.jpg", PreviewNavigationSource.ExplorerOpen);
        Assert.Equal(new PreviewFailure(PreviewFailureKind.TimedOut, true), Assert.Single(target.Failures));
        Assert.True(coordinator.Timing?.IsTerminal);
        var next = new Target(new Probe("image")) { Completion = Task.FromResult<ControlMessage>(new PreviewReady("other", "image", "A", 1, 1)) };
        await coordinator.OpenAsync(next, "b.jpg", PreviewNavigationSource.ExplorerSwitch);
        Assert.Empty(next.Presented);
        Assert.Single(next.Failures);
        Assert.Equal(["host"], target.Closed);
    }

    [Fact]
    public async Task AKnownReasonFromTheAppIsShownAsItIsAndNeverReachesAHost()
    {
        var reason = new PreviewFailure(PreviewFailureKind.MediaUnsupported, false, "ProRes", Phase: "media-playback");
        var coordinator = new PreviewCoordinator();
        var target = new Target(new Probe("video")) { ContentFailure = new PreviewFailedException(reason) };
        await coordinator.OpenAsync(target, "a.mov", PreviewNavigationSource.ExplorerOpen);
        Assert.Equal(reason, Assert.Single(target.Failures));
        Assert.Empty(target.Hosts);
        Assert.Empty(target.Presented);
    }

    private sealed class Probe(string kind, bool pinned = false) : IPreviewFileProbe
    {
        public bool SupportsHandleProbe => pinned;
        public int PathCalls { get; private set; }
        public SafeFileHandle? Source { get; private set; }
        public int LengthAdjustment { get; init; }
        public FileProbe? Result { get; private set; }

        public FileProbe ProbeFile(string path)
        {
            PathCalls++;
            return Result = new FileProbe(path, Path.GetExtension(path), []) { Kind = kind };
        }

        public FileProbe ProbeFileHandle(SafeFileHandle sourceHandle, long expectedLength, string logicalPath)
        {
            Source = sourceHandle;
            return Result = new FileProbe(logicalPath, Path.GetExtension(logicalPath), [])
            {
                Kind = kind,
                Size = expectedLength + LengthAdjustment,
            };
        }
    }

    private sealed class Target(Probe probe) : IPreviewOpenTarget
    {
        public Probe Probe => probe;
        public bool ReducedMotion => false;
        public PreviewInputPreparer Inputs => new(probe);
        public TaskCompletionSource Starting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Startup { get; init; } = Task.CompletedTask;
        public Task<ControlMessage> Completion { get; init; } = Task.FromResult<ControlMessage>(new PreviewReady("host", "image", "A", 1, 1));
        public PreviewReady? Native { get; init; }
        public Exception? ContentFailure { get; init; }
        public FileProbe? HostProbe { get; private set; }
        public List<PreviewRoute> LocalRoutes { get; } = [];
        public List<PreviewRoute> Hosts { get; } = [];
        public List<string> Closed { get; } = [];
        public List<string> Presented { get; } = [];
        public List<PreviewFailure> Failures { get; } = [];

        public void ShowLoading(string path) { }
        public Task<CloudFileAvailability?> EnsureAvailableAsync(PreviewSessionSnapshot session, CloudFileAvailability availability)
            => Task.FromResult<CloudFileAvailability?>(CloudFileAvailability.Local);

        public Task<PreviewReady?> LoadContentAsync(PreviewSessionSnapshot session, FileProbe input, PreviewRoute route)
        {
            LocalRoutes.Add(route);
            return ContentFailure is null ? Task.FromResult(Native) : Task.FromException<PreviewReady?>(ContentFailure);
        }

        public Task EnsureHostAsync(PreviewRoute route, CancellationToken token)
        {
            Starting.SetResult();
            return Startup;
        }

        public PreviewHostOpen BeginHost(PreparedPreviewInput input, PreviewRouteDecision decision)
        {
            Hosts.Add(decision.Route);
            HostProbe = input.Probe;
            return new("host", Completion, id =>
            {
                Closed.Add(id);
                return Task.CompletedTask;
            });
        }

        public Task<bool> TryCloudThumbnailAsync(PreviewSessionSnapshot session, string requestId)
            => throw new InvalidOperationException("Unexpected cloud fallback.");

        public void Present(PreviewSessionSnapshot session, PreparedPreviewInput input, PreviewReady ready, PreviewRouteDecision decision)
            => Presented.Add(ready.RequestId);

        public void ShowFailure(PreviewSessionSnapshot session, PreviewFailure failure) => Failures.Add(failure);
    }
}
