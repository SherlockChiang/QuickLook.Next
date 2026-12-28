using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

// Uploads are serialized with control-loop session changes. Decode and analysis
// happen outside the gate and must revalidate their parent before publishing.
internal sealed class RasterImagePublisher(
    PipeChannel channel,
    CompositionProducer producer,
    SemaphoreSlim surfacePublishGate,
    RasterSessionManager sessions,
    AnimationScheduler animations,
    ImageDecodePipeline images)
{
    /// <summary>Surface key of sharp regions; PDF pages use 0 and up, whole-image refreshes -1.</summary>
    internal const int RegionPageIndex = -2;

    public Task PublishRegionAsync(
        RasterOpen parent, PreviewImageRegionOpen open, RasterPreviewSession.Refresh lease)
        => Task.Run(async () =>
        {
            using (lease)
            {
                NativeDecodedImage? image = null;
                bool hdr = open.HdrDisplayEnabled && producer.HdrScRgbSurfaceSupported;
                try
                {
                    image = await images.DecodeRegionAsync(lease.Source, open.Region, hdr, lease.Token);
                }
                catch (OperationCanceledException) when (lease.Token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    DiagLog.Write("RasterHost", "image region decode failed: " + ex.Message);
                }

                await surfacePublishGate.WaitAsync();
                try
                {
                    if (!sessions.IsCurrent(parent) || lease.Token.IsCancellationRequested)
                        return;
                    if (image is null)
                    {
                        await channel.SendAsync(new PreviewImageRegionError(open.RequestId, open.RegionGeneration));
                        return;
                    }
                    bool isHdr = image.Rgba16Float is not null;
                    SurfaceTransfer transfer = producer.CreatePresentedPageSurface(
                        open.RequestId, RegionPageIndex, open.RegionGeneration,
                        image.Rgba16Float ?? image.Bgra, image.Width, image.Height, hdrScRgb: isHdr);
                    await channel.SendAsync(new PreviewSurface(
                        open.RequestId, transfer.HostHandle, (uint)image.Width, (uint)image.Height, 96.0,
                        isHdr ? PreviewSurfaceFormats.HdrScRgbFp16 : PreviewSurfaceFormats.SdrBgra8)
                    {
                        TransferId = transfer.TransferId,
                        IsHdr = isHdr,
                        RegionGeneration = open.RegionGeneration,
                    });
                }
                catch (Exception ex)
                {
                    DiagLog.Write("RasterHost", "image region publish failed: " + ex.Message);
                    producer.ReleasePage(open.RequestId, RegionPageIndex, open.RegionGeneration);
                    await channel.SendAsync(new PreviewImageRegionError(open.RequestId, open.RegionGeneration));
                }
                finally
                {
                    surfacePublishGate.Release();
                }
            }
        });

    public Task RefreshAsync(RasterOpen parent, PreviewImageRefresh refresh, RasterPreviewSession.Refresh lease)
    {
        return Task.Run(async () =>
        {
            using (lease)
            {
                try
                {
                    await PublishAsync(parent, lease.Source, lease.Token, refresh);
                }
                catch (OperationCanceledException) when (lease.Token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    DiagLog.Write("RasterHost", "image refresh failed: " + ex.Message);
                    await surfacePublishGate.WaitAsync();
                    try
                    {
                        if (sessions.IsCurrent(parent) && !lease.Token.IsCancellationRequested)
                            await channel.SendAsync(new PreviewImageRefreshError(refresh.RequestId, refresh.ImageGeneration));
                    }
                    finally
                    {
                        surfacePublishGate.Release();
                    }
                }
            }
        });
    }

    public async Task<bool> PublishAsync(
        RasterOpen parent,
        RetainedRasterSourceLease? source,
        CancellationToken cancellationToken,
        PreviewImageRefresh? refresh = null)
    {
        RasterOpen open = refresh is null ? parent : RefreshOpen(parent, refresh);
        long imageGeneration = refresh?.ImageGeneration ?? 0;
        bool hdrAllowed = open.HdrDisplayEnabled && producer.HdrScRgbSurfaceSupported;
        NativeDecodedImage? image;
        bool timedOut = false;
        try
        {
            image = source is not null
                ? await images.DecodeHandleAsync(open, source, hdrAllowed, cancellationToken, reuseDecoded: refresh is null)
                : await images.DecodePathAsync(open, hdrAllowed, cancellationToken);
        }
        catch (TimeoutException)
        {
            image = null;
            timedOut = true;
        }
        bool transparent = image?.HasTransparency == true;

        await surfacePublishGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!sessions.IsCurrent(parent))
                return false;
            if (image is null)
            {
                if (imageGeneration > 0)
                    await channel.SendAsync(new PreviewImageRefreshError(open.RequestId, imageGeneration));
                else
                {
                    animations.DiscardPrepared(open.RequestId);
                    await channel.SendAsync(CreateImagePreviewError(open.RequestId, open.Probe.Extension, timedOut));
                }
                return false;
            }

            DiagLog.Write(
                "RasterHost",
                ImageDecodeDiagnostics.Format(image, open.TargetWidth, open.TargetHeight, handleInput: source is not null));
            bool isHdr = false;
            string hdrFallbackReason = GetHdrFallbackReason(open, image, hdrAllowed);
            SurfaceTransfer imageHandle;
            if (hdrAllowed && image.Rgba16Float is { } rgba16Float)
            {
                try
                {
                    imageHandle = imageGeneration > 0
                        ? producer.CreatePresentedPageSurface(open.RequestId, -1, imageGeneration, rgba16Float, image.Width, image.Height, hdrScRgb: true)
                        : producer.CreatePresentedHdrSurface(rgba16Float, image.Width, image.Height);
                    isHdr = true;
                }
                catch (Exception ex)
                {
                    hdrFallbackReason = $"surface-upload-failed:{ex.GetType().Name}";
                    DiagLog.Write("RasterHost", $"HDR surface upload failed; falling back to SDR: {ex.GetType().Name}");
                    imageHandle = CreateSdrImageSurface();
                }
            }
            else
            {
                imageHandle = CreateSdrImageSurface();
            }
            LogHdrDecision(open, image, producer.HdrScRgbSurfaceSupported, isHdr, hdrFallbackReason, imageGeneration);
            SurfaceTransfer CreateSdrImageSurface()
                => imageGeneration > 0
                    ? producer.CreatePresentedPageSurface(open.RequestId, -1, imageGeneration, image.Bgra, image.Width, image.Height)
                    : producer.CreatePresentedSurface(image.Bgra, image.Width, image.Height);
            await channel.SendAsync(new PreviewSurface(
                open.RequestId,
                imageHandle.HostHandle,
                (uint)image.Width,
                (uint)image.Height,
                96.0,
                isHdr ? PreviewSurfaceFormats.HdrScRgbFp16 : PreviewSurfaceFormats.SdrBgra8)
            {
                TransferId = imageHandle.TransferId,
                IsHdr = isHdr,
                ImageGeneration = imageGeneration,
                HasTransparency = transparent,
            });
            if (imageGeneration > 0)
                return true;
            string title = image.Width == image.OriginalWidth && image.Height == image.OriginalHeight
                ? Path.GetFileName(open.Probe.Path)
                : $"{Path.GetFileName(open.Probe.Path)} — {image.OriginalWidth}x{image.OriginalHeight} scaled to {image.Width}x{image.Height}";
            await channel.SendAsync(new PreviewReady(
                open.RequestId,
                "image",
                title,
                image.Width,
                image.Height)
            {
                SourceWidth = image.OriginalWidth,
                SourceHeight = image.OriginalHeight,
            });
        }
        finally
        {
            surfacePublishGate.Release();
        }

        PreviewImageThumbnail? thumbnail = source is null || Path.GetExtension(open.Path).Equals(".gif", StringComparison.OrdinalIgnoreCase)
            ? null
            : ImageThumbnailBuilder.Create(open.RequestId, image, cancellationToken);
        if (thumbnail is not null)
        {
            await surfacePublishGate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!sessions.IsCurrent(parent))
                    return false;
                await channel.SendAsync(thumbnail, cancellationToken);
            }
            finally
            {
                surfacePublishGate.Release();
            }
        }

        return await PublishImageWaveformAsync(parent, image, cancellationToken);
    }

    private static string GetHdrFallbackReason(
        RasterOpen open,
        NativeDecodedImage image,
        bool hdrAllowed)
    {
        if (!open.HdrDisplayEnabled)
            return "display-not-hdr";
        if (!hdrAllowed)
            return "fp16-surface-unavailable";
        if (image.Rgba16Float is null)
            return image.SourceProfile is ImageColorProfileKind.HlgBt2020
                ? "hlg-conversion-not-enabled"
                : "source-not-validated-pq";
        if (!image.SourceMetadataComplete)
            return "source-metadata-incomplete";
        return "surface-upload-pending";
    }

    private static void LogHdrDecision(
        RasterOpen open,
        NativeDecodedImage image,
        bool fp16SurfaceSupported,
        bool isHdr,
        string fallbackReason,
        long imageGeneration)
    {
        DiagLog.Write(
            "RasterHost",
            $"hdr decision request={open.RequestId}; displayCapability={(open.HdrDisplayEnabled ? "hdr" : "sdr-or-unknown")}; " +
            $"hdrScRgbSurfaceSupported={fp16SurfaceSupported}; sourceProfile={image.SourceProfile}; " +
            $"sourceBitDepth={image.SourceBitDepth}; sourceMetadataComplete={image.SourceMetadataComplete}; " +
            $"decodedHdrPayload={image.Rgba16Float is not null}; selectedFormat=" +
            $"{(isHdr ? PreviewSurfaceFormats.HdrScRgbFp16 : PreviewSurfaceFormats.SdrBgra8)}; " +
            $"imageGeneration={imageGeneration}; fallbackReason={fallbackReason}");
    }

    private async Task<bool> PublishImageWaveformAsync(
        RasterOpen open,
        NativeDecodedImage image,
        CancellationToken cancellationToken)
    {
        if (Path.GetExtension(open.Path).Equals(".gif", StringComparison.OrdinalIgnoreCase))
        {
            DiagLog.Write(
                "RasterHost",
                $"GIF RGB waveform intentionally skipped: request={open.RequestId}");
            return true;
        }

        // Native HANDLE decoding can produce this fixed-size analysis while it converts pixels.
        // Compatibility decoders retain the bounded background scan, but readiness and the first
        // surface are always sent before either waveform path is published.
        ImageWaveform waveform = image.Waveform ?? await Task.Run(
            () => ImageWaveformBuilder.Create(image.Bgra, image.Width, image.Height),
            cancellationToken);
        if (!ImageWaveformBuilder.IsValid(waveform))
        {
            DiagLog.Write("RasterHost", $"discarded malformed image waveform: request={open.RequestId}");
            return false;
        }

        await surfacePublishGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!sessions.IsCurrent(open))
                return false;
            await channel.SendAsync(new PreviewImageWaveform(open.RequestId, waveform));
            return true;
        }
        finally
        {
            surfacePublishGate.Release();
        }
    }

    // A zoom refresh may ask for a larger decode box; zero keeps the original open's box.
    internal static RasterOpen RefreshOpen(RasterOpen parent, PreviewImageRefresh refresh)
        => refresh.TargetWidth > 0 && refresh.TargetHeight > 0
            ? parent with
            {
                HdrDisplayEnabled = refresh.HdrDisplayEnabled,
                TargetWidth = refresh.TargetWidth,
                TargetHeight = refresh.TargetHeight,
            }
            : parent with { HdrDisplayEnabled = refresh.HdrDisplayEnabled };

    internal static PreviewError CreateImagePreviewError(string requestId, string extension, bool timedOut = false)
    {
        if (timedOut)
            return new PreviewError(requestId, "Image preview timed out.")
            {
                Code = PreviewErrorCodes.TimedOut,
                Format = ImageCodecPolicy.NormalizeFormat(extension),
                Phase = "image-decode",
            };

        return ImageCodecPolicy.RequiresSystemCodec(extension)
            ? new PreviewError(requestId, "A Windows image codec is required.")
            {
                Code = PreviewErrorCodes.ImageCodecRequired,
                Format = ImageCodecPolicy.NormalizeFormat(extension),
            }
            : new PreviewError(requestId, "Image preview failed.")
            {
                Code = PreviewErrorCodes.ImageDecodeFailed,
                Format = ImageCodecPolicy.NormalizeFormat(extension),
            };
    }
}
