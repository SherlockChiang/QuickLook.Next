using System.Collections.Concurrent;
using System.Diagnostics;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

internal sealed class PdfPageScheduler(
    PipeChannel channel,
    CompositionProducer producer,
    SemaphoreSlim surfacePublishGate,
    Func<string?> getActiveRequestId)
{
    private static readonly TimeSpan ThumbnailYield = TimeSpan.FromMilliseconds(15);

    private readonly ConcurrentDictionary<string, PdfPreviewSession> _sessions = new();
    private readonly ConcurrentDictionary<(string RequestId, int PageIndex, long PageGeneration), CancellationTokenSource> _renders = new();

    public async Task OpenAsync(
        RasterOpen open,
        Func<Task<PdfPreviewSession>> openSession,
        CancellationToken cancellationToken)
    {
        await CloseDocumentAsync(open.RequestId);
        PdfPreviewSession? session = await openSession();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = session.FirstPageSize;
            uint pageCount = session.PageCount;
            var pageGeometries = session.PageGeometries;
            await surfacePublishGate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(open.RequestId, getActiveRequestId(), StringComparison.Ordinal))
                    return;

                _sessions[open.RequestId] = session;
                session = null;
                try
                {
                    await channel.SendAsync(new PreviewReady(
                        open.RequestId,
                        "pdf",
                        $"{Path.GetFileName(open.Probe.Path)} — {pageCount} pages",
                        first.Width,
                        first.Height)
                    {
                        PageCount = checked((int)pageCount),
                        PageWidth = first.Width,
                        PageHeight = first.Height,
                        PdfPageGeometries = pageGeometries,
                    });
                }
                catch
                {
                    if (_sessions.TryRemove(open.RequestId, out var failed))
                        await DisposePdfSessionAsync(failed, open.RequestId);
                    throw;
                }
            }
            finally
            {
                surfacePublishGate.Release();
            }
        }
        finally
        {
            if (session is not null)
                await DisposePdfSessionAsync(session, open.RequestId);
        }
    }

    private static async Task DisposePdfSessionAsync(PdfPreviewSession session, string requestId)
    {
        try { await session.DisposeAsync(); }
        catch (TimeoutException)
        {
            DiagLog.Write("RasterHost", $"PDF render drain timed out; exiting host: request={requestId}");
            SupervisedHostProcessPolicy.ExitImmediately(31);
        }
    }

    public async Task RenderAsync(PreviewPageOpen page)
    {
        PdfPageRenderCancellation.CancelSuperseded(
            _renders, page.RequestId, page.PageIndex, page.PageGeneration);
        var key = (page.RequestId, page.PageIndex, page.PageGeneration);
        var pageCts = new CancellationTokenSource();
        if (!_renders.TryAdd(key, pageCts))
        {
            pageCts.Dispose();
            DiagLog.Write("RasterHost", $"page render coalesced: request={page.RequestId} page={page.PageIndex}");
            return;
        }

        try
        {
            if (!_sessions.TryGetValue(page.RequestId, out var session))
            {
                await channel.SendAsync(new PreviewPageError(page.RequestId, page.PageIndex, page.PageGeneration, false, "PDF session is no longer available"));
                return;
            }

            var rendered = await session.RenderPageAsync(page.PageIndex, page.Scale, pageCts.Token);
            await surfacePublishGate.WaitAsync(pageCts.Token);
            try
            {
                pageCts.Token.ThrowIfCancellationRequested();
                if (!string.Equals(page.RequestId, getActiveRequestId(), StringComparison.Ordinal))
                    return;
                if (!_sessions.TryGetValue(page.RequestId, out var current) || !ReferenceEquals(current, session))
                    return;
                if (!_renders.TryGetValue(key, out var currentCts) || !ReferenceEquals(currentCts, pageCts))
                    return;

                var uploadWatch = Stopwatch.StartNew();
                SurfaceTransfer handle = producer.CreatePresentedPageSurface(
                    page.RequestId, page.PageIndex, page.PageGeneration, rendered.Bgra, rendered.Width, rendered.Height);
                uploadWatch.Stop();
                DiagLog.Write("RasterHost", $"pdf page surface upload/create {uploadWatch.ElapsedMilliseconds}ms; request={page.RequestId}; page={page.PageIndex}; bytes={rendered.Bgra.Length}");
                var sendWatch = Stopwatch.StartNew();
                await channel.SendAsync(new PreviewSurface(
                    page.RequestId, handle.HostHandle, (uint)rendered.Width, (uint)rendered.Height, 96.0,
                    PreviewSurfaceFormats.SdrBgra8, page.PageIndex, page.PageGeneration)
                {
                    TransferId = handle.TransferId,
                });
                sendWatch.Stop();
                DiagLog.Write("RasterHost", $"pdf page surface send {sendWatch.ElapsedMilliseconds}ms; request={page.RequestId}; page={page.PageIndex}");
            }
            finally
            {
                surfacePublishGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            DiagLog.Write("RasterHost", $"page render canceled: request={page.RequestId} page={page.PageIndex}");
        }
        catch (TimeoutException ex)
        {
            if (pageCts.IsCancellationRequested)
                return;
            DiagLog.Write(
                "RasterHost",
                $"page render timed out: request={page.RequestId} page={page.PageIndex}; detail={ex}");
            await channel.SendAsync(new PreviewPageError(
                page.RequestId,
                page.PageIndex,
                page.PageGeneration,
                true,
                "PDF page render timed out."));
        }
        catch (Exception ex)
        {
            if (pageCts.IsCancellationRequested)
                return;
            DiagLog.Write("RasterHost", $"page render failed: {ex.Message}");
            await channel.SendAsync(new PreviewPageError(
                page.RequestId,
                page.PageIndex,
                page.PageGeneration,
                false,
                "PDF page render failed."));
        }
        finally
        {
            _renders.TryRemove(new KeyValuePair<(string, int, long), CancellationTokenSource>(key, pageCts));
            pageCts.Dispose();
        }
    }

    /// <summary>Null when the document is not open any more.</summary>
    public async Task<NativeDecodedImage?> DrawThumbnailAsync(PreviewPageThumbnailOpen page, CancellationToken cancellationToken)
    {
        // A document draws one page at a time, and the ones that are read come first.
        while (!_renders.IsEmpty)
            await Task.Delay(ThumbnailYield, cancellationToken);
        return _sessions.TryGetValue(page.PreviewRequestId, out PdfPreviewSession? session)
            ? await session.DrawThumbnailAsync(page.PageIndex, page.MaxWidth, page.MaxHeight, cancellationToken)
            : null;
    }

    public void CancelPage(string requestId, int pageIndex, long pageGeneration)
    {
        if (_renders.TryRemove((requestId, pageIndex, pageGeneration), out var cts))
            Cancel(cts);
    }

    public async Task CloseDocumentAsync(string requestId)
    {
        CancelWaiters(requestId);
        if (_sessions.TryRemove(requestId, out var session))
            await DisposePdfSessionAsync(session, requestId);
    }

    // Cancel waiters before draining terminal workers. Their shared WinRT renders are
    // drained separately by the document session, which owns the input stream.
    public void CancelWaiters(string? requestId = null)
    {
        foreach (var pair in _renders)
        {
            if ((requestId is null || pair.Key.RequestId == requestId) && _renders.TryRemove(pair))
                Cancel(pair.Value);
        }
    }

    private static void Cancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task DisposeSessionsAsync()
    {
        foreach (PdfPreviewSession session in _sessions.Values)
            await DisposePdfSessionAsync(session, "pipe-disconnect");
        _sessions.Clear();
    }
}
