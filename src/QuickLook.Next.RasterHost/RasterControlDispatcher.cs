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
    Action<RasterOpen, SafeFileHandle?, long> startOpen,
    Action<Task> trackTerminalWorker)
{
    private const uint MaxSurfaceDimension = 8192;
    private const ulong MaxSurfacePixels = 32UL * 1024 * 1024;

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
                    || !IsValidTargetSize(open.TargetWidth, open.TargetHeight))
                {
                    sourceHandle.Dispose();
                    if (IsValidRequestId(open.RequestId))
                        await channel.SendAsync(new PreviewError(open.RequestId, "Invalid handle preview request."));
                    break;
                }
                await BeginAsync(new RasterOpen(
                    open.RequestId, open.LogicalPath, open.Probe, open.TargetWidth, open.TargetHeight,
                    open.PrepareAnimation, open.HdrDisplayEnabled), sourceHandle, open.SourceLength);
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

            case PreviewImagePrefetch prefetch:
                SafeFileHandle prefetchHandle;
                try
                {
                    prefetchHandle = WindowsHandleTransfer.TakeLocalFileHandle(prefetch.SourceHandle, prefetch.SourceLength);
                }
                catch (Exception ex)
                {
                    DiagLog.Write("RasterHost", $"prefetch HANDLE adoption failed request={prefetch.RequestId}: {ex.Message}");
                    await channel.SendAsync(new PreviewImagePrefetchReady(prefetch.RequestId, Decoded: false));
                    break;
                }
                trackTerminalWorker(PrefetchAsync(prefetch, prefetchHandle));
                break;

            case PreviewImageMetadataOpen metadata
                when IsValidRequestId(metadata.RequestId)
                     && IsValidRequestId(metadata.PreviewRequestId):
                await metadataScheduler.OpenAsync(metadata, sessions.SourceFor(metadata.PreviewRequestId));
                break;

            case PreviewImageMetadataClose metadataClose when IsValidRequestId(metadataClose.RequestId):
                await metadataScheduler.CloseAsync(metadataClose.RequestId);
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

    // Optional work: every refusal is an ordinary reply, never a preview error.
    private async Task PrefetchAsync(PreviewImagePrefetch prefetch, SafeFileHandle source)
    {
        bool decoded = false;
        using (source)
        {
            if (IsValidRequestId(prefetch.RequestId)
                && prefetch.SourceLength is > 0 and <= ImagePrefetcher.MaxSourceBytes
                && IsValidHandleInput(prefetch.LogicalPath, prefetch.SourceLength, prefetch.Probe)
                && IsValidTargetSize(prefetch.TargetWidth, prefetch.TargetHeight)
                && NativeImageDecoder.UsesHandleInput(prefetch.LogicalPath, prefetch.Probe))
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
