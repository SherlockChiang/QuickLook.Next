using System.Text.Json;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewErrorControllerTests
{
    [Fact]
    public void Queued_focus_requires_the_current_error_and_a_focus_owning_session()
    {
        var coordinator = new PreviewCoordinator();
        var errors = new PreviewErrorController(coordinator);
        var session = coordinator.Session.Begin("same.png", PreviewNavigationSource.ExplorerOpen);
        var failure = new PreviewFailure(PreviewFailureKind.Service, true);
        Assert.True(errors.TryBind(session, failure, null, out var first));
        Assert.True(errors.CanFocus(first));

        Assert.True(errors.TryBind(session, failure with { CanRetry = false }, null, out var replacement));
        Assert.False(errors.CanFocus(first));
        Assert.True(errors.CanFocus(replacement));

        var follow = coordinator.Session.Begin(session.Path, PreviewNavigationSource.ExplorerSwitch);
        Assert.False(errors.CanFocus(replacement));
        Assert.True(errors.TryBind(follow, failure, null, out var current));
        Assert.False(errors.CanFocus(current));
        Assert.Equal(session.Path, errors.RetryPath);
    }

    [Fact]
    public async Task TryBindUsesMatchingProbeAndTimingAndMasksSensitivePaths()
    {
        var coordinator = new PreviewCoordinator();
        var controller = new PreviewErrorController(coordinator);
        string path = @"C:\Users\alice\secret-folder\photo.heic";
        var target = new FakeOpenTarget(new FileProbe(path, ".heic", [])
        {
            Kind = "image",
            Size = 20 * 1024 * 1024,
        });

        await coordinator.OpenAsync(target, path, PreviewNavigationSource.ExplorerOpen);

        Assert.NotNull(target.FailedSession);
        Assert.True(controller.TryBind(
            target.FailedSession.Value,
            new PreviewFailure(PreviewFailureKind.Service, CanRetry: true, ReportedFormat: null, Phase: "host-start"),
            phase: null,
            out PreviewErrorContext context));

        Assert.Equal(path, controller.RetryPath);
        Assert.Equal(path, context.Path);

        string? serialized = controller.SerializeCurrentDiagnostics();
        Assert.NotNull(serialized);
        Assert.DoesNotContain("alice", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-folder", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("photo.heic", serialized, StringComparison.OrdinalIgnoreCase);

        using JsonDocument json = JsonDocument.Parse(serialized);
        Assert.Equal(PreviewErrorCodes.ServiceUnavailable, json.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("host-start", json.RootElement.GetProperty("phase").GetString());
        Assert.Equal("heic", json.RootElement.GetProperty("format").GetString());
        Assert.Equal("16-64-mib", json.RootElement.GetProperty("sizeBucket").GetString());
    }

    [Fact]
    public async Task TryBindIgnoresMismatchedProbeAndTimingAndRejectsStaleGeneration()
    {
        var coordinator = new PreviewCoordinator();
        var controller = new PreviewErrorController(coordinator);
        string firstPath = @"C:\Users\alice\first.heic";
        var target = new FakeOpenTarget(new FileProbe(firstPath, ".heic", [])
        {
            Kind = "image",
            Size = 20 * 1024 * 1024,
        });

        await coordinator.OpenAsync(target, firstPath, PreviewNavigationSource.ExplorerOpen);
        PreviewSessionSnapshot staleSnapshot = target.FailedSession!.Value;

        // Advance session without clearing coordinator.CurrentProbe/Timing to verify mismatch guards.
        PreviewSessionSnapshot nextSnapshot = coordinator.Session.Begin(@"C:\Users\alice\second.png", PreviewNavigationSource.WindowNavigation);

        Assert.False(controller.TryBind(staleSnapshot, new PreviewFailure(PreviewFailureKind.Content, CanRetry: true), null, out _));
        Assert.True(controller.TryBind(nextSnapshot, new PreviewFailure(PreviewFailureKind.Content, CanRetry: false), null, out _));

        Assert.Null(controller.RetryPath);
        string? serialized = controller.SerializeCurrentDiagnostics();
        Assert.NotNull(serialized);
        using JsonDocument json = JsonDocument.Parse(serialized);
        Assert.Equal("unknown", json.RootElement.GetProperty("format").GetString());
        Assert.Equal("unknown", json.RootElement.GetProperty("sizeBucket").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("correlationId").GetInt64());

        coordinator.Session.BeginClose();
        Assert.Null(controller.RetryPath);
        Assert.Null(controller.SerializeCurrentDiagnostics());
    }

    private sealed class FakeOpenTarget(FileProbe probe) : IPreviewOpenTarget, IPreviewFileProbe
    {
        public bool ReducedMotion => false;
        public PreviewInputPreparer Inputs => new(this);
        public PreviewSessionSnapshot? FailedSession { get; private set; }

        public bool SupportsHandleProbe => false;
        public FileProbe? ProbeFile(string path) => probe;
        public FileProbe? ProbeFileHandle(Microsoft.Win32.SafeHandles.SafeFileHandle sourceHandle, long expectedLength, string logicalPath) => null;

        public void ShowLoading(string path) { }
        public Task<CloudFileAvailability?> EnsureAvailableAsync(PreviewSessionSnapshot session, CloudFileAvailability availability)
            => Task.FromResult<CloudFileAvailability?>(CloudFileAvailability.Local);
        public Task<PreviewReady?> LoadContentAsync(PreviewSessionSnapshot session, FileProbe probe, PreviewRoute route)
            => Task.FromResult<PreviewReady?>(null);
        public Task EnsureHostAsync(PreviewRoute route, CancellationToken token)
            => throw new InvalidOperationException("simulated host failure");
        public PreviewHostOpen BeginHost(PreparedPreviewInput input, PreviewRouteDecision decision)
            => throw new NotSupportedException();
        public Task<bool> TryCloudThumbnailAsync(PreviewSessionSnapshot session, string requestId)
            => Task.FromResult(false);
        public void Present(PreviewSessionSnapshot session, PreparedPreviewInput input, PreviewReady ready, PreviewRouteDecision decision) { }
        public void ShowFailure(PreviewSessionSnapshot session, PreviewFailure failure)
            => FailedSession = session;
    }
}
