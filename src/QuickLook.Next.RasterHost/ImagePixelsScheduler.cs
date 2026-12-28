using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>
/// Decodes one image, or a part of it, at full size for the clipboard. A copy may outlive its preview,
/// because the lease keeps the source open.
/// </summary>
internal sealed class ImagePixelsScheduler(
    Func<ControlMessage, Task> send,
    Func<RetainedRasterSourceLease, ImageRegion?, CancellationToken, Task<NativeDecodedImage?>> decode,
    Action<Task> trackWorker)
{
    private readonly SharedPixelsSender _sender = new(send);

    /// <summary>Takes ownership of the lease.</summary>
    public void Start(PreviewImagePixelsOpen open, RetainedRasterSourceLease source)
        => trackWorker(RunAsync(open, source));

    public void Close(string requestId) => _sender.Close(requestId);

    public void Cancel() => _sender.Cancel();

    private async Task RunAsync(PreviewImagePixelsOpen open, RetainedRasterSourceLease source)
    {
        await _sender.Start(open.RequestId, open.PreviewRequestId, async token =>
        {
            using (source)
                return await decode(source, open.Region, token);
        }).ConfigureAwait(false);
        // A phone photo leaves about 200 MB of dead pixels, and an idle host may not collect for hours.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive);
    }
}
