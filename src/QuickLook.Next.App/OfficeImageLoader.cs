using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// Loads the pictures of the Office pages that are currently built, through the parser process.
/// Pages that leave the viewport give their pictures back. All members belong to the UI thread.
/// </summary>
internal sealed class OfficeImageLoader(
    DispatcherQueue dispatcher,
    Func<string, string, int, int, CancellationToken, Task<NativeRasterImage?>>? loadOfficeImage)
{
    private const int MaxOfficeImageReferences = NativeAbi.MaxOfficeImageReferences;
    private const long MaxRetainedPixelBytes = 256L * 1024 * 1024;
    private const int MinPicturePixels = 12;
    private const int MaxLegacyImageBase64Chars = 1024 * 1024;

    private OfficeImageLoadSession? _session;

    public void Start(string? parentPreviewRequestId)
    {
        Cancel();
        if (loadOfficeImage is not null && !string.IsNullOrWhiteSpace(parentPreviewRequestId))
            _session = new OfficeImageLoadSession(parentPreviewRequestId);
    }

    public void Cancel()
    {
        OfficeImageLoadSession? session = _session;
        _session = null;
        session?.Cancel();
    }

    /// <summary>Shows a picture as soon as it is decoded for <paramref name="scale"/> pixels per page unit.</summary>
    public async void Show(OfficePicture picture, double scale)
    {
        if (_session is not { } session)
            return;
        if (!TryGetOfficeImageReference(picture.Item, out string imageRef))
        {
            // Compatibility only for PreviewReady JSON produced by the previous protocol version.
            // Native Office layouts carry imageRef and are decoded out-of-process into BGRA.
            if (picture.Item.ImageBase64 is { Length: > 0 } inline && CreateImageSourceFromBase64(inline) is { } legacy)
                picture.Show(legacy);
            return;
        }

        int width = PixelEdge(picture.Width * scale);
        int height = PixelEdge(picture.Height * scale);
        do
        {
            try
            {
                if (session.GetOrAdd(imageRef, width, height, load => LoadAsync(session, load, imageRef)) is { } pending
                    && await pending is { } source
                    && ReferenceEquals(_session, session))
                {
                    picture.Show(source);
                }
                return;
            }
            catch (OperationCanceledException)
            {
                // A larger copy of the same picture may have taken over; it serves this place too.
            }
            catch (Exception ex)
            {
                DiagLog.Write("App", "Office layout image load failed: " + ex.Message);
                return;
            }
        }
        while (ReferenceEquals(_session, session) && session.IsLoading(imageRef));
    }

    /// <summary>Releases every picture that none of these pages' pictures use.</summary>
    public void Retain(IEnumerable<OfficePicture> pictures)
        => _session?.Retain(pictures.Select(static picture => picture.Item.ImageRef ?? "").ToHashSet(StringComparer.Ordinal));

    private static int PixelEdge(double pixels)
        => double.IsFinite(pixels)
            ? (int)Math.Clamp(Math.Ceiling(pixels), MinPicturePixels, NativeAbi.MaxOfficeImageDimension)
            : MinPicturePixels;

    private async Task<ImageSource?> LoadAsync(OfficeImageLoadSession session, OfficeImageLoad load, string imageRef)
    {
        CancellationToken token = load.Token;
        await session.DecodeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            NativeRasterImage? raster = await loadOfficeImage!(
                session.ParentPreviewRequestId,
                imageRef,
                load.Width,
                load.Height,
                token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return raster is null ? null : await CreateOnUiThreadAsync(session, load, raster).ConfigureAwait(false);
        }
        finally
        {
            session.DecodeGate.Release();
        }
    }

    private async Task<ImageSource?> CreateOnUiThreadAsync(
        OfficeImageLoadSession session,
        OfficeImageLoad load,
        NativeRasterImage raster)
    {
        var completion = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration =
            load.Token.Register(() => completion.TrySetCanceled(load.Token));
        if (!dispatcher.TryEnqueue(() =>
        {
            ImageSource? source = null;
            if (!load.Token.IsCancellationRequested
                && raster.Width is > 0 and <= NativeAbi.MaxOfficeImageDimension
                && raster.Height is > 0 and <= NativeAbi.MaxOfficeImageDimension
                && raster.Bgra.Length == raster.Width * raster.Height * 4
                && session.TryReserve(load, raster.Bgra.Length, MaxRetainedPixelBytes))
            {
                source = CreateImageSourceFromBgra(raster);
            }
            completion.TrySetResult(source);
        }))
        {
            return null;
        }
        return await completion.Task.ConfigureAwait(false);
    }

    private static ImageSource? CreateImageSourceFromBgra(NativeRasterImage raster)
    {
        try
        {
            var bitmap = new WriteableBitmap(raster.Width, raster.Height);
            using (Stream stream = bitmap.PixelBuffer.AsStream())
                stream.Write(raster.Bgra, 0, raster.Bgra.Length);
            bitmap.Invalidate();
            return bitmap;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "Office BGRA bitmap creation failed: " + ex.Message);
            return null;
        }
    }

    private static ImageSource? CreateImageSourceFromBase64(string base64)
    {
        if (base64.Length > MaxLegacyImageBase64Chars)
            return null;

        try
        {
            var bitmap = new BitmapImage();
            using var memory = new MemoryStream(Convert.FromBase64String(base64));
            bitmap.SetSource(memory.AsRandomAccessStream());
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetOfficeImageReference(OfficeLayoutItem item, out string imageRef)
    {
        imageRef = item.ImageRef ?? "";
        if (imageRef.Length == 0
            || item.ImageByteLength <= 0
            || item.ImageByteLength > NativeAbi.MaxOfficeImageSourceBytes
            || imageRef.IndexOf('\0') >= 0
            || imageRef.IndexOf('\\') >= 0
            || imageRef.IndexOf(':') >= 0
            || imageRef.StartsWith("/", StringComparison.Ordinal)
            || System.Text.Encoding.UTF8.GetByteCount(imageRef) > NativeAbi.MaxOfficeImageRefUtf8Bytes)
        {
            return false;
        }

        string[] segments = imageRef.Split('/');
        return segments.Length >= 3
            && segments[1] == "media"
            && !segments.Any(segment => segment.Length == 0 || segment is "." or "..")
            && segments[0] is "word" or "ppt" or "xl";
    }

    private sealed class OfficeImageLoad(int width, int height, CancellationToken sessionToken) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation =
            CancellationTokenSource.CreateLinkedTokenSource(sessionToken);

        public int Width { get; } = width;
        public int Height { get; } = height;
        public CancellationToken Token => _cancellation.Token;
        public Task<ImageSource?> Result { get; set; } = Task.FromResult<ImageSource?>(null);
        public long PixelBytes { get; set; }

        /// <summary>Whether this picture is sharp enough at the wanted size.</summary>
        public bool Covers(int width, int height) => Width >= width * 0.85 && Height >= height * 0.85;

        public void Cancel() => _cancellation.Cancel();

        public void Dispose() => _cancellation.Dispose();
    }

    private sealed class OfficeImageLoadSession(string parentPreviewRequestId)
    {
        private readonly Dictionary<string, OfficeImageLoad> _loads = new(StringComparer.Ordinal);
        private readonly HashSet<Task> _running = [];
        private readonly CancellationTokenSource _cancellation = new();
        private long _retainedPixelBytes;

        public string ParentPreviewRequestId { get; } = parentPreviewRequestId;
        public SemaphoreSlim DecodeGate { get; } = new(2, 2);

        public Task<ImageSource?>? GetOrAdd(
            string imageRef,
            int width,
            int height,
            Func<OfficeImageLoad, Task<ImageSource?>> start)
        {
            if (_loads.TryGetValue(imageRef, out OfficeImageLoad? existing))
            {
                if (existing.Covers(width, height))
                    return existing.Result;
                width = Math.Max(width, existing.Width);
                height = Math.Max(height, existing.Height);
                Release(imageRef, existing);
            }
            if (_loads.Count >= MaxOfficeImageReferences)
                return null;

            var load = new OfficeImageLoad(width, height, _cancellation.Token);
            _loads.Add(imageRef, load);
            load.Result = start(load);
            _running.Add(load.Result);
            return load.Result;
        }

        public bool IsLoading(string imageRef) => _loads.ContainsKey(imageRef);

        public bool TryReserve(OfficeImageLoad load, long bytes, long limit)
        {
            if (_retainedPixelBytes + bytes > limit)
                return false;
            load.PixelBytes = bytes;
            _retainedPixelBytes += bytes;
            return true;
        }

        public void Retain(HashSet<string> imageRefs)
        {
            foreach ((string imageRef, OfficeImageLoad load) in _loads.Where(pair => !imageRefs.Contains(pair.Key)).ToArray())
                Release(imageRef, load);
            _running.RemoveWhere(static task => task.IsCompleted);
        }

        public void Cancel()
        {
            _cancellation.Cancel();
            _loads.Clear();
            _ = Task.WhenAll(_running).ContinueWith(
                _ =>
                {
                    DecodeGate.Dispose();
                    _cancellation.Dispose();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void Release(string imageRef, OfficeImageLoad load)
        {
            _loads.Remove(imageRef);
            _retainedPixelBytes -= load.PixelBytes;
            load.PixelBytes = 0;
            load.Cancel();
            _ = load.Result.ContinueWith(
                _ => load.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
