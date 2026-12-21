using System.Collections.Concurrent;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

// Open and close are serialized by the control loop. Once leased, a child read can
// finish after its parent closes. Only its own close or host shutdown cancels it.
internal sealed class ImageMetadataScheduler(
    Func<ControlMessage, CancellationToken, Task> send,
    Func<RetainedRasterSourceLease, CancellationToken, Task<NativeImageMetadataResult>>? reader = null)
{
    private readonly Func<RetainedRasterSourceLease, CancellationToken, Task<NativeImageMetadataResult>> read = reader ?? ReadAsync;
    private readonly ConcurrentDictionary<string, ImageMetadataRequestState> metadataRequests = new();
    private static readonly TimeSpan imageMetadataTimeout = TimeSpan.FromMilliseconds(1500);

    public async Task OpenAsync(PreviewImageMetadataOpen metadata, RasterPreviewSession? metadataParent)
    {
        if (metadataParent is null
            || !metadataParent.TryAcquire(
                RetainedRasterOperations.Metadata,
                out RetainedRasterSourceLease? metadataLease)
            || metadataLease is null)
        {
            await send(new PreviewError(
                metadata.RequestId,
                "Image metadata source is no longer available."), CancellationToken.None);
            return;
        }

        var request = new ImageMetadataRequestState(metadata.RequestId, metadataLease);
        if (!metadataRequests.TryAdd(metadata.RequestId, request))
        {
            request.Dispose();
            await send(new PreviewError(
                metadata.RequestId,
                "Image metadata request is already active."), CancellationToken.None);
            return;
        }

        request.Worker = Task.Run(() => RunAsync(metadata, request));
    }

    private static async Task<NativeImageMetadataResult> ReadAsync(RetainedRasterSourceLease source, CancellationToken token)
    {
        Task<NativeImageMetadataResult> nativeTask =
            NativeImageMetadataReader.TryReadHandleAsync(
                source.Handle,
                source.Length,
                source.LogicalName,
                imageMetadataTimeout,
                token);
        Task<ImageMetadata?> propertyHandlerTask =
            WindowsPropertyHandlerMetadataReader.TryReadHandleAsync(
                source.Handle,
                source.Length,
                source.LogicalName,
                imageMetadataTimeout,
                token);
        Task<ImageMetadata?> systemTask =
            SystemImageMetadataReader.TryReadHandleAsync(
                source.Handle,
                source.Length,
                source.LogicalName,
                imageMetadataTimeout,
                token);
        await Task.WhenAll(nativeTask, propertyHandlerTask, systemTask);
        NativeImageMetadataResult result = await nativeTask;
        ImageMetadata? metadataResult = SystemImageMetadataReader.Merge(
            WindowsPropertyHandlerMetadataReader.Merge(
                result.Metadata,
                await propertyHandlerTask),
            await systemTask);
        return result with { Metadata = metadataResult };
    }

    private async Task RunAsync(PreviewImageMetadataOpen metadata, ImageMetadataRequestState request)
    {
        try
        {
            NativeImageMetadataResult result = await read(request.Source, request.Cancellation.Token);
            request.Cancellation.Token.ThrowIfCancellationRequested();
            if (!metadataRequests.TryGetValue(metadata.RequestId, out var current)
                || !ReferenceEquals(current, request))
            {
                return;
            }

            ControlMessage response = result.Metadata is { } value
                ? new PreviewImageMetadataReady(metadata.RequestId, metadata.PreviewRequestId, value)
                : new PreviewError(metadata.RequestId, result.IsSupported
                    ? NativeImageMetadataReader.DescribeStatus(result.Status)
                    : "Image metadata is not available in this RasterHost.");
            await send(response, request.Cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            DiagLog.Write(
                "RasterHost",
                $"image metadata canceled: request={metadata.RequestId} parent={metadata.PreviewRequestId}");
        }
        catch (Exception ex)
        {
            DiagLog.Write(
                "RasterHost",
                $"image metadata failed: request={metadata.RequestId} parent={metadata.PreviewRequestId}: {ex}");
            if (metadataRequests.TryGetValue(metadata.RequestId, out var current)
                && ReferenceEquals(current, request)
                && !request.Cancellation.IsCancellationRequested)
            {
                try
                {
                    await send(new PreviewError(
                        metadata.RequestId,
                        "Image metadata extraction failed."),
                        request.Cancellation.Token);
                }
                catch { }
            }
        }
        finally
        {
            metadataRequests.TryRemove(new KeyValuePair<string, ImageMetadataRequestState>(metadata.RequestId, request));
            request.Dispose();
        }
    }

    public async Task CloseAsync(string requestId)
    {
        if (metadataRequests.TryRemove(requestId, out ImageMetadataRequestState? request))
        {
            request.Cancel();
            await request.Worker;
        }
    }

    public Task CancelAndDrainAsync()
    {
        ImageMetadataRequestState[] remainingMetadataRequests = metadataRequests.Values.ToArray();
        foreach (ImageMetadataRequestState request in remainingMetadataRequests)
        {
            metadataRequests.TryRemove(request.RequestId, out _);
            request.Cancel();
        }
        return DrainMetadataWorkersAsync(remainingMetadataRequests);
    }

    private static async Task DrainMetadataWorkersAsync(ImageMetadataRequestState[] requests)
    {
        if (requests.Length == 0)
            return;

        // Metadata workers honor their own cancellation and 1.5s reader timeouts, but every terminal
        // drain needs a hard budget: an unbounded await here would keep the host alive indefinitely
        // if a reader stalls inside a native call under load.
        TimeSpan budget = TimeSpan.FromSeconds(10);
        try
        {
            await Task.WhenAll(requests.Select(static request => request.Worker))
                .WaitAsync(budget);
        }
        catch (TimeoutException)
        {
            DiagLog.Write(
                "RasterHost",
                $"metadata worker drain timed out; exiting host: workers={requests.Length}");
            SupervisedHostProcessPolicy.ExitImmediately(31);
        }
        catch (Exception ex)
        {
            DiagLog.Write("RasterHost", "metadata worker drain observed a failed task: " + ex);
        }
    }

    private sealed class ImageMetadataRequestState(
        string requestId,
        RetainedRasterSourceLease source) : IDisposable
    {
        private int _disposed;

        public string RequestId { get; } = requestId;
        public RetainedRasterSourceLease Source { get; } = source;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Worker { get; set; } = Task.CompletedTask;

        public void Cancel()
        {
            try { Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Source.Dispose();
            Cancellation.Dispose();
        }
    }
}
