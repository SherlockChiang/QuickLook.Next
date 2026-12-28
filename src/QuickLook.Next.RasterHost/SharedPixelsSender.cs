using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>
/// Hands pixels to the App in an anonymous section. A newer request replaces the older one, and its
/// section lives only until the App acknowledges it.
/// </summary>
internal sealed class SharedPixelsSender(Func<ControlMessage, Task> send)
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

    /// <summary>Always answers, unless the request was closed or replaced meanwhile.</summary>
    /// <param name="draw">Runs on a worker thread.</param>
    public Task Start(string requestId, string previewRequestId, Func<CancellationToken, Task<NativeDecodedImage?>> draw)
    {
        var request = new Request(requestId);
        Interlocked.Exchange(ref _current, request)?.Dispose();
        return Task.Run(() => RunAsync(previewRequestId, draw, request));
    }

    public void Close(string requestId)
    {
        if (Volatile.Read(ref _current) is { } request && request.Id == requestId
            && Interlocked.CompareExchange(ref _current, null, request) == request)
            request.Dispose();
    }

    public void Cancel() => Interlocked.Exchange(ref _current, null)?.Dispose();

    private async Task RunAsync(
        string previewRequestId, Func<CancellationToken, Task<NativeDecodedImage?>> draw, Request request)
    {
        try
        {
            NativeDecodedImage? image = await draw(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (image is null || !ImageCopyBudget.IsValid(image.Width, image.Height)
                || image.Bgra.Length != image.Width * image.Height * 4)
                throw new InvalidDataException("no pixels");

            var section = SharedSectionOwner.Create(image.Bgra.Length);
            using (SharedSectionView view = section.MapWritable())
                image.Bgra.CopyTo(view.WritableBytes);
            if (!request.TryAttach(section))
            {
                section.Dispose();
                return;
            }
            await send(new PreviewImagePixelsReady(
                request.Id, previewRequestId, section.Handle.DangerousGetHandle().ToInt64(), image.Width, image.Height));
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("RasterHost", "image pixels failed: " + ex.Message);
            Close(request.Id);
            await send(new PreviewError(request.Id, "Image pixels are not available.")
            {
                Code = ex is TimeoutException ? PreviewErrorCodes.TimedOut : null,
            });
        }
    }
}
