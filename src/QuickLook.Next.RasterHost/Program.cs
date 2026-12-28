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
// RasterHostSupervisor sets the power mode at launch and on foreground transitions.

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
var decodedImages = new DecodedImageCache();
var prefetcher = new ImagePrefetcher(decodedImages);
// A slot of its own, so the filmstrip never delays the next image. The pixels are sent, not kept.
var thumbnails = new ImagePrefetcher(new DecodedImageCache(maxEntries: 1), TimeSpan.FromSeconds(4));
var waveforms = new AudioWaveformScheduler(
    message => channel.SendAsync(message), (source, length, name) => new AudioWaveformReader(source, length, name));
var idleTrimmer = new IdleTrimmer(producer, decodedImages);
var sessions = new RasterSessionManager();
var terminalWorkers = new ConcurrentDictionary<long, Task>();
long nextTerminalWorkerId = 0;
var surfacePublishGate = new SemaphoreSlim(1, 1);
var metadataScheduler = new ImageMetadataScheduler(channel.SendAsync);
bool authenticated = false;
var animations = new AnimationScheduler(message => channel.SendAsync(message), () => sessions.ActiveRequestId, TrackTerminalWorker);
var images = new ImageDecodePipeline(animations, decodedImages, prefetcher);
var pdfPages = new PdfPageScheduler(channel, producer, surfacePublishGate, () => sessions.ActiveRequestId);
var publisher = new RasterImagePublisher(channel, producer, surfacePublishGate, sessions, animations, images);
var pixels = new ImagePixelsScheduler(
    message => channel.SendAsync(message), ImageDecodePipeline.DecodeFullSizeAsync, TrackTerminalWorker);
var pageThumbnails = new SharedPixelsSender(message => channel.SendAsync(message));
var texts = new ImageTextScheduler(
    message => channel.SendAsync(message), ImageTextRecognizer.RecognizeAsync, TrackTerminalWorker);
var dispatcher = new RasterControlDispatcher(
    channel, producer, idleTrimmer, sessions, surfacePublishGate, animations, pdfPages,
    publisher, metadataScheduler, prefetcher, thumbnails, waveforms, pixels, pageThumbnails, texts, StartOpen, TrackTerminalWorker);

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
                        ImagePrefetchSupported = true,
                        NeighborThumbnailSupported = true,
                        AudioWaveformSupported = true,
                        ImageRegionSupported = true,
                        ImageBackdropSupported = true,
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

            default:
                if (!await dispatcher.DispatchAsync(msg))
                    goto Shutdown;
                break;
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
    prefetcher.Cancel();
    thumbnails.Cancel();
    TrackTerminalWorker(waveforms.CloseAsync(null));
    pixels.Cancel();
    pageThumbnails.Cancel();
    texts.Cancel();
    Task metadataDrain = metadataScheduler.CancelAndDrainAsync();
    await DrainTerminalWorkersAsync();
    await metadataDrain;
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

void StartOpen(RasterOpen open, SafeFileHandle? sourceHandle, long sourceLength)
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
    if (open.RetainOnly && sourceHandle is not null)
    {
        // The App already shows this image. Take the file before the next message, which may need it.
        if (!sessions.TryActivate(open, RetainImage(open, sourceHandle, sourceLength)))
            sourceHandle.Dispose();
        sessions.FinishOpen(open);
        return;
    }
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
                        RasterPreviewSession retainedSource = RetainImage(open, sourceHandle, sourceLength);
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
                            if (!await publisher.PublishAsync(open, lease, token))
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
                await publisher.PublishAsync(open, null, token);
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
                    ? RasterImagePublisher.CreateImagePreviewError(open.RequestId, open.Probe.Extension)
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

static RasterPreviewSession RetainImage(RasterOpen open, SafeFileHandle sourceHandle, long sourceLength)
    => new RasterPreviewSession(
        sourceHandle,
        sourceLength,
        Path.GetFileName(open.Path),
        NativeImageDecoder.SupportsHandleAnimation(open.Path, open.Probe)
            ? RetainedRasterOperations.StaticImage
                | RetainedRasterOperations.Animation
                | RetainedRasterOperations.Metadata
            : RetainedRasterOperations.StaticImage
                | RetainedRasterOperations.Metadata);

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
