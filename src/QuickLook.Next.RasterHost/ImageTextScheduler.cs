using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>Recognizes text for one request at a time. A newer one replaces the older one.</summary>
internal sealed class ImageTextScheduler(
    Func<ControlMessage, Task> send,
    Func<RetainedRasterSourceLease, ImageRegion, int, CancellationToken, Task<ImageText?>> recognize,
    Action<Task> trackWorker)
{
    private sealed record Request(string Id, CancellationTokenSource Cancellation);

    private Request? _current;

    /// <summary>Takes ownership of the lease.</summary>
    public void Start(PreviewImageTextOpen open, RetainedRasterSourceLease source)
    {
        var request = new Request(open.RequestId, new CancellationTokenSource());
        Interlocked.Exchange(ref _current, request)?.Cancellation.Cancel();
        trackWorker(Task.Run(async () =>
        {
            await RunAsync(open, source, request.Cancellation.Token);
            // As after a copy, the pixels would stay for hours in an idle host.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive);
        }));
    }

    public void Close(string requestId)
    {
        if (Volatile.Read(ref _current) is { } request && request.Id == requestId
            && Interlocked.CompareExchange(ref _current, null, request) == request)
            request.Cancellation.Cancel();
    }

    public void Cancel() => Interlocked.Exchange(ref _current, null)?.Cancellation.Cancel();

    private async Task RunAsync(PreviewImageTextOpen open, RetainedRasterSourceLease source, CancellationToken token)
    {
        try
        {
            ImageText? text;
            using (source)
                text = await recognize(source, open.Region, open.QuarterTurns, token);
            token.ThrowIfCancellationRequested();
            if (text?.IsValid() == false)
                throw new InvalidDataException("the recognized text is out of bounds");
            await send(new PreviewImageTextReady(open.RequestId, open.PreviewRequestId, text));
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
    }
}
