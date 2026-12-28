using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>Recognizes text for one request at a time. A newer one replaces the older one.</summary>
internal sealed class ImageTextScheduler(
    Func<ControlMessage, Task> send,
    Func<RetainedRasterSourceLease, ImageRegion, int, CancellationToken, Task<ImageText?>> recognize,
    Action<Task> trackWorker)
{
    private sealed record Request(string Id, CancellationTokenSource Cancellation);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _slot = new(1, 1);
    private Request? _current;

    /// <summary>Takes ownership of the lease, even when superseded before recognition starts.</summary>
    public void Start(PreviewImageTextOpen open, RetainedRasterSourceLease source)
    {
        var request = new Request(open.RequestId, new CancellationTokenSource());
        lock (_gate)
        {
            Request? previous = _current;
            _current = request;
            previous?.Cancellation.Cancel();
        }
        trackWorker(WaitAndRunAsync(open, source, request));
    }

    public void Close(string requestId)
    {
        lock (_gate)
        {
            if (_current?.Id == requestId)
                _current.Cancellation.Cancel();
        }
    }

    public void Cancel()
    {
        lock (_gate)
            _current?.Cancellation.Cancel();
    }

    private async Task WaitAndRunAsync(PreviewImageTextOpen open, RetainedRasterSourceLease source, Request request)
    {
        CancellationToken token = request.Cancellation.Token;
        bool acquired = false;
        try
        {
            // Cancellation can take time inside a codec. Only the newest waiter remains
            // eligible, and it must wait until the previous worker releases its pixels.
            await _slot.WaitAsync(token);
            acquired = true;
            await Task.Run(() => RunAsync(open, source, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            source.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_current, request))
                    _current = null;
                request.Cancellation.Dispose();
            }
            if (acquired)
                _slot.Release();
        }
    }

    private async Task RunAsync(PreviewImageTextOpen open, RetainedRasterSourceLease source, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            ImageText? text = await recognize(source, open.Region, open.QuarterTurns, token);
            token.ThrowIfCancellationRequested();
            if (text?.IsValid() == false)
                throw new InvalidDataException("the recognized text is out of bounds");
            var reply = ImageTextReply.Fit(new PreviewImageTextReady(open.RequestId, open.PreviewRequestId, text), token);
            token.ThrowIfCancellationRequested();
            await send(reply);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // The text itself is private and stays out of the log.
            DiagLog.Write("RasterHost", "text recognition failed: " + ex.GetType().Name + " " + ex.HResult.ToString("X8"));
            await send(new PreviewError(open.RequestId, "The text could not be recognized."));
        }
        finally
        {
            // As after a copy, the pixels would stay for hours in an idle host.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive);
        }
    }
}
