using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

// Select the input authority once. Decoder fallback can change codecs, never the source.
internal sealed class ImageDecodePipeline(AnimationScheduler animations)
{
    private static readonly TimeSpan NativeTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan SystemTimeout = TimeSpan.FromSeconds(2);

    public Task<NativeDecodedImage?> DecodeHandleAsync(
        RasterOpen open, RetainedRasterSourceLease source, bool enableHdr, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool systemOnly = NativeImageDecoder.RequiresSystemDecoderHandle(source.Handle, source.Length, source.LogicalName)
            || NativeImageDecoder.SkipNativeHandleFallbackAfterSystemFailure(source.Length, source.LogicalName);

        Task<NativeDecodedImage?> Native() => NativeImageDecoder.TryDecodeHandleAsync(
            source.Handle, source.Length, source.LogicalName, NativeTimeout, token,
            open.TargetWidth, open.TargetHeight);

        Task<NativeDecodedImage?> SystemDecode() => WithSystemTimeoutAsync(
            ct => SystemImageDecoder.TryDecodeHandleAsync(
                source.Handle, source.Length, source.LogicalName, ct,
                open.TargetWidth, open.TargetHeight, enableHdr), token, systemOnly);

        if (systemOnly)
            return SystemDecode();

        var firstFrame = DecodeInOrderAsync(PreferSystemImageDecoder(source.LogicalName), SystemDecode, Native, token);
        // The first frame and animation use independent decoder gates. Queue the frame first.
        if (ShouldPrepareGifAnimation(open))
            animations.PrepareHandle(open, source);
        return firstFrame;
    }

    public Task<NativeDecodedImage?> DecodePathAsync(RasterOpen open, bool enableHdr, CancellationToken token)
    {
        bool systemFirst = PreferSystemImageDecoder(open.Path);
        Task<NativeDecodedImage?> Native() => NativeImageDecoder.TryDecodeAsync(
            open.Path, NativeTimeout, token, open.TargetWidth, open.TargetHeight, systemFirst, enableHdr);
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
        try
        {
            var image = await decode(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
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

    private static bool PreferSystemImageDecoder(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".bmp" or ".webp" or ".jpg" or ".jpeg" or ".jpe" or ".tif" or ".tiff" or ".heic" or ".heif" or ".avif" or ".jxl";
    }

    private static bool ShouldPrepareGifAnimation(RasterOpen open)
        => open.PrepareAnimation
           && open.Probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase)
           && Path.GetExtension(open.Path).Equals(".gif", StringComparison.OrdinalIgnoreCase)
           && open.Probe.IsAnimated is not false;
}
