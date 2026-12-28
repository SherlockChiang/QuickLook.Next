using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

// Select the input authority once. Decoder fallback can change codecs, never the source.
internal sealed class ImageDecodePipeline(
    AnimationScheduler animations, DecodedImageCache decoded, ImagePrefetcher prefetcher)
{
    private static readonly TimeSpan NativeTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan SystemTimeout = TimeSpan.FromSeconds(2);
    // WIC may ignore cancellation. A decode past its deadline keeps its slot until it returns,
    // so slow inputs cannot accumulate an unbounded number of abandoned decodes.
    internal const int MaxSystemDecodes = 4;
    private static readonly SemaphoreSlim SystemDecodeSlots = new(MaxSystemDecodes, MaxSystemDecodes);

    public Task<NativeDecodedImage?> DecodeHandleAsync(
        RasterOpen open, RetainedRasterSourceLease source, bool enableHdr, CancellationToken token,
        bool reuseDecoded = true)
    {
        token.ThrowIfCancellationRequested();
        bool systemOnly = NativeImageDecoder.RequiresSystemDecoderHandle(source.Handle, source.Length, source.LogicalName)
            || NativeImageDecoder.SkipNativeHandleFallbackAfterSystemFailure(source.Length, source.LogicalName);

        Task<NativeDecodedImage?> Native() => NativeImageDecoder.TryDecodeHandleAsync(
            source.Handle, source.Length, source.LogicalName, NativeTimeout, token,
            open.TargetWidth, open.TargetHeight);

        DecodedImageKey? key = reuseDecoded
            ? CreateKey(source.Handle, source.Length, source.LogicalName, open.TargetWidth, open.TargetHeight, enableHdr)
            : null;
        // Joining a running prefetch spends this attempt's own deadline, so the fallback budget holds.
        Task<NativeDecodedImage?> SystemDecode() => WithSystemTimeoutAsync(async ct =>
        {
            if (key is not null && await prefetcher.FindAsync(key, ct) is { } ready)
            {
                DiagLog.Write("RasterHost", $"image decode reused; request={open.RequestId}");
                return ready;
            }
            NativeDecodedImage? image = await SystemImageDecoder.TryDecodeHandleAsync(
                source.Handle, source.Length, source.LogicalName, ct,
                open.TargetWidth, open.TargetHeight, enableHdr);
            if (key is not null && image is not null)
                decoded.Store(key, image);
            return image;
        }, token, systemOnly);

        if (systemOnly)
            return SystemDecode();

        var firstFrame = DecodeInOrderAsync(PreferSystemImageDecoder(source.LogicalName), SystemDecode, Native, token);
        // The first frame and animation use independent decoder gates. Queue the frame first.
        if (ShouldPrepareGifAnimation(open))
            animations.PrepareHandle(open, source);
        return firstFrame;
    }

    /// <summary>
    /// Only the visible part of a zoomed image, up to its own resolution. Formats that the native
    /// decoder owns return null, and the App falls back to a larger whole-image decode.
    /// </summary>
    public Task<NativeDecodedImage?> DecodeRegionAsync(
        RetainedRasterSourceLease source, ImageRegion region, bool enableHdr, CancellationToken token)
        => PreferSystemImageDecoder(source.LogicalName)
            ? WithSystemTimeoutAsync(
                ct => SystemImageDecoder.TryDecodeHandleAsync(
                    source.Handle, source.Length, source.LogicalName, ct, enableHdr: enableHdr, region: region),
                token, systemOnly: true)
            : Task.FromResult<NativeDecodedImage?>(null);

    /// <summary>
    /// The whole image or a part of it for the clipboard, up to <see cref="ImageCopyBudget"/>. Formats
    /// that only the native decoder reads keep the preview budget, and a part is cut from that.
    /// </summary>
    public static async Task<NativeDecodedImage?> DecodeFullSizeAsync(
        RetainedRasterSourceLease source, ImageRegion? region, CancellationToken token)
    {
        if (PreferSystemImageDecoder(source.LogicalName))
        {
            NativeDecodedImage? image = await WithSystemTimeoutAsync(
                ct => SystemImageDecoder.TryDecodeHandleAsync(
                    source.Handle, source.Length, source.LogicalName, ct, region: region, fullSize: true),
                token, systemOnly: true);
            if (image is not null
                || NativeImageDecoder.RequiresSystemDecoderHandle(source.Handle, source.Length, source.LogicalName))
                return image;
        }
        uint box = (uint)(region is null ? PreviewRasterBudget.DefaultBoxEdge : PreviewRasterBudget.MaxEdge);
        NativeDecodedImage? whole = await NativeImageDecoder.TryDecodeHandleAsync(
            source.Handle, source.Length, source.LogicalName, NativeTimeout, token, box, box);
        if (whole is null || region is null)
            return whole;
        if (whole.OriginalWidth > 0 && !region.Matches(whole.OriginalWidth, whole.OriginalHeight, copy: true))
            return null;
        (byte[] bgra, int width, int height) = region.CutFrom(whole.Bgra, whole.Width, whole.Height);
        return new NativeDecodedImage(bgra, width, height, whole.OriginalWidth, whole.OriginalHeight);
    }

    public Task<NativeDecodedImage?> DecodePathAsync(RasterOpen open, bool enableHdr, CancellationToken token)
    {
        bool systemFirst = PreferSystemImageDecoder(open.Path);
        // The pipeline owns the only Windows attempt; the native reader must not start an untimed one.
        Task<NativeDecodedImage?> Native() => NativeImageDecoder.TryDecodeAsync(
            open.Path, NativeTimeout, token, open.TargetWidth, open.TargetHeight,
            systemDecodeAlreadyFailed: true, enableHdr);
        Task<NativeDecodedImage?> SystemDecode() => WithSystemTimeoutAsync(
            ct => SystemImageDecoder.TryDecodeAsync(
                open.Path, ct, open.TargetWidth, open.TargetHeight, enableHdr), token);

        var firstFrame = DecodeInOrderAsync(systemFirst, SystemDecode, Native, token);
        if (ShouldPrepareGifAnimation(open))
            animations.PreparePath(open);
        return firstFrame;
    }

    internal static async Task<NativeDecodedImage?> DecodeInOrderAsync(
        bool systemFirst,
        Func<Task<NativeDecodedImage?>> systemDecode,
        Func<Task<NativeDecodedImage?>> nativeDecode,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var image = await (systemFirst ? systemDecode : nativeDecode)();
        token.ThrowIfCancellationRequested();
        if (image is null)
        {
            image = await (systemFirst ? nativeDecode : systemDecode)();
            token.ThrowIfCancellationRequested();
        }
        return image;
    }

    internal static async Task<NativeDecodedImage?> WithSystemTimeoutAsync(
        Func<CancellationToken, Task<NativeDecodedImage?>> decode, CancellationToken token, bool systemOnly = false)
    {
        // Spend the fallback budget on Windows only when a native retry is prohibited.
        TimeSpan timeout = systemOnly ? SystemTimeout + NativeTimeout : SystemTimeout;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        CancellationToken deadlineToken = deadline.Token;
        try
        {
            // One deadline covers the slot, scheduling and decode. The decode reopens its input
            // before reading, so leaving it behind does not depend on the caller's lease.
            await SystemDecodeSlots.WaitAsync(deadlineToken);
            Task<NativeDecodedImage?> worker = Task.Run(() => decode(deadlineToken), CancellationToken.None);
            _ = ReleaseSlotWhenDoneAsync(worker);
            var image = await worker.WaitAsync(deadlineToken);
            deadlineToken.ThrowIfCancellationRequested();
            return image;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            DiagLog.Write("RasterHost", $"system image decode timed out; timeout={timeout.TotalMilliseconds:0}ms");
            if (systemOnly)
                throw new TimeoutException("Windows image decoding timed out.", ex);
            return null;
        }
    }

    private static async Task ReleaseSlotWhenDoneAsync(Task worker)
    {
        long started = Stopwatch.GetTimestamp();
        try { await worker; }
        catch { /* The caller observed the result, or already stopped waiting for it. */ }
        finally { SystemDecodeSlots.Release(); }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        if (elapsed > SystemTimeout + NativeTimeout)
            DiagLog.Write("RasterHost", $"abandoned system image decode returned after {elapsed.TotalMilliseconds:0}ms");
    }

    // Only formats that Windows decodes first are worth keeping; the native decoder has one gate
    // and must stay free for the image the user is looking at.
    internal static DecodedImageKey? CreateKey(
        SafeFileHandle source, long length, string logicalName, uint targetWidth, uint targetHeight, bool enableHdr)
    {
        if (!PreferSystemImageDecoder(logicalName))
            return null;
        try
        {
            return new DecodedImageKey(
                WindowsHandleTransfer.GetFileIdentity(source, length), logicalName, targetWidth, targetHeight, enableHdr);
        }
        catch (Exception ex) when (ex is InvalidDataException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static bool PreferSystemImageDecoder(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".bmp" or ".webp" or ".jpg" or ".jpeg" or ".jpe" or ".tif" or ".tiff" or ".heic" or ".heif" or ".avif" or ".jxl"
            || ImageCodecPolicy.IsCameraRaw(ext);
    }

    private static bool ShouldPrepareGifAnimation(RasterOpen open)
        => open.PrepareAnimation
           && open.Probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase)
           && Path.GetExtension(open.Path).Equals(".gif", StringComparison.OrdinalIgnoreCase)
           && open.Probe.IsAnimated is not false;
}
