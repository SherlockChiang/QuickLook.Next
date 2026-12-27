using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal interface IImageRefreshHost
{
    bool HdrDisplayEnabled { get; }
    bool ImageRefreshSupported { get; }
    Task RefreshImageAsync(PreviewImageRefresh refresh, CancellationToken cancellationToken);
    Task CloseImageRefreshAsync(PreviewImageRefreshClose close);
}

// UI dispatcher only. Display changes and zoom gestures debounce independently but share
// one generation sequence and one displayed surface for the current preview.
internal sealed class ImageRefreshController(
    PreviewSession session,
    CancellationToken lifetime,
    Func<IImageRefreshHost?> getHost,
    Func<bool> isImageVisible,
    Func<(uint Width, uint Height)?> getLargerTarget)
{
    private enum Trigger { Display, Zoom }

    private readonly ImageDisplayRefreshState _state = new();
    private readonly Dictionary<Trigger, CancellationTokenSource> _pending = new();

    public void Begin(string requestId, bool hdrEnabled)
    {
        Clear();
        _state.Begin(requestId, hdrEnabled);
    }

    public void Clear()
    {
        _state.Clear();
        foreach (var pending in _pending.Values.ToArray())
            pending.Cancel();
        _pending.Clear();
    }

    /// <summary>A new host took over this image: ask again for what the lost one did not deliver.</summary>
    public Task OnHostReplacedAsync(string requestId)
    {
        _state.OnHostReplaced(requestId);
        return Task.WhenAll(ScheduleDisplayAsync(), ScheduleZoomAsync());
    }

    public Task ScheduleDisplayAsync() => ScheduleAsync(Trigger.Display);

    public Task ScheduleZoomAsync() => ScheduleAsync(Trigger.Zoom);

    private async Task ScheduleAsync(Trigger trigger)
    {
        if (session.CurrentRequestId is not { } requestId
            || getHost() is not { ImageRefreshSupported: true } host
            || !isImageVisible()
            || (trigger == Trigger.Zoom && getLargerTarget() is null))
            return;

        if (_pending.Remove(trigger, out var previous))
            previous.Cancel();
        using var delay = CancellationTokenSource.CreateLinkedTokenSource(session.Token, lifetime);
        _pending[trigger] = delay;
        try
        {
            await Task.Delay(trigger == Trigger.Display ? 100 : 150, delay.Token);
            if (delay.IsCancellationRequested || !session.IsCurrentRequest(requestId)
                || !ReferenceEquals(host, getHost()) || !host.ImageRefreshSupported || !isImageVisible())
                return;

            PreviewImageRefresh? refresh;
            if (trigger == Trigger.Zoom)
            {
                if (getLargerTarget() is not { } target)
                    return;
                refresh = _state.RequestLargerDecode(requestId, target.Width, target.Height);
                if (refresh is not null)
                    DiagLog.Write("App", $"image decode upgrade requested; request={requestId}; target={target.Width}x{target.Height}; generation={refresh.ImageGeneration}");
            }
            else
            {
                refresh = _state.Request(requestId, host.HdrDisplayEnabled);
            }

            if (refresh is not null)
                await host.RefreshImageAsync(refresh, delay.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"image refresh failed; trigger={trigger}: {ex.Message}");
        }
        finally
        {
            if (_pending.TryGetValue(trigger, out var current) && ReferenceEquals(current, delay))
                _pending.Remove(trigger);
        }
    }

    public bool CanAccept(PreviewSurface surface)
        => _state.CanAccept(surface, getHost()?.HdrDisplayEnabled == true);

    public void Commit(PreviewSurface surface)
    {
        if (_state.Commit(surface) is { } previous)
            Release(previous.RequestId, previous.ImageGeneration);
    }

    public void OnFailed(PreviewImageRefreshError error)
    {
        DiagLog.Write("App", $"image display refresh failed; request={error.RequestId}; generation={error.ImageGeneration}");
        Release(error.RequestId, error.ImageGeneration);
    }

    public void Release(string requestId, long generation)
    {
        if (generation > 0 && getHost() is { } host)
            _ = host.CloseImageRefreshAsync(new PreviewImageRefreshClose(requestId, generation));
    }
}
