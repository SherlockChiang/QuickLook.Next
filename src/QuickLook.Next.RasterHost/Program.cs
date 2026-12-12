using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using QuickLook.Next.RasterHost;

SupervisedHostProcessPolicy.SuppressInteractiveErrorUi();

// RasterHost: the .NET surface process. It owns D3D shared-surface production plus Windows-only render
// bridges (PDF pages and shell thumbnails). Preview business logic should live in Rust or the App UI.
NativeImageDecoder.EnsureCompatible();


if (GetArg(args, "--smoke-system-image-corpus") is { } smokeCorpusDir)
{
    await SmokeSystemImageCorpusAsync(smokeCorpusDir, args.Contains("--require-system-codecs", StringComparer.OrdinalIgnoreCase));
    return;
}

string pipeName = GetArg(args, "--pipe") ?? "quicklook_next";
string? sessionToken = GetArg(args, "--session-token");

DiagLog.Init(Path.Combine(AppContext.BaseDirectory, "raster-host.log"));
DiagLog.Write("RasterHost", $"start pid={Environment.ProcessId} pipe={pipeName}");
ProcessPowerMode.SetCurrentBackgroundEfficiency(enabled: true, "RasterHost");

using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
PipeChannel channel;
try
{
    await pipe.ConnectAsync(5000);
    channel = new PipeChannel(pipe);
    DiagLog.Write("RasterHost", "connected to App pipe");
}
catch (Exception ex) { DiagLog.Write("RasterHost", "pipe connect FAILED: " + ex); return; }

using var channelLifetime = channel;
using var producer = new CompositionProducer();
var idleTrimmer = new IdleTrimmer(producer);
var sessions = new RasterSessionManager();
var terminalWorkers = new ConcurrentDictionary<long, Task>();
long nextTerminalWorkerId = 0;
var surfacePublishGate = new SemaphoreSlim(1, 1);
var metadataRequests = new ConcurrentDictionary<string, ImageMetadataRequestState>();
TimeSpan imageMetadataTimeout = TimeSpan.FromMilliseconds(1500);
bool authenticated = false;
var animations = new AnimationScheduler(message => channel.SendAsync(message), () => sessions.ActiveRequestId, TrackTerminalWorker);
var images = new ImageDecodePipeline(animations);
var pdfPages = new PdfPageScheduler(channel, producer, surfacePublishGate, () => sessions.ActiveRequestId);
const uint MaxSurfaceDimension = 8192;
const ulong MaxSurfacePixels = 32UL * 1024 * 1024;

while (true)
{
    ControlMessage? msg;
    try { msg = await channel.ReceiveAsync(); }
    catch (Exception ex) { DiagLog.Write("RasterHost", "receive ended: " + ex.Message); break; }
    if (msg is null) { DiagLog.Write("RasterHost", "pipe EOF"); break; }
    idleTrimmer.Touch();
    DiagLog.Write("RasterHost", "recv " + msg.GetType().Name);

    try
    {
        switch (msg)
        {
            case Hello hello when !authenticated:
                if (string.IsNullOrWhiteSpace(sessionToken)
                    || !string.Equals(hello.SessionToken, sessionToken, StringComparison.Ordinal))
                {
                    DiagLog.Write("RasterHost", "rejected unauthenticated pipe client");
                    goto Shutdown;
                }
                try
                {
                    WindowsHandleTransfer.VerifyNamedPipeServerProcess(pipe.SafePipeHandle, hello.AppProcessId);
                    producer.Initialize();
                    await channel.SendAsync(new HostReady(producer.AdapterLuid)
                    {
                        HdrScRgbSurfaceSupported = producer.HdrScRgbSurfaceSupported,
                        ImageRefreshSupported = true,
                    });
                    authenticated = true;
                }
                catch (Exception ex)
                {
                    DiagLog.Write("RasterHost", "authentication initialization failed: " + ex.Message);
                    goto Shutdown;
                }
                DiagLog.Write("RasterHost", $"initialized; sent host.ready");
                break;

            case var _ when !authenticated:
                DiagLog.Write("RasterHost", "rejected control message before authentication");
                goto Shutdown;

            case Hello:
                DiagLog.Write("RasterHost", "rejected repeated authentication");
                goto Shutdown;

            case PreviewOpen open when IsValidRequestId(open.RequestId)
                                       && !string.IsNullOrWhiteSpace(open.Path)
                                       && IsValidProbe(open.Probe)
                                       && IsValidTargetSize(open.TargetWidth, open.TargetHeight):
                await surfacePublishGate.WaitAsync();
                try
                {
                    StartOpen(new RasterOpen(
                        open.RequestId,
                        open.Path,
                        open.Probe,
                        open.TargetWidth,
                        open.TargetHeight,
                        open.PrepareAnimation,
                        open.HdrDisplayEnabled));
                }
                finally
                {
                    surfacePublishGate.Release();
                }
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
                    || string.IsNullOrWhiteSpace(open.LogicalPath)
                    || !IsValidProbe(open.Probe)
                    || !string.Equals(open.Probe.Path, open.LogicalPath, StringComparison.OrdinalIgnoreCase)
                    || open.SourceLength != open.Probe.Size
                    || !IsValidTargetSize(open.TargetWidth, open.TargetHeight))
                {
                    sourceHandle.Dispose();
                    if (IsValidRequestId(open.RequestId))
                        await channel.SendAsync(new PreviewError(open.RequestId, "Invalid handle preview request."));
                    break;
                }
                await surfacePublishGate.WaitAsync();
                try
                {
                    StartOpen(
                        new RasterOpen(
                            open.RequestId,
                            open.LogicalPath,
                            open.Probe,
                            open.TargetWidth,
                            open.TargetHeight,
                            open.PrepareAnimation,
                            open.HdrDisplayEnabled),
                        sourceHandle,
                        open.SourceLength);
                }
                finally
                {
                    surfacePublishGate.Release();
                }
                break;

            case PreviewAnimationFramesOpen animation when IsValidRequestId(animation.RequestId)
                                                              && IsValidRequestId(animation.PreviewRequestId)
                                                              && IsValidAnimationTargetSize(animation.TargetWidth, animation.TargetHeight)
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
                        || !IsImage(refreshParent.Probe)
                        || refreshParent.PrepareAnimation
                        || !IsValidTargetSize(refresh.TargetWidth, refresh.TargetHeight)
                        || sessions.SourceFor(refresh.RequestId) is not { } refreshSource
                        || refreshSource.TryBeginRefresh(refresh.ImageGeneration) is not { } refreshLease)
                    {
                        await channel.SendAsync(new PreviewImageRefreshError(refresh.RequestId, refresh.ImageGeneration));
                        break;
                    }
                    StartImageRefresh(refreshParent, refresh, refreshLease);
                }
                finally
                {
                    surfacePublishGate.Release();
                }
                break;

            case PreviewImageRefreshClose refreshClose when IsValidRequestId(refreshClose.RequestId) && refreshClose.ImageGeneration > 0:
                if (sessions.SourceFor(refreshClose.RequestId) is { } session)
                    session.CancelRefresh(refreshClose.ImageGeneration);
                TrackTerminalWorker(Task.Delay(250).ContinueWith(
                    _ => producer.ReleasePage(refreshClose.RequestId, -1, refreshClose.ImageGeneration),
                    TaskContinuationOptions.OnlyOnRanToCompletion));
                break;

            case PreviewImageMetadataOpen metadata
                when IsValidRequestId(metadata.RequestId)
                     && IsValidRequestId(metadata.PreviewRequestId):
                if (sessions.SourceFor(metadata.PreviewRequestId) is not { } metadataParent
                    || !metadataParent.TryAcquire(
                        RetainedRasterOperations.Metadata,
                        out RetainedRasterSourceLease? metadataLease)
                    || metadataLease is null)
                {
                    await channel.SendAsync(new PreviewError(
                        metadata.RequestId,
                        "Image metadata source is no longer available."));
                }
                else
                {
                    StartImageMetadataRead(metadata, metadataLease);
                }
                break;

            case PreviewImageMetadataClose metadataClose when IsValidRequestId(metadataClose.RequestId):
                await CloseImageMetadataAsync(metadataClose.RequestId);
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
                TrackTerminalWorker(pdfPages.RenderAsync(page));
                break;

            case PreviewPageClose pageClose when IsValidRequestId(pageClose.RequestId)
                                             && pageClose.PageIndex >= 0
                                             && pageClose.PageGeneration > 0:
                pdfPages.CancelPage(pageClose.RequestId, pageClose.PageIndex, pageClose.PageGeneration);
                TrackTerminalWorker(Task.Delay(250).ContinueWith(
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
                goto Shutdown;
        }
    }
    catch (Exception ex) { DiagLog.Write("RasterHost", "handler error: " + ex.Message); }
}

Shutdown:
int terminalExitCode = 0;
try
{
    await idleTrimmer.DisposeAsync();
    if (sessions.ActiveRequestId is { } currentId)
        sessions.Close(currentId);
    pdfPages.CancelWaiters();
    animations.CancelAll();
    ImageMetadataRequestState[] remainingMetadataRequests = metadataRequests.Values.ToArray();
    foreach (ImageMetadataRequestState request in remainingMetadataRequests)
    {
        metadataRequests.TryRemove(request.RequestId, out _);
        request.Cancel();
    }
    await DrainTerminalWorkersAsync();
    await DrainMetadataWorkersAsync(remainingMetadataRequests);
    await pdfPages.DisposeSessionsAsync();
}
catch (Exception ex)
{
    terminalExitCode = 31;
    DiagLog.Write("RasterHost", "terminal cleanup failed: " + ex);
}

// The App owns this supervised process and pipe EOF is terminal. Windows can reclaim the remaining
// process-scoped WinRT/DXGI graph atomically; unwinding that graph through CLR shutdown can otherwise
// let injected graphics layers raise a non-continuable bare FACILITY_DXGI exception after all managed
// work has drained.
DiagLog.Write("RasterHost", $"pipe cleanup complete; exiting process code={terminalExitCode}");
SupervisedHostProcessPolicy.ExitImmediately(terminalExitCode);

void TrackTerminalWorker(Task worker)
{
    long workerId = Interlocked.Increment(ref nextTerminalWorkerId);
    terminalWorkers[workerId] = worker;
    _ = worker.ContinueWith(
        completed =>
        {
            terminalWorkers.TryRemove(workerId, out _);
            if (completed.IsFaulted)
                DiagLog.Write("RasterHost", "terminal worker ERROR: " + completed.Exception);
        },
        CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
}

async Task DrainTerminalWorkersAsync()
{
    TimeSpan budget = TimeSpan.FromSeconds(5);
    long started = Stopwatch.GetTimestamp();
    while (true)
    {
        Task[] workers = terminalWorkers.Values.ToArray();
        if (workers.Length == 0)
            return;

        TimeSpan remaining = budget - Stopwatch.GetElapsedTime(started);
        if (remaining <= TimeSpan.Zero)
        {
            DiagLog.Write("RasterHost", $"terminal worker drain timed out; exiting host: workers={workers.Length}");
            SupervisedHostProcessPolicy.ExitImmediately(31);
        }

        try
        {
            await Task.WhenAll(workers).WaitAsync(remaining);
        }
        catch (TimeoutException)
        {
            DiagLog.Write("RasterHost", $"terminal worker drain timed out; exiting host: workers={workers.Length}");
            SupervisedHostProcessPolicy.ExitImmediately(31);
        }
        catch (Exception ex)
        {
            DiagLog.Write("RasterHost", "terminal worker drain observed a failed task: " + ex);
        }
    }
}

async Task DrainMetadataWorkersAsync(ImageMetadataRequestState[] requests)
{
    if (requests.Length == 0)
        return;

    // Metadata workers honor their own cancellation and 1.5s reader timeouts, but every terminal
    // drain needs a hard budget: an unbounded await here would keep the host alive indefinitely
    // if a reader stalls inside a native call under load.
    TimeSpan budget = TimeSpan.FromSeconds(10);
    try
    {
        await Task.WhenAll(requests.Select(static request => request.Worker))
            .WaitAsync(budget);
    }
    catch (TimeoutException)
    {
        DiagLog.Write(
            "RasterHost",
            $"metadata worker drain timed out; exiting host: workers={requests.Length}");
        SupervisedHostProcessPolicy.ExitImmediately(31);
    }
    catch (Exception ex)
    {
        DiagLog.Write("RasterHost", "metadata worker drain observed a failed task: " + ex);
    }
}

void StartOpen(RasterOpen open, SafeFileHandle? sourceHandle = null, long sourceLength = 0)
{
    // A new open means the App has completed the previous Close -> Open transition, so surfaces
    // retired by that previous preview are no longer needed by its compositor visual.
    producer.ReleaseRetired();
    string? previousRequestId = sessions.ActiveRequestId;
    CancellationToken token = sessions.Begin(open, needsAdoption: sourceHandle is not null);
    if (previousRequestId is not null)
    {
        animations.CloseParent(previousRequestId);
        TrackTerminalWorker(pdfPages.CloseDocumentAsync(previousRequestId));
    }
    idleTrimmer.SetPreviewActive(true);
    Task worker = Task.Run(async () =>
    {
        try
        {
            if (sourceHandle is not null)
            {
                try
                {
                    if (IsPdf(open.Probe))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!sessions.TryActivate(open))
                            return;
                        await pdfPages.OpenAsync(
                            open,
                            () => PdfPreviewSession.OpenHandleAsync(
                                sourceHandle,
                                sourceLength,
                                Path.GetFileName(open.Path)),
                            token);
                        return;
                    }
                    if (NativeImageDecoder.UsesHandleInput(open.Path, open.Probe))
                    {
                        var retainedSource = new RasterPreviewSession(
                            sourceHandle,
                            sourceLength,
                            Path.GetFileName(open.Path),
                            NativeImageDecoder.SupportsHandleAnimation(open.Path, open.Probe)
                                ? RetainedRasterOperations.StaticImage
                                    | RetainedRasterOperations.Animation
                                    | RetainedRasterOperations.Metadata
                                : RetainedRasterOperations.StaticImage
                                    | RetainedRasterOperations.Metadata);
                        sourceHandle = null;
                        if (!sessions.TryActivate(open, retainedSource))
                        {
                            retainedSource.Dispose();
                            return;
                        }
                        token.ThrowIfCancellationRequested();
                        if (!retainedSource.TryAcquire(
                                RetainedRasterOperations.StaticImage,
                                out RetainedRasterSourceLease? lease)
                            || lease is null)
                        {
                            sessions.ReleaseSource(open);
                            await surfacePublishGate.WaitAsync(token);
                            try
                            {
                                if (sessions.IsCurrent(open))
                                    await channel.SendAsync(new PreviewError(open.RequestId, "Could not lease raster input."));
                            }
                            finally
                            {
                                surfacePublishGate.Release();
                            }
                            return;
                        }
                        using (lease)
                            if (!await HandleImageOpenAsync(open, lease, token))
                                sessions.ReleaseSource(open);
                        return;
                    }
                    await channel.SendAsync(new PreviewError(
                        open.RequestId,
                        "HANDLE preview kind is not supported by RasterHost."));
                    return;
                }
                finally
                {
                    sourceHandle?.Dispose();
                }
            }
            token.ThrowIfCancellationRequested();
            if (IsPdf(open.Probe))
                await pdfPages.OpenAsync(open, () => PdfPreviewSession.OpenAsync(open.Path), token);
            else if (IsImage(open.Probe))
                await HandleImageOpenAsync(open, null, token);
            else
                await channel.SendAsync(new PreviewError(open.RequestId, "No raster provider handled the file."));
        }
        catch (OperationCanceledException)
        {
            DiagLog.Write("RasterHost", $"open canceled: request={open.RequestId}");
        }
        catch (Exception ex)
        {
            DiagLog.Write("RasterHost", "open task ERROR: " + ex);
            await surfacePublishGate.WaitAsync();
            try
            {
                if (!sessions.IsCurrent(open))
                    return;
                animations.DiscardPrepared(open.RequestId);
                sessions.ReleaseSource(open);
                await channel.SendAsync(IsImage(open.Probe)
                    ? CreateImagePreviewError(open.RequestId, open.Probe.Extension)
                    : PreviewError.InternalFailure(open.RequestId, "open", open.Probe?.Extension));
            }
            catch { }
            finally
            {
                surfacePublishGate.Release();
            }
        }
        finally
        {
            sessions.FinishOpen(open);
        }
    });
    TrackTerminalWorker(worker);
}

void StartImageRefresh(RasterOpen parent, PreviewImageRefresh refresh, RasterPreviewSession.Refresh lease)
{
    TrackTerminalWorker(Task.Run(async () =>
    {
        using (lease)
        {
            try
            {
                await HandleImageOpenAsync(parent, lease.Source, lease.Token, refresh);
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
    }));
}

async Task<bool> HandleImageOpenAsync(
    RasterOpen parent,
    RetainedRasterSourceLease? source,
    CancellationToken cancellationToken,
    PreviewImageRefresh? refresh = null)
{
    RasterOpen open = refresh is null ? parent : RefreshOpen(parent, refresh);
    long imageGeneration = refresh?.ImageGeneration ?? 0;
    bool hdrAllowed = open.HdrDisplayEnabled && producer.HdrScRgbSurfaceSupported;
    NativeDecodedImage? image = source is not null
        ? await images.DecodeHandleAsync(open, source, hdrAllowed, cancellationToken)
        : await images.DecodePathAsync(open, hdrAllowed, cancellationToken);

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
                await channel.SendAsync(CreateImagePreviewError(open.RequestId, open.Probe.Extension));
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

static string GetHdrFallbackReason(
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

static void LogHdrDecision(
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

async Task<bool> PublishImageWaveformAsync(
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

void StartImageMetadataRead(
    PreviewImageMetadataOpen metadata,
    RetainedRasterSourceLease source)
{
    var request = new ImageMetadataRequestState(metadata.RequestId, metadata.PreviewRequestId, source);
    if (!metadataRequests.TryAdd(metadata.RequestId, request))
    {
        request.Dispose();
        _ = channel.SendAsync(new PreviewError(
            metadata.RequestId,
            "Image metadata request is already active."));
        return;
    }

    request.Worker = Task.Run(async () =>
    {
        try
        {
            Task<NativeImageMetadataResult> nativeTask =
                NativeImageMetadataReader.TryReadHandleAsync(
                    request.Source.Handle,
                    request.Source.Length,
                    request.Source.LogicalName,
                    imageMetadataTimeout,
                    request.Cancellation.Token);
            Task<ImageMetadata?> propertyHandlerTask =
                WindowsPropertyHandlerMetadataReader.TryReadHandleAsync(
                    request.Source.Handle,
                    request.Source.Length,
                    request.Source.LogicalName,
                    imageMetadataTimeout,
                    request.Cancellation.Token);
            Task<ImageMetadata?> systemTask =
                SystemImageMetadataReader.TryReadHandleAsync(
                    request.Source.Handle,
                    request.Source.Length,
                    request.Source.LogicalName,
                    imageMetadataTimeout,
                    request.Cancellation.Token);
            await Task.WhenAll(nativeTask, propertyHandlerTask, systemTask);
            NativeImageMetadataResult result = await nativeTask;
            ImageMetadata? metadataResult = SystemImageMetadataReader.Merge(
                WindowsPropertyHandlerMetadataReader.Merge(
                    result.Metadata,
                    await propertyHandlerTask),
                await systemTask);
            request.Cancellation.Token.ThrowIfCancellationRequested();
            if (!metadataRequests.TryGetValue(metadata.RequestId, out var current)
                || !ReferenceEquals(current, request))
            {
                return;
            }

            if (metadataResult is not null)
            {
                await channel.SendAsync(new PreviewImageMetadataReady(
                    metadata.RequestId,
                    metadata.PreviewRequestId,
                    metadataResult),
                    request.Cancellation.Token);
            }
            else if (!result.IsSupported)
            {
                await channel.SendAsync(new PreviewError(
                    metadata.RequestId,
                    "Image metadata is not available in this RasterHost."),
                    request.Cancellation.Token);
            }
            else
            {
                await channel.SendAsync(new PreviewError(
                    metadata.RequestId,
                    NativeImageMetadataReader.DescribeStatus(result.Status)),
                    request.Cancellation.Token);
            }
        }
        catch (OperationCanceledException)
        {
            DiagLog.Write(
                "RasterHost",
                $"image metadata canceled: request={metadata.RequestId} parent={metadata.PreviewRequestId}");
        }
        catch (Exception ex)
        {
            DiagLog.Write(
                "RasterHost",
                $"image metadata failed: request={metadata.RequestId} parent={metadata.PreviewRequestId}: {ex}");
            if (metadataRequests.TryGetValue(metadata.RequestId, out var current)
                && ReferenceEquals(current, request)
                && !request.Cancellation.IsCancellationRequested)
            {
                try
                {
                    await channel.SendAsync(new PreviewError(
                        metadata.RequestId,
                        "Image metadata extraction failed."),
                        request.Cancellation.Token);
                }
                catch { }
            }
        }
        finally
        {
            ((ICollection<KeyValuePair<string, ImageMetadataRequestState>>)metadataRequests)
                .Remove(new KeyValuePair<string, ImageMetadataRequestState>(metadata.RequestId, request));
            request.Dispose();
        }
    });
}

async Task CloseImageMetadataAsync(string requestId)
{
    if (metadataRequests.TryRemove(requestId, out ImageMetadataRequestState? request))
    {
        request.Cancel();
        await request.Worker;
    }
}

static bool IsPdf(QuickLook.Next.Contracts.FileProbe probe)
    => probe.Kind.Equals("pdf", StringComparison.OrdinalIgnoreCase)
       || probe.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
       || (probe.MagicPrefix.Length >= 4
           && probe.MagicPrefix[0] == (byte)'%'
           && probe.MagicPrefix[1] == (byte)'P'
            && probe.MagicPrefix[2] == (byte)'D'
            && probe.MagicPrefix[3] == (byte)'F');

static bool IsImage(QuickLook.Next.Contracts.FileProbe probe)
    => probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase);

static PreviewError CreateImagePreviewError(string requestId, string extension)
    => ImageCodecPolicy.RequiresSystemCodec(extension)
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

static bool IsValidRequestId(string? requestId)
    => requestId is { Length: 32 } && requestId.All(static c => char.IsAsciiHexDigit(c));

static bool IsValidProbe(QuickLook.Next.Contracts.FileProbe? probe)
    => probe is not null
       && !string.IsNullOrWhiteSpace(probe.Path)
       && probe.Extension is not null
       && probe.MagicPrefix is not null
       && !string.IsNullOrWhiteSpace(probe.Kind)
       && probe.Size >= 0;

static bool IsValidTargetSize(uint width, uint height)
    => width <= MaxSurfaceDimension
       && height <= MaxSurfaceDimension
       && (width == 0 || height == 0 || (ulong)width * height <= MaxSurfacePixels);

// A zoom refresh may ask for a larger decode box; zero keeps the original open's box.
static RasterOpen RefreshOpen(RasterOpen parent, PreviewImageRefresh refresh)
    => refresh.TargetWidth > 0 && refresh.TargetHeight > 0
        ? parent with
        {
            HdrDisplayEnabled = refresh.HdrDisplayEnabled,
            TargetWidth = refresh.TargetWidth,
            TargetHeight = refresh.TargetHeight,
        }
        : parent with { HdrDisplayEnabled = refresh.HdrDisplayEnabled };

static bool IsValidAnimationTargetSize(uint width, uint height)
    => IsValidTargetSize(width, height);

static async Task SmokeSystemImageCorpusAsync(string corpusDir, bool requireSystemCodecs)
{
    string[] files = ["jpeg-cmyk.jpg", "jpeg-wide-gamut-icc.jpg", "avif-still.avif", "heic-still.heic", "jxl-still.jxl"];
    int decoded = 0;
    var failures = new List<string>();
    foreach (string file in files)
    {
        string path = Path.Combine(corpusDir, file);
        if (!File.Exists(path))
        {
            failures.Add($"missing {file}");
            continue;
        }

        try
        {
            NativeDecodedImage? image = await SystemImageDecoder.TryDecodeAsync(path, CancellationToken.None, 512, 512);
            if (image is null)
            {
                string message = $"system codec did not decode {file}";
                if (requireSystemCodecs || file is "jpeg-cmyk.jpg" or "jpeg-wide-gamut-icc.jpg" or "avif-still.avif" or "heic-still.heic") failures.Add(message);
                else Console.WriteLine(message);
                continue;
            }
            decoded++;
            Console.WriteLine($"decoded {file}: {image.Width}x{image.Height} original={image.OriginalWidth}x{image.OriginalHeight}");
        }
        catch (Exception ex)
        {
            if (requireSystemCodecs || file is "jpeg-cmyk.jpg" or "jpeg-wide-gamut-icc.jpg" or "avif-still.avif" or "heic-still.heic") failures.Add($"{file}: {ex.Message}");
            else Console.WriteLine($"system codec failed {file}: {ex.Message}");
        }
    }

    Console.WriteLine($"system image corpus smoke decoded={decoded}/{files.Length}");
    if (failures.Count > 0)
    {
        foreach (string failure in failures)
            Console.Error.WriteLine(failure);
        Environment.ExitCode = 1;
    }
}

static string? GetArg(string[] a, string key)
{
    for (int i = 0; i < a.Length - 1; i++)
        if (a[i] == key) return a[i + 1];
    return null;
}

internal sealed class ImageMetadataRequestState(
    string requestId,
    string previewRequestId,
    RetainedRasterSourceLease source) : IDisposable
{
    private int _disposed;

    public string RequestId { get; } = requestId;
    public string PreviewRequestId { get; } = previewRequestId;
    public RetainedRasterSourceLease Source { get; } = source;
    public CancellationTokenSource Cancellation { get; } = new();
    public Task Worker { get; set; } = Task.CompletedTask;

    public void Cancel()
    {
        try { Cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Source.Dispose();
        Cancellation.Dispose();
    }
}
