using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

// Exercise the production navigation, coordinator, session, presentation and error paths.
// Only the dispatcher, window, file probe and external host responses are simulated.
public sealed class PreviewNavigationLifecycleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private readonly PreviewCoordinator _coordinator = new();
    private readonly Channel<Action> _dispatcher = Channel.CreateUnbounded<Action>();
    private readonly WindowTarget _window;
    private readonly PreviewNavigationWorkflow _navigation;

    public PreviewNavigationLifecycleTests()
    {
        _window = new WindowTarget(_coordinator);
        _navigation = new PreviewNavigationWorkflow(
            _coordinator, _window, _dispatcher.Writer.TryWrite, (_, _) => Task.CompletedTask);
    }

    [Fact]
    public async Task Selecting_original_path_while_switch_is_pending_supersedes_the_intermediate_preview()
    {
        await _navigation.HandleAsync(new(PreviewIntent.Open, ["a.txt"]));
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _window.Startup = blocked.Task;
        Task switching = _navigation.HandleAsync(new(PreviewIntent.Switch, ["b.txt"]));
        await _window.WaitingForStartup.Task.WaitAsync(Deadline);
        PreviewLifecycleTiming oldTiming = _coordinator.Timing!;
        Assert.Equal("a.txt", _coordinator.Session.CurrentPath);
        Assert.Equal("b.txt", _coordinator.Session.PendingPath);

        _window.Startup = Task.CompletedTask;
        await _navigation.HandleAsync(new(PreviewIntent.Switch, ["a.txt"]));
        blocked.SetResult();
        await switching.WaitAsync(Deadline);

        Assert.True(oldTiming.IsTerminal);
        Assert.Equal(["a.txt", "a.txt"], _window.Presented);
        Assert.Equal([true, false], _window.Activations);
        Assert.Equal(["request-1"], _window.Closed);
        Assert.Equal("request-2", _coordinator.ParserRequestId);
        Assert.Equal("a.txt", _coordinator.Session.CurrentPath);
        Assert.Null(_coordinator.Session.PendingPath);
        Assert.Null(_coordinator.Session.ErrorContext);
    }

    [Fact]
    public async Task Close_during_host_response_cancels_the_request_and_ignores_late_content()
    {
        var response = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _window.Response = _ => response.Task;
        Task opening = _navigation.HandleAsync(new(PreviewIntent.Open, ["a.txt"]));
        // BeginHost returns before the coordinator registers the ID. Wait for registration,
        // not the test double's entry into BeginHost, before issuing the close.
        using var timeout = new CancellationTokenSource(Deadline);
        while (_coordinator.Session.CurrentRequestId is null && !opening.IsCompleted)
            await Task.Delay(1, timeout.Token);
        Assert.Equal("request-1", _coordinator.Session.CurrentRequestId);
        var token = _coordinator.Session.Token;
        await _navigation.HandleAsync(new(PreviewIntent.Close, []));
        response.SetResult(Ready("request-1"));
        await opening.WaitAsync(Deadline);

        Assert.True(token.IsCancellationRequested);
        Assert.True(_coordinator.Timing!.IsTerminal);
        Assert.Null(_coordinator.Session.ActivePath);
        Assert.Null(_coordinator.ParserRequestId);
        Assert.Equal(["cancel-frames", "reset:request-1", "close:request-1", "hide:empty"], _window.Events);
        Assert.Empty(_window.Presented);
        Assert.Null(_coordinator.Session.ErrorContext);
    }

    [Fact]
    public async Task Delayed_archive_close_does_not_release_the_next_previews_request()
    {
        var entry = new Entry();
        await _navigation.OpenWindowAsync("entry.txt", entry);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _window.CloseCompletion = release.Task;
        Task closing = _navigation.CloseAsync();
        Assert.False(_window.IsVisible);
        Assert.False(_coordinator.HasArchiveEntry);
        Assert.Null(_coordinator.Session.CurrentRequestId);
        Assert.Equal(0, entry.Disposals);

        Task next = _navigation.HandleAsync(new(PreviewIntent.Open, ["next.txt"]));
        release.SetResult();
        await Task.WhenAll(closing, next).WaitAsync(Deadline);

        Assert.Equal(1, entry.Disposals);
        Assert.Equal(["request-1"], _window.Closed);
        Assert.Equal("request-2", _coordinator.ParserRequestId);
        Assert.Equal("next.txt", _coordinator.Session.ActivePath);
        Assert.True(_window.IsVisible);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_queued_Explorer_switch_cannot_override_manual_navigation_or_reopen_after_close(bool close)
    {
        await _navigation.HandleAsync(new(PreviewIntent.Open, ["a.txt"]));
        _navigation.Post(new(PreviewIntent.Switch, ["stale.txt"]));
        (await NextCallbackAsync())(); // Native callback schedules the debounced switch.
        Action stale = await NextCallbackAsync();

        if (close)
            await _navigation.CloseAsync();
        else
            await _navigation.OpenWindowAsync("manual.txt");
        int generation = _coordinator.Session.Generation;
        stale();

        Assert.Equal(generation, _coordinator.Session.Generation);
        Assert.Equal(close ? null : "manual.txt", _coordinator.Session.ActivePath);
        Assert.Equal(!close, _window.IsVisible);
        Assert.DoesNotContain("stale.txt", _window.Presented);
    }

    [Fact]
    public async Task Reload_after_timeout_clears_retry_state_and_preserves_Explorer_focus()
    {
        await _navigation.HandleAsync(new(PreviewIntent.Open, ["a.txt"]));
        _window.Response = _ => Task.FromException<ControlMessage>(new TimeoutException());
        await _navigation.HandleAsync(new(PreviewIntent.Switch, ["failed.txt"]));
        Assert.Equal("failed.txt", _window.Errors.RetryPath);
        var error = _coordinator.Session.ErrorContext!.Value;

        _window.Response = null;
        await _navigation.HandleAsync(new(PreviewIntent.Reload, []));

        Assert.Equal(["a.txt", "failed.txt"], _window.Presented);
        Assert.Equal([true, false], _window.Activations);
        Assert.Equal(["request-1", "request-2"], _window.Closed);
        Assert.False(_coordinator.Session.IsCurrentError(error));
        Assert.Null(_window.Errors.RetryPath);
        Assert.Equal(PreviewNavigationSource.ExplorerSwitch, _coordinator.Session.Source);
    }

    [Fact]
    public async Task Manual_navigation_ignores_the_old_Explorer_anchor_but_accepts_a_new_selection()
    {
        await _navigation.HandleAsync(new(PreviewIntent.Open, ["anchor.txt"]));
        await _navigation.OpenWindowAsync("manual.txt");
        await _navigation.HandleAsync(new(PreviewIntent.Switch, ["anchor.txt"]));
        Assert.Equal("manual.txt", _coordinator.Session.CurrentPath);
        Assert.Equal(PreviewNavigationSource.WindowNavigation, _coordinator.Session.Source);

        await _navigation.HandleAsync(new(PreviewIntent.Switch, ["next.txt"]));
        Assert.Equal(["anchor.txt", "manual.txt", "next.txt"], _window.Presented);
        Assert.Equal([true, true, false], _window.Activations);
        Assert.Equal(["request-1", "request-2"], _window.Closed);
        Assert.Equal("next.txt", _coordinator.Session.ExplorerAnchorPath);
    }

    [Fact]
    public async Task Confirmed_focus_loss_closes_once_and_invalidates_a_pending_switch()
    {
        await _navigation.HandleAsync(new(PreviewIntent.Open, ["a.txt"]));
        var focus = new PreviewFocusLossController(
            _coordinator.Session, _dispatcher.Writer.TryWrite,
            () => new(true, _window.IsVisible, false, false), _navigation.QueueCloseIntent);
        _navigation.Post(new(PreviewIntent.Switch, ["stale.txt"]));
        (await NextCallbackAsync())();
        Action stale = await NextCallbackAsync();
        focus.OnActivationChanged(false);
        focus.OnActivationChanged(false);
        (await NextCallbackAsync())();
        stale();

        Assert.False(_window.IsVisible);
        Assert.False(_dispatcher.Reader.TryRead(out _));
        Assert.Equal(["request-1"], _window.Closed);
        Assert.Null(_coordinator.Session.ActivePath);
    }

    private Task<Action> NextCallbackAsync()
        => _dispatcher.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

    private static PreviewReady Ready(string id)
        => new(id, "text", "Text", 1, 1) { TextContent = "sample" };

    private sealed class Entry : IDisposable
    {
        public int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }

    private sealed class WindowTarget(PreviewCoordinator coordinator) : IPreviewNavigationTarget, IPreviewFileProbe, IPreviewPresentationView
    {
        private int _requests;
        private readonly PreviewPresentationController _presentation =
            new(coordinator, new PdfTextController((_, _, _, _) => throw new NotSupportedException()));

        public PreviewErrorController Errors { get; } = new(coordinator);
        public TaskCompletionSource WaitingForStartup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Startup { get; set; } = Task.CompletedTask;
        public Task CloseCompletion { get; set; } = Task.CompletedTask;
        public Func<string, Task<ControlMessage>>? Response { get; set; }
        public List<string> Events { get; } = [];
        public List<string> Presented { get; } = [];
        public List<bool> Activations { get; } = [];
        public List<string> Closed { get; } = [];
        public bool IsVisible { get; private set; }
        public bool IsActiveForClose => IsVisible;
        public bool ReducedMotion => false;
        public bool SupportsHandleProbe => false;
        public PreviewInputPreparer Inputs => new(this);
        public FileProbe ProbeFile(string path) => new(path, ".txt", []) { Kind = "text" };
        public FileProbe ProbeFileHandle(SafeFileHandle sourceHandle, long expectedLength, string logicalPath)
            => throw new NotSupportedException();

        public void FollowExplorer(nint window, nint view, bool usePrimaryFallback) { }
        public void ShowLoading(string path) => IsVisible = true;
        public void CancelFrameCallbacks() => Events.Add("cancel-frames");
        public void ResetPreview() => Events.Add("reset:" + coordinator.Session.CurrentRequestId);

        public void HidePreviewWindow()
        {
            Events.Add("hide:" + (coordinator.Session.ActivePath ?? "empty"));
            IsVisible = false;
        }

        public Task<CloudFileAvailability?> EnsureAvailableAsync(PreviewSessionSnapshot session, CloudFileAvailability availability)
            => Task.FromResult<CloudFileAvailability?>(CloudFileAvailability.Local);

        public Task EnsureHostAsync(PreviewRoute route, CancellationToken token)
        {
            Task startup = Startup;
            if (!startup.IsCompleted)
                WaitingForStartup.TrySetResult();
            return startup;
        }

        public PreviewHostOpen BeginHost(PreparedPreviewInput input, PreviewRouteDecision decision)
        {
            string id = $"request-{++_requests}";
            return new(id, Response?.Invoke(id) ?? Task.FromResult<ControlMessage>(Ready(id)), closed =>
            {
                Closed.Add(closed);
                Events.Add("close:" + closed);
                return CloseCompletion;
            });
        }

        public void Present(PreviewSessionSnapshot session, PreparedPreviewInput input, PreviewReady ready, PreviewRouteDecision decision)
            => _presentation.Present(this, session, input, ready, decision, (_, _) => throw new NotSupportedException());

        public void Render(PreviewRenderer renderer, PreviewReady ready)
        {
            if (renderer != PreviewRenderer.Text)
                throw new InvalidOperationException("Unexpected renderer.");
            Presented.Add(coordinator.Session.CurrentPath!);
        }

        public void Reveal(bool activate) => Activations.Add(activate);

        public void RenderAnimation(PreviewReady ready, string path, NativeAnimationFrames frames, long elapsed)
            => throw new NotSupportedException();

        public void ShowFailure(PreviewSessionSnapshot session, PreviewFailure failure)
            => Errors.TryBind(session, failure, null, out _);

        public void ZoomBy(double factor) => throw new NotSupportedException();
        public void ToggleFullscreen() => throw new NotSupportedException();
        public Task<PreviewReady?> LoadContentAsync(PreviewSessionSnapshot session, FileProbe probe, PreviewRoute route)
            => throw new NotSupportedException();
        public Task<bool> TryCloudThumbnailAsync(PreviewSessionSnapshot session, string requestId)
            => throw new NotSupportedException();
    }
}
