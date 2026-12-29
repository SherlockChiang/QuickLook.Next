using System.IO;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal readonly record struct PreviewHostOpen(
    string RequestId, Task<ControlMessage> Completion, Func<string, Task> Close);

// Window-specific operations run on the dispatcher. The coordinator validates each
// asynchronous result before starting another host, committing a path or showing it.
internal interface IPreviewOpenTarget
{
    bool ReducedMotion { get; }
    PreviewInputPreparer Inputs { get; }
    void ShowLoading(string path);
    Task<CloudFileAvailability?> EnsureAvailableAsync(PreviewSessionSnapshot session, CloudFileAvailability availability);
    Task<PreviewReady?> LoadContentAsync(PreviewSessionSnapshot session, FileProbe probe, PreviewRoute route);
    Task EnsureHostAsync(PreviewRoute route, CancellationToken token);
    PreviewHostOpen BeginHost(PreparedPreviewInput input, PreviewRouteDecision decision);
    Task<bool> TryCloudThumbnailAsync(PreviewSessionSnapshot session, string requestId);
    void Present(PreviewSessionSnapshot session, PreparedPreviewInput input, PreviewReady ready, PreviewRouteDecision decision);
    void ShowFailure(PreviewSessionSnapshot session, PreviewFailure failure);
}

// UI dispatcher only. The host request and optional archive file belong to the same preview.
// A local preview can own the file even when it never starts a host request.
internal sealed class PreviewCoordinator
{
    private sealed record HostRequest(string Id, bool IsParser, Func<string, Task> Close);

    private HostRequest? _request;
    private IDisposable? _archiveEntry;

    public PreviewSession Session { get; } = new();
    public PreviewLifecycleTiming? Timing { get; private set; }
    public FileProbe? CurrentProbe { get; private set; }
    public CloudFileAvailability Availability { get; private set; } = CloudFileAvailability.Local;
    public bool MayRequireHydration => Availability != CloudFileAvailability.Local;
    public bool HasArchiveEntry => _archiveEntry is not null;

    /// <summary>What owns the shown file if it came out of an archive.</summary>
    public IDisposable? ArchiveEntry => _archiveEntry;
    public string? ParserRequestId => _request is { IsParser: true } parser && Session.IsCurrentRequest(parser.Id)
        ? parser.Id
        : null;

    public async Task OpenAsync(
        IPreviewOpenTarget target,
        string path,
        PreviewNavigationSource source,
        IDisposable? archiveEntry = null,
        long receivedAt = 0)
    {
        PreviewSessionSnapshot session = Session.Begin(path, source);
        Timing?.Cancel("superseded");
        var timing = new PreviewLifecycleTiming(session.Generation, source, path, receivedAt);
        Timing = timing;
        CurrentProbe = null;
        Availability = CloudFileAvailability.Local;
        using var trace = DiagLog.TraceScope("App", $"preview path source={source} gen={session.Generation} path={path}", 250);
        try
        {
            try
            {
                target.ShowLoading(path);
            }
            catch
            {
                // Loading resets the previous presenters before starting a new request.
                if (Session.IsCurrent(session))
                    await CloseCurrentAsync();
                throw;
            }
            if (!Session.IsCurrent(session)) return;
            Task close = CloseCurrentAsync();
            Task<CloudFileAvailability> check = Task.Run(() => CloudFileStatus.GetAvailability(path), session.Token);
            await Task.WhenAll(close, check);
            if (!Session.IsCurrent(session)) return;
            timing.Mark("availability-complete", $"availability={check.Result}");
            if (archiveEntry is not null)
            {
                AdoptArchiveEntry(archiveEntry);
                archiveEntry = null;
            }

            var availability = await target.EnsureAvailableAsync(session, check.Result);
            if (!Session.IsCurrent(session) || availability is null) return;
            Availability = availability.Value;
            bool mayRequireHydration = MayRequireHydration;
            var inputs = target.Inputs;
            using var input = await Task.Run(() => inputs.Prepare(path, mayRequireHydration), session.Token);
            if (!Session.IsCurrent(session)) return;
            FileProbe probe = input.Probe;
            CurrentProbe = probe;
            timing.Mark("probe-complete", $"authority={input.Authority}; kind={probe.Kind}; ext={probe.Extension}; size={probe.Size}");
            var decision = PreviewRoutePlanner.PlanForProbe(probe, mayRequireHydration, target.ReducedMotion);
            await DispatchAsync(target, session, input, decision, timing);
        }
        catch (OperationCanceledException)
        {
            timing.Complete("canceled");
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "preview failed: " + ex);
            if (!Session.IsCurrent(session)) return;
            PreviewFailure failure = ex switch
            {
                PreviewFailedException known => known.Failure,
                TimeoutException => new(PreviewFailureKind.TimedOut, true),
                IOException or ObjectDisposedException or InvalidOperationException => new(PreviewFailureKind.Service, true),
                _ => new(PreviewFailureKind.Content, false),
            };
            target.ShowFailure(session, failure);
            timing.Complete(ex is TimeoutException ? "timed-out" : "failed");
        }
        finally
        {
            archiveEntry?.Dispose();
        }
    }

    private async Task DispatchAsync(
        IPreviewOpenTarget target, PreviewSessionSnapshot session, PreparedPreviewInput input,
        PreviewRouteDecision decision, PreviewLifecycleTiming timing)
    {
        FileProbe probe = input.Probe;
        PreviewRoute route = decision.Route;
        if (route is PreviewRoute.Media or PreviewRoute.CloudMetadata or PreviewRoute.NativeThenRaster)
        {
            timing.Mark("route-selected", route switch
            {
                PreviewRoute.Media => "route=media",
                PreviewRoute.CloudMetadata => "route=cloud-metadata",
                _ => "route=native",
            });
            PreviewReady? ready = await target.LoadContentAsync(session, probe, route);
            if (!Session.IsCurrent(session)) return;
            if (ready is not null)
            {
                Session.CommitPath(session.Path);
                target.Present(session, input, ready, decision);
                return;
            }
            if (route != PreviewRoute.NativeThenRaster)
                throw new InvalidDataException("The selected preview provider returned no content.");
            decision = decision with { Route = PreviewRoute.RasterHost };
        }

        if (decision.PrepareAnimation)
            timing.Mark("route-selected", "route=animation; mode=native-frames");
        bool parser = decision.Route == PreviewRoute.ParserHost;
        timing.Mark("route-selected", parser ? "route=parser-host" : "route=raster-host");
        await target.EnsureHostAsync(decision.Route, session.Token);
        if (!Session.IsCurrent(session)) return;

        PreviewHostOpen request = target.BeginHost(input, decision);
        if (parser)
            RegisterParser(request.RequestId, request.Close);
        else
            RegisterRaster(request.RequestId, request.Close);
        Session.CommitPath(session.Path);
        ControlMessage result = await request.Completion.WaitAsync(session.Token);
        if (!Session.IsCurrent(session) || !Session.IsCurrentRequest(request.RequestId)) return;
        if (result is PreviewError failure && failure.RequestId != request.RequestId)
            throw new InvalidDataException("Unexpected host error request ID.");
        if (result is PreviewError error)
        {
            if (!parser && MayRequireHydration && !input.IsPinned
                && probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase))
            {
                if (await target.TryCloudThumbnailAsync(session, request.RequestId)) return;
                if (!Session.IsCurrent(session) || !Session.IsCurrentRequest(request.RequestId)) return;
            }
            target.ShowFailure(session, PreviewFailure.FromHost(error));
            return;
        }

        if (result is not PreviewReady hostReady || hostReady.RequestId != request.RequestId)
            throw new InvalidDataException("Unexpected host preview response.");
        target.Present(session, input, hostReady, decision);
    }

    public async Task ClosePreviewAsync(Action reset, Action hide)
    {
        Timing?.Cancel("closed");
        var closingSession = Session.BeginClose();
        try
        {
            reset();
        }
        finally
        {
            // A synchronous UI callback may already have opened a replacement.
            if (Session.IsCurrent(closingSession))
            {
                Task closing = CloseCurrentAsync();
                Session.Clear();
                Session.CancelOperation();
                CurrentProbe = null;
                Availability = CloudFileAvailability.Local;
                try { hide(); }
                finally { await closing; }
            }
        }
    }

    public void AdoptArchiveEntry(IDisposable entry)
    {
        if (_archiveEntry is not null)
            throw new InvalidOperationException("The previous archive entry is still in use.");
        _archiveEntry = entry;
    }

    public void RegisterParser(string id, Func<string, Task> close) => Register(new(id, true, close));

    public void RegisterRaster(string id, Func<string, Task> close) => Register(new(id, false, close));

    private void Register(HostRequest request)
    {
        if (_request is not null)
            throw new InvalidOperationException("The previous preview request is still active.");
        _request = request;
        Session.SetRequestId(request.Id);
    }

    public async Task CloseCurrentAsync(string? expectedId = null)
    {
        // Detach before yielding. A delayed close must never take a newer preview's file.
        HostRequest? request = _request;
        if (expectedId is not null && request?.Id != expectedId)
            return;

        _request = null;
        Session.SetRequestId(null);
        using IDisposable? entry = _archiveEntry;
        _archiveEntry = null;
        if (request is null)
            return;

        try
        {
            using var trace = DiagLog.TraceScope("App", $"close request={request.Id}", 100);
            await request.Close(request.Id).WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (TimeoutException)
        {
            DiagLog.Write("App", $"close timed out; request={request.Id}");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            DiagLog.Write("App", $"close ignored after host disconnect; request={request.Id}; {ex.GetType().Name}: {ex.Message}");
        }
    }
}
