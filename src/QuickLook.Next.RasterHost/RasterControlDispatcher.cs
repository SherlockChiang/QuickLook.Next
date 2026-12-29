using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

// Only authenticated messages reach this serial dispatcher. A false result
// terminates the connection. HANDLE adoption precedes all validation and awaits.
internal sealed class RasterControlDispatcher(
    PipeChannel channel,
    CompositionProducer producer,
    IdleTrimmer idleTrimmer,
    RasterSessionManager sessions,
    SemaphoreSlim surfacePublishGate,
    AnimationScheduler animations,
    PdfPageScheduler pdfPages,
    RasterImagePublisher publisher,
    ImageMetadataScheduler metadataScheduler,
    ImagePrefetcher prefetcher,
    ImagePrefetcher thumbnails,
    AudioWaveformScheduler waveforms,
    ImagePixelsScheduler pixels,
    SharedPixelsSender pageThumbnails,
    ImageTextScheduler texts,
    Action<RasterOpen, SafeFileHandle?, long> startOpen,
    Action<Task> trackTerminalWorker)
{
    private const uint MaxSurfaceDimension = 8192;
    private const ulong MaxSurfacePixels = 32UL * 1024 * 1024;
    private const long MaxAudioMilliseconds = 1000L * 60 * 60 * 24 * 7;

    public async Task<bool> DispatchAsync(ControlMessage msg)
    {
        switch (msg)
        {
            case PreviewOpen open when IsValidRequestId(open.RequestId)
                                       && !string.IsNullOrWhiteSpace(open.Path)
                                       && IsValidProbe(open.Probe)
                                       && IsValidTargetSize(open.TargetWidth, open.TargetHeight):
                await BeginAsync(new RasterOpen(
                    open.RequestId, open.Path, open.Probe, open.TargetWidth, open.TargetHeight,
                    open.PrepareAnimation, open.HdrDisplayEnabled));
                break;

            case PreviewOpenHandle open:
                SafeFileHandle sourceHandle;
                try
                {
                    sourceHandle = WindowsHandleTransfer.TakeLocalFileHandle(open.SourceHandle, open.SourceLength);
                }
                catch (Exception ex)
                {
                    DiagLog.Write("RasterHost", $"HANDLE adoption failed request={open.RequestId}: {ex}");
                    await channel.SendAsync(PreviewError.InternalFailure(open.RequestId, "adopt-handle"));
                    break;
                }
                if (!IsValidRequestId(open.RequestId)
                    || open.SourceLength is not (>= 0 and <= 256L * 1024 * 1024)
                    || !IsValidHandleInput(open.LogicalPath, open.SourceLength, open.Probe)
                    || !IsValidTargetSize(open.TargetWidth, open.TargetHeight)
                    || (open.RetainOnly && !NativeImageDecoder.UsesHandleInput(open.LogicalPath, open.Probe)))
                {
                    sourceHandle.Dispose();
                    if (IsValidRequestId(open.RequestId))
                        await channel.SendAsync(new PreviewError(open.RequestId, "Invalid handle preview request."));
                    break;
                }
                await BeginAsync(new RasterOpen(
                    open.RequestId, open.LogicalPath, open.Probe, open.TargetWidth, open.TargetHeight,
                    open.PrepareAnimation, open.HdrDisplayEnabled, open.RetainOnly), sourceHandle, open.SourceLength);
                break;

            case PreviewAnimationFramesOpen animation when IsValidRequestId(animation.RequestId)
                                                              && IsValidRequestId(animation.PreviewRequestId)
                                                              && IsValidTargetSize(animation.TargetWidth, animation.TargetHeight)
                                                              && sessions.ActiveOpen is { } parent
                                                              && string.Equals(animation.PreviewRequestId, sessions.ActiveRequestId, StringComparison.Ordinal)
                                                              && string.Equals(parent.RequestId, animation.PreviewRequestId, StringComparison.Ordinal):
                PreparedGifDecodeState? preparedGifDecode =
                    await animations.TakePreparedAsync(animation);
                if (preparedGifDecode is not null)
                {
                    animations.StartPrepared(animation, preparedGifDecode);
                }
                else if (sessions.SourceFor(animation.PreviewRequestId) is { } retainedSource)
                {
                    if (retainedSource.TryAcquire(
                            RetainedRasterOperations.Animation,
                            out RetainedRasterSourceLease? animationLease)
                        && animationLease is not null)
                        animations.StartDecode(animation, null, animationLease);
                    else
                        await channel.SendAsync(new PreviewError(animation.RequestId, "Animation source is no longer available."));
                }
                else if (NativeImageDecoder.UsesHandleInput(parent.Path, parent.Probe))
                {
                    await channel.SendAsync(new PreviewError(animation.RequestId, "Animation source is no longer available."));
                }
                else
                {
                    animations.StartDecode(animation, parent.Path, null);
                }
                break;

            case PreviewAnimationFramesClose animationClose when IsValidRequestId(animationClose.RequestId):
                await animations.CloseAsync(animationClose.RequestId);
                break;

            case PreviewImageRefresh refresh when IsValidRequestId(refresh.RequestId) && refresh.ImageGeneration > 0:
                await surfacePublishGate.WaitAsync();
                try
                {
                    if (sessions.ActiveOpen is not { } refreshParent
                        || refresh.RequestId != sessions.ActiveRequestId
                        || refreshParent.RequestId != refresh.RequestId
                        || !refreshParent.Probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase)
                        || refreshParent.PrepareAnimation
                        || !IsValidTargetSize(refresh.TargetWidth, refresh.TargetHeight)
                        || sessions.SourceFor(refresh.RequestId) is not { } refreshSource
                        || refreshSource.TryBeginRefresh(refresh.ImageGeneration) is not { } refreshLease)
                    {
                        await channel.SendAsync(new PreviewImageRefreshError(refresh.RequestId, refresh.ImageGeneration));
                        break;
                    }
                    trackTerminalWorker(publisher.RefreshAsync(refreshParent, refresh, refreshLease));
                }
                finally
                {
                    surfacePublishGate.Release();
                }
                break;

            case PreviewImageRefreshClose refreshClose when IsValidRequestId(refreshClose.RequestId) && refreshClose.ImageGeneration > 0:
                if (sessions.SourceFor(refreshClose.RequestId) is { } session)
                    session.CancelRefresh(refreshClose.ImageGeneration);
                trackTerminalWorker(Task.Delay(250).ContinueWith(
                    _ => producer.ReleasePage(refreshClose.RequestId, -1, refreshClose.ImageGeneration),
                    TaskContinuationOptions.OnlyOnRanToCompletion));
                break;

            case PreviewImageRegionOpen region when IsValidRequestId(region.RequestId)
                                                    && region.RegionGeneration > 0
                                                    && region.Region is not null:
                await surfacePublishGate.WaitAsync();
                try
                {
                    if (sessions.ActiveOpen is not { } regionParent
                        || region.RequestId != sessions.ActiveRequestId
                        || regionParent.RequestId != region.RequestId
                        || !regionParent.Probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase)
                        || !region.Region.IsValid()
                        || sessions.SourceFor(region.RequestId) is not { } regionSource
                        || regionSource.TryBeginRegion(region.RegionGeneration) is not { } regionLease)
                    {
                        await channel.SendAsync(new PreviewImageRegionError(region.RequestId, region.RegionGeneration));
                        break;
                    }
                    trackTerminalWorker(publisher.PublishRegionAsync(regionParent, region, regionLease));
                }
                finally
                {
                    surfacePublishGate.Release();
                }
                break;

            case PreviewImageRegionClose regionClose when IsValidRequestId(regionClose.RequestId) && regionClose.RegionGeneration > 0:
                if (sessions.SourceFor(regionClose.RequestId) is { } regionSession)
                    regionSession.CancelRegion(regionClose.RegionGeneration);
                trackTerminalWorker(Task.Delay(250).ContinueWith(
                    _ => producer.ReleasePage(
                        regionClose.RequestId, RasterImagePublisher.RegionPageIndex, regionClose.RegionGeneration),
                    TaskContinuationOptions.OnlyOnRanToCompletion));
                break;

            case PreviewImagePixelsOpen copy when IsValidRequestId(copy.RequestId) && IsValidRequestId(copy.PreviewRequestId):
                if (copy.Region?.IsValidCopy() != false
                    && sessions.ActiveOpen is { } copyParent
                    && copyParent.Probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase)
                    && sessions.SourceFor(copy.PreviewRequestId) is { } copySource
                    && copySource.TryAcquire(RetainedRasterOperations.StaticImage, out RetainedRasterSourceLease? copyLease)
                    && copyLease is not null)
                    pixels.Start(copy, copyLease);
                else
                    await channel.SendAsync(new PreviewError(copy.RequestId, "Image source is no longer available."));
                break;

            case PreviewImagePixelsClose copyClose when IsValidRequestId(copyClose.RequestId):
                pixels.Close(copyClose.RequestId);
                pageThumbnails.Close(copyClose.RequestId);
                break;

            case PreviewPageThumbnailOpen page when IsValidRequestId(page.RequestId)
                                                    && IsValidRequestId(page.PreviewRequestId)
                                                    && page.PageIndex >= 0
                                                    && PdfRenderBudget.IsThumbnail(page.MaxWidth, page.MaxHeight):
                trackTerminalWorker(pageThumbnails.Start(
                    page.RequestId, page.PreviewRequestId, token => pdfPages.DrawThumbnailAsync(page, token)));
                break;

            case PreviewImageTextOpen text when IsValidRequestId(text.RequestId) && IsValidRequestId(text.PreviewRequestId):
                if (text.Region?.IsValidCopy() == true
                    && text.QuarterTurns is >= 0 and <= 3
                    && sessions.ActiveOpen is { } textParent
                    && textParent.Probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase)
                    && sessions.SourceFor(text.PreviewRequestId) is { } textSource
                    && textSource.TryAcquire(RetainedRasterOperations.StaticImage, out RetainedRasterSourceLease? textLease)
                    && textLease is not null)
                    texts.Start(text, textLease);
                else
                    await channel.SendAsync(new PreviewError(text.RequestId, "Image source is no longer available."));
                break;

            case PreviewImageTextClose textClose when IsValidRequestId(textClose.RequestId):
                texts.Close(textClose.RequestId);
                break;

            case PreviewImagePrefetch prefetch:
                if (TryAdoptSource(prefetch.RequestId, prefetch.SourceHandle, prefetch.SourceLength) is { } prefetchHandle)
                    trackTerminalWorker(PrefetchAsync(prefetch, prefetchHandle));
                else
                    await channel.SendAsync(new PreviewImagePrefetchReady(prefetch.RequestId, Decoded: false));
                break;

            case PreviewNeighborThumbnail neighbor:
                if (TryAdoptSource(neighbor.RequestId, neighbor.SourceHandle, neighbor.SourceLength) is { } neighborHandle)
                    trackTerminalWorker(MakeThumbnailAsync(neighbor, neighborHandle));
                else
                    await channel.SendAsync(new PreviewNeighborThumbnailReady(neighbor.RequestId, null));
                break;

            case PreviewAudioWaveformOpen audio:
                if (TryAdoptSource(audio.RequestId, audio.SourceHandle, audio.SourceLength) is not { } audioHandle)
                {
                    await channel.SendAsync(new PreviewAudioWaveformReady(audio.RequestId, null));
                    break;
                }
                if (IsValidRequestId(audio.RequestId) && IsValidRequestId(audio.WaveformId)
                    && !string.IsNullOrWhiteSpace(audio.LogicalPath)
                    && audio.StartMilliseconds is >= 0 and <= MaxAudioMilliseconds)
                {
                    trackTerminalWorker(waveforms.OpenAsync(audio, audioHandle));
                    break;
                }
                audioHandle.Dispose();
                await channel.SendAsync(new PreviewAudioWaveformReady(audio.RequestId, null));
                break;

            case PreviewAudioWaveformContinue next
                when IsValidRequestId(next.RequestId) && IsValidRequestId(next.WaveformId):
                trackTerminalWorker(waveforms.ContinueAsync(next));
                break;

            case PreviewAudioWaveformClose close when IsValidRequestId(close.WaveformId):
                trackTerminalWorker(waveforms.CloseAsync(close.WaveformId));
                break;

            case PreviewImageMetadataOpen metadata
                when IsValidRequestId(metadata.RequestId)
                     && IsValidRequestId(metadata.PreviewRequestId):
                await metadataScheduler.OpenAsync(metadata, sessions.SourceFor(metadata.PreviewRequestId));
                break;

            case PreviewImageMetadataClose metadataClose when IsValidRequestId(metadataClose.RequestId):
                await metadataScheduler.CloseAsync(metadataClose.RequestId);
                break;

            case PreviewImageBackdropOpen backdrop when IsValidRequestId(backdrop.RequestId) && Enum.IsDefined(backdrop.Kind):
                ControlMessage shared;
                try
                {
                    SurfaceTransfer pattern = producer.CreateBackdropSurface(backdrop.Kind);
                    shared = new PreviewImageBackdropReady(backdrop.RequestId, pattern.HostHandle, pattern.TransferId);
                }
                catch (Exception ex)
                {
                    DiagLog.Write("RasterHost", "image backdrop failed: " + ex.Message);
                    shared = new PreviewError(backdrop.RequestId, "The image backdrop is unavailable.");
                }
                await channel.SendAsync(shared);
                break;

            case PreviewSurfaceRelease release when IsValidRequestId(release.TransferId):
                producer.ReleaseSurfaceTransfer(release.TransferId);
                break;

            case PreviewResize resize:
                if (!string.Equals(resize.RequestId, sessions.ActiveRequestId, StringComparison.Ordinal)
                    || resize.Width == 0 || resize.Height == 0
                    || resize.Width > MaxSurfaceDimension || resize.Height > MaxSurfaceDimension
                    || (ulong)resize.Width * resize.Height > MaxSurfacePixels
                    || !double.IsFinite(resize.Dpi) || resize.Dpi <= 0 || resize.Dpi > 960)
                {
                    DiagLog.Write("RasterHost", $"rejected invalid resize: request={resize.RequestId} size={resize.Width}x{resize.Height} dpi={resize.Dpi}");
                    break;
                }
                SurfaceTransfer rh = producer.CreateSurface(resize.Width, resize.Height);
                await channel.SendAsync(new PreviewSurface(
                    resize.RequestId, rh.HostHandle, resize.Width, resize.Height, resize.Dpi, PreviewSurfaceFormats.SdrBgra8)
                {
                    TransferId = rh.TransferId,
                });
                break;

            case PreviewPageOpen page when IsValidRequestId(page.RequestId)
                                       && page.PageIndex >= 0
                                       && page.PageGeneration > 0
                                       && double.IsFinite(page.Scale)
                                       && page.Scale > 0:
                trackTerminalWorker(pdfPages.RenderAsync(page));
                break;

            case PreviewPageClose pageClose when IsValidRequestId(pageClose.RequestId)
                                             && pageClose.PageIndex >= 0
                                             && pageClose.PageGeneration > 0:
                pdfPages.CancelPage(pageClose.RequestId, pageClose.PageIndex, pageClose.PageGeneration);
                trackTerminalWorker(Task.Delay(250).ContinueWith(
                    _ => producer.ReleasePage(pageClose.RequestId, pageClose.PageIndex, pageClose.PageGeneration),
                    TaskContinuationOptions.OnlyOnRanToCompletion));
                break;

            case PreviewClose close when IsValidRequestId(close.RequestId):
                await surfacePublishGate.WaitAsync();
                try
                {
                    if (sessions.Close(close.RequestId))
                    {
                        idleTrimmer.SetPreviewActive(false);
                        animations.CloseParent(close.RequestId);
                        producer.Retire(); // defer GPU release until the next open
                    }
                }
                finally
                {
                    surfacePublishGate.Release();
                }
                await pdfPages.CloseDocumentAsync(close.RequestId);
                break;

            default:
                DiagLog.Write("RasterHost", $"rejected invalid control message: {msg.GetType().Name}");
                return false;
        }
        return true;
    }

    private async Task BeginAsync(RasterOpen open, SafeFileHandle? source = null, long length = 0)
    {
        thumbnails.Cancel();
        trackTerminalWorker(waveforms.CloseAsync(null));
        await surfacePublishGate.WaitAsync();
        try
        {
            startOpen(open, source, length);
        }
        catch
        {
            source?.Dispose();
            throw;
        }
        finally
        {
            surfacePublishGate.Release();
        }
    }

    private static SafeFileHandle? TryAdoptSource(string requestId, long handle, long length)
    {
        try
        {
            return WindowsHandleTransfer.TakeLocalFileHandle(handle, length);
        }
        catch (Exception ex)
        {
            DiagLog.Write("RasterHost", $"optional HANDLE adoption failed request={requestId}: {ex.Message}");
            return null;
        }
    }

    private static bool IsValidNeighbor(string requestId, string logicalPath, long length, FileProbe probe)
        => IsValidRequestId(requestId)
           && IsValidHandleInput(logicalPath, length, probe)
           && ImagePrefetcher.AcceptsSource(logicalPath, length)
           && NativeImageDecoder.UsesHandleInput(logicalPath, probe);

    // The first page stands for the document. The logical name only has to agree with the content.
    private static bool IsValidPdfCover(PreviewNeighborThumbnail request)
        => request.Probe?.Kind == "pdf"
           && request.Edge > 0
           && IsValidRequestId(request.RequestId)
           && IsValidHandleInput(request.LogicalPath, request.SourceLength, request.Probe)
           && Path.GetExtension(request.LogicalPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
           && ImagePrefetcher.AcceptsSource(request.LogicalPath, request.SourceLength);

    private async Task MakeThumbnailAsync(PreviewNeighborThumbnail neighbor, SafeFileHandle source)
    {
        PreviewImageThumbnail? thumbnail = null;
        int width = 0, height = 0;
        using (source)
        {
            bool pdf = IsValidPdfCover(neighbor);
            if (neighbor.Edge is 0 or (>= 16 and <= PreviewImageThumbnail.TileEdge)
                && (pdf || IsValidNeighbor(neighbor.RequestId, neighbor.LogicalPath, neighbor.SourceLength, neighbor.Probe!)))
            {
                uint edge = (uint)neighbor.Edge;
                string name = Path.GetFileName(neighbor.LogicalPath);
                // Requests never share pixels, so the request itself is the identity.
                var key = new DecodedImageKey(neighbor.RequestId, name, edge, edge, Hdr: false);
                if (await thumbnails.RunAsync(key, token => pdf ? DrawCoverAsync(source, neighbor, name, token)
                        : edge == 0 ? SystemImageDecoder.TryReadSizeAsync(source, neighbor.SourceLength, name, token)
                        : SystemImageDecoder.TryDecodeHandleAsync(source, neighbor.SourceLength, name, token, edge, edge))
                    && await thumbnails.FindAsync(key, CancellationToken.None) is { } image)
                {
                    if (edge > 0)
                        thumbnail = ImageThumbnailBuilder.Create(neighbor.RequestId, image, CancellationToken.None, neighbor.Edge);
                    if (!pdf)
                        (width, height) = (image.OriginalWidth, image.OriginalHeight);
                }
            }
        }
        await channel.SendAsync(new PreviewNeighborThumbnailReady(neighbor.RequestId, thumbnail)
        {
            SourceWidth = width,
            SourceHeight = height,
        });
    }

    private static async Task<NativeDecodedImage?> DrawCoverAsync(
        SafeFileHandle source, PreviewNeighborThumbnail request, string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var document = await PdfPreviewSession.OpenHandleAsync(
            source, request.SourceLength, name, firstPageOnly: true);
        return await document.DrawThumbnailAsync(0, request.Edge, request.Edge, token);
    }

    // Optional work: every refusal is an ordinary reply, never a preview error.
    private async Task PrefetchAsync(PreviewImagePrefetch prefetch, SafeFileHandle source)
    {
        bool decoded = false;
        using (source)
        {
            if (IsValidNeighbor(prefetch.RequestId, prefetch.LogicalPath, prefetch.SourceLength, prefetch.Probe)
                && IsValidTargetSize(prefetch.TargetWidth, prefetch.TargetHeight))
            {
                string name = Path.GetFileName(prefetch.LogicalPath);
                bool hdr = prefetch.HdrDisplayEnabled && producer.HdrScRgbSurfaceSupported;
                if (ImageDecodePipeline.CreateKey(
                        source, prefetch.SourceLength, name, prefetch.TargetWidth, prefetch.TargetHeight, hdr) is { } key)
                {
                    decoded = await prefetcher.RunAsync(key, token => SystemImageDecoder.TryDecodeHandleAsync(
                        source, prefetch.SourceLength, name, token, prefetch.TargetWidth, prefetch.TargetHeight, hdr));
                }
            }
        }
        await channel.SendAsync(new PreviewImagePrefetchReady(prefetch.RequestId, decoded));
    }

    internal static bool IsValidRequestId(string? requestId)
        => requestId is { Length: 32 } && requestId.All(static c => char.IsAsciiHexDigit(c));

    internal static bool IsValidProbe(FileProbe? probe)
        => probe is not null
           && !string.IsNullOrWhiteSpace(probe.Path)
           && probe.Extension is not null
           && probe.MagicPrefix is not null
           && !string.IsNullOrWhiteSpace(probe.Kind)
           && probe.Size >= 0;

    private static bool IsValidHandleInput(string? logicalPath, long length, FileProbe? probe)
        => !string.IsNullOrWhiteSpace(logicalPath)
           && IsValidProbe(probe)
           && string.Equals(probe!.Path, logicalPath, StringComparison.OrdinalIgnoreCase)
           && length == probe.Size;

    internal static bool IsValidTargetSize(uint width, uint height)
        => width <= MaxSurfaceDimension
           && height <= MaxSurfaceDimension
           && (width == 0 || height == 0 || (ulong)width * height <= MaxSurfacePixels);
}
