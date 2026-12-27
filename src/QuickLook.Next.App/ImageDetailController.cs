using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal interface IImageRegionHost
{
    bool HdrDisplayEnabled { get; }
    bool ImageRegionSupported { get; }
    Task OpenImageRegionAsync(PreviewImageRegionOpen open, CancellationToken cancellationToken);
    Task CloseImageRegionAsync(PreviewImageRegionClose close);
}

internal interface IImageDetailTarget
{
    /// <summary>Null while no whole-image surface is shown.</summary>
    ImageDetailView? DetailView { get; }
    /// <summary>Largest region this surface format allows; HDR pixels are twice as large.</summary>
    long MaxDetailPixels { get; }
    /// <summary>Consumes the surface handle in every case.</summary>
    bool AttachDetail(PreviewSurface surface, ImageRegion region);
    void ClearDetail();
}

/// <summary>
/// UI dispatcher only. After zooming, panning or resizing settles, asks for the visible part of a
/// large image at its own resolution. Failures leave the whole-image surface on screen.
/// </summary>
internal sealed class ImageDetailController(
    PreviewSession session,
    CancellationToken lifetime,
    Func<IImageRegionHost?> getHost,
    IImageDetailTarget target,
    TimeSpan? settleDelay = null)
{
    private readonly TimeSpan _settleDelay = settleDelay ?? TimeSpan.FromMilliseconds(120);
    private string? _requestId;
    private string? _unavailableRequestId;
    private long _generation;
    private (long Generation, ImageRegion Region)? _requested;
    private (long Generation, ImageRegion Region)? _shown;
    private CancellationTokenSource? _pending;

    /// <summary>Raised when this image cannot be decoded in parts, so a larger whole decode can help.</summary>
    public event Action? Unavailable;

    /// <summary>True while this controller, not a larger whole-image decode, sharpens the view.</summary>
    public bool Handles(string? requestId)
        => requestId is not null
            && requestId != _unavailableRequestId
            && getHost() is { ImageRegionSupported: true }
            && target.DetailView is { } view
            && ImageDetailPolicy.IsNeeded(view);

    public void Clear()
    {
        _pending?.Cancel();
        _pending = null;
        ReleaseAll();
        _requestId = null;
        _unavailableRequestId = null;
    }

    /// <summary>The whole-image surface was replaced, so an overlay in the old format is wrong.</summary>
    public Task OnImageReplacedAsync()
    {
        ReleaseAll();
        return ScheduleAsync();
    }

    /// <summary>
    /// A new host took over this image. The lost one never answers its request, and what failed
    /// while there was no host can work now. The shown region stays on screen.
    /// </summary>
    public Task OnHostReplacedAsync(string requestId)
    {
        if (requestId != _requestId || !session.IsCurrentRequest(requestId))
            return Task.CompletedTask;
        _requested = null;
        _unavailableRequestId = null;
        return ScheduleAsync();
    }

    public async Task ScheduleAsync()
    {
        if (session.CurrentRequestId is not { } requestId)
            return;
        if (_requestId != requestId)
        {
            ReleaseAll();
            _requestId = requestId;
        }

        _pending?.Cancel();
        _pending = null;
        if (!Handles(requestId))
        {
            // Zoomed back out: the whole-image surface is sharp again.
            ReleaseAll();
            return;
        }
        if (IsSatisfied())
        {
            // Panned back onto the shown region: a pending one for elsewhere is no longer wanted.
            if (IsCovered(_shown))
                CancelRequested();
            return;
        }

        using var delay = CancellationTokenSource.CreateLinkedTokenSource(session.Token, lifetime);
        _pending = delay;
        long generation = 0;
        try
        {
            await Task.Delay(_settleDelay, delay.Token);
            if (delay.IsCancellationRequested || !session.IsCurrentRequest(requestId)
                || !Handles(requestId) || IsSatisfied()
                || getHost() is not { } host || target.DetailView is not { } view
                || ImageDetailPolicy.Plan(view, target.MaxDetailPixels) is not { } region)
                return;

            CancelRequested();
            // Only debounce the wait. A second view covered by this region needs the same send.
            _pending = null;
            generation = ++_generation;
            _requested = (generation, region);
            DiagLog.Write("App", $"image region requested; request={requestId}; generation={generation}; " +
                $"scaled={region.ScaledWidth}x{region.ScaledHeight}; rect={region.X},{region.Y},{region.Width}x{region.Height}");
            await host.OpenImageRegionAsync(
                new PreviewImageRegionOpen(requestId, generation, host.HdrDisplayEnabled, region), delay.Token);
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested)
        {
            if (_requested?.Generation == generation)
                CancelRequested();
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "image region request failed: " + ex.Message);
            if (_requested?.Generation == generation)
                OnFailed(new PreviewImageRegionError(requestId, generation));
        }
        finally
        {
            if (ReferenceEquals(_pending, delay))
                _pending = null;
        }
    }

    /// <summary>Takes ownership of the surface handle.</summary>
    public void OnSurface(PreviewSurface surface, Action<nint> closeSharedHandle)
    {
        if (_requested is not { } requested
            || surface.RegionGeneration != requested.Generation
            || surface.RequestId != _requestId
            || !session.IsCurrentRequest(surface.RequestId))
        {
            closeSharedHandle((nint)surface.SharedHandle);
            Release(surface.RequestId, surface.RegionGeneration);
            return;
        }

        if (surface.Width != requested.Region.Width || surface.Height != requested.Region.Height)
        {
            closeSharedHandle((nint)surface.SharedHandle);
            OnFailed(new PreviewImageRegionError(surface.RequestId, surface.RegionGeneration));
            return;
        }
        if (!target.AttachDetail(surface, requested.Region))
        {
            OnFailed(new PreviewImageRegionError(surface.RequestId, surface.RegionGeneration));
            return;
        }
        _requested = null;
        if (_shown is { } previous)
            Release(surface.RequestId, previous.Generation);
        _shown = requested;
        DiagLog.Write("App", $"image region shown; request={surface.RequestId}; generation={surface.RegionGeneration}; size={surface.Width}x{surface.Height}");
    }

    public void OnFailed(PreviewImageRegionError error)
    {
        Release(error.RequestId, error.RegionGeneration);
        if (error.RequestId != _requestId || _requested?.Generation != error.RegionGeneration)
            return;
        DiagLog.Write("App", $"image region unavailable; request={error.RequestId}; generation={error.RegionGeneration}");
        _requested = null;
        if (!session.IsCurrentRequest(error.RequestId) || session.Token.IsCancellationRequested || lifetime.IsCancellationRequested)
            return;
        _unavailableRequestId = error.RequestId;
        ReleaseAll();
        Unavailable?.Invoke();
    }

    private bool IsSatisfied() => IsCovered(_shown) || IsCovered(_requested);

    private bool IsCovered((long Generation, ImageRegion Region)? region)
        => region is { } known && target.DetailView is { } view && ImageDetailPolicy.Covers(known.Region, view);

    private void CancelRequested()
    {
        if (_requested is { } requested && _requestId is { } requestId)
            Release(requestId, requested.Generation);
        _requested = null;
    }

    private void ReleaseAll()
    {
        CancelRequested();
        if (_shown is not { } shown)
            return;
        _shown = null;
        target.ClearDetail();
        if (_requestId is { } requestId)
            Release(requestId, shown.Generation);
    }

    private void Release(string requestId, long generation)
    {
        if (generation > 0 && getHost() is { ImageRegionSupported: true } host)
            _ = host.CloseImageRegionAsync(new PreviewImageRegionClose(requestId, generation));
    }
}
