using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>
/// Decodes one neighboring image ahead of time. It has its own single slot, so it never takes one
/// from the image being opened, and a newer prefetch or an open of another image stops it.
/// </summary>
internal sealed class ImagePrefetcher(DecodedImageCache decoded, TimeSpan? timeout = null)
{
    internal const long MaxSourceBytes = 64L * 1024 * 1024;
    // Only the embedded preview of a RAW file is read, which is far smaller than the file.
    private const long MaxCameraRawBytes = 256L * 1024 * 1024;

    internal static bool AcceptsSource(string logicalName, long length)
        => length > 0 && length <= (ImageCodecPolicy.IsCameraRaw(Path.GetExtension(logicalName))
            ? MaxCameraRawBytes
            : MaxSourceBytes);

    private sealed record Running(
        DecodedImageKey Key, Task<NativeDecodedImage?> Result, CancellationTokenSource Deadline);

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim _slot = new(1, 1);
    private CancellationTokenSource? _latest;
    private Running? _running;

    public async Task<bool> RunAsync(DecodedImageKey key, Func<CancellationToken, Task<NativeDecodedImage?>> decode)
    {
        // Not disposed: an open may still cancel it. Its timer ends by itself.
        var deadline = new CancellationTokenSource(_timeout);
        Interlocked.Exchange(ref _latest, deadline)?.Cancel();
        try
        {
            await _slot.WaitAsync(deadline.Token);
            if (decoded.Find(key) is not null)
            {
                _slot.Release();
                return true;
            }

            Task<NativeDecodedImage?> worker = Task.Run(() => decode(deadline.Token), CancellationToken.None);
            _ = ReleaseSlotWhenDoneAsync(worker);
            // Publish before the first wait, so an open that follows this request always finds it.
            var running = new Running(key, worker.WaitAsync(deadline.Token), deadline);
            Volatile.Write(ref _running, running);
            try
            {
                if (await running.Result is not { } image)
                    return false;
                decoded.Store(key, image);
                return true;
            }
            finally
            {
                Interlocked.CompareExchange(ref _running, null, running);
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            DiagLog.Write("RasterHost", "image prefetch failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// A kept or still running decode of exactly this image. Null means the caller decodes it.
    /// A running decode of another image is stopped because the user went elsewhere.
    /// </summary>
    public async Task<NativeDecodedImage?> FindAsync(DecodedImageKey key, CancellationToken token)
    {
        if (Volatile.Read(ref _running) is { } running)
        {
            if (running.Key != key)
            {
                running.Deadline.Cancel();
            }
            else
            {
                try
                {
                    if (await running.Result.WaitAsync(token) is { } image)
                        return image;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // The caller's own decode reports the outcome.
                }
            }
        }
        return decoded.Find(key);
    }

    public void Cancel() => Volatile.Read(ref _latest)?.Cancel();

    // Windows may ignore cancellation. The slot stays taken until the decode really returns.
    private async Task ReleaseSlotWhenDoneAsync(Task worker)
    {
        try { await worker; }
        catch { /* RunAsync observed the result, or already stopped waiting for it. */ }
        finally { _slot.Release(); }
    }
}
