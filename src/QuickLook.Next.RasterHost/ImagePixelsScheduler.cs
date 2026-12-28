using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>
/// Decodes one image, or a part of it, at full size for the clipboard. A newer request replaces the older one, and
/// its section lives only until the App acknowledges it. A copy may outlive its preview, because
/// the lease keeps the source open.
/// </summary>
internal sealed class ImagePixelsScheduler(
    Func<ControlMessage, Task> send,
    Func<RetainedRasterSourceLease, ImageRegion?, CancellationToken, Task<NativeDecodedImage?>> decode,
    Action<Task> trackWorker)
{
    private sealed class Request(string id) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private SharedSectionOwner? _section;
        private bool _closed;

        public string Id { get; } = id;
        public CancellationToken Token => _cancellation.Token;

        /// <summary>Takes the section unless the request was closed or replaced meanwhile.</summary>
        public bool TryAttach(SharedSectionOwner section)
        {
            lock (_cancellation)
            {
                if (_closed)
                    return false;
                _section = section;
                return true;
            }
        }

        public void Dispose()
        {
            lock (_cancellation)
            {
                if (_closed)
                    return;
                _closed = true;
                _section?.Dispose();
            }
            _cancellation.Cancel();
        }
    }

    private Request? _current;

    /// <summary>Takes ownership of the lease.</summary>
    public void Start(PreviewImagePixelsOpen open, RetainedRasterSourceLease source)
    {
        var request = new Request(open.RequestId);
        Interlocked.Exchange(ref _current, request)?.Dispose();
        trackWorker(Task.Run(async () =>
        {
            await RunAsync(open, source, request);
            // A phone photo leaves about 200 MB of dead pixels, and an idle host may not collect for hours.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive);
        }));
    }

    public void Close(string requestId)
    {
        if (Volatile.Read(ref _current) is { } request && request.Id == requestId
            && Interlocked.CompareExchange(ref _current, null, request) == request)
            request.Dispose();
    }

    public void Cancel() => Interlocked.Exchange(ref _current, null)?.Dispose();

    private async Task RunAsync(PreviewImagePixelsOpen open, RetainedRasterSourceLease source, Request request)
    {
        try
        {
            NativeDecodedImage? image;
            using (source)
                image = await decode(source, open.Region, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (image is null || !ImageCopyBudget.IsValid(image.Width, image.Height)
                || image.Bgra.Length != image.Width * image.Height * 4)
                throw new InvalidDataException("no copyable pixels");

            var section = SharedSectionOwner.Create(image.Bgra.Length);
            using (SharedSectionView view = section.MapWritable())
                image.Bgra.CopyTo(view.WritableBytes);
            if (!request.TryAttach(section))
            {
                section.Dispose();
                return;
            }
            await send(new PreviewImagePixelsReady(
                open.RequestId, open.PreviewRequestId, section.Handle.DangerousGetHandle().ToInt64(), image.Width, image.Height));
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("RasterHost", "image copy failed: " + ex.Message);
            Close(open.RequestId);
            await send(new PreviewError(open.RequestId, "Image pixels are not available."));
        }
    }
}
