using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.ParserHost;

/// <summary>
/// PDF documents that stay parsed for text selection and the table of contents. A document needs its
/// HANDLE only until it is parsed, and lives until the App closes the request that opened it.
/// </summary>
internal sealed class PdfDocumentRequests(
    PipeChannel channel,
    ConcurrentDictionary<string, CancellationTokenSource> requests)
{
    // The App waits for a few answers at a time.
    private const int MaxPageRequestsPerDocument = 4;
    private readonly ConcurrentDictionary<string, OpenDocument> _documents = new(StringComparer.Ordinal);
    // Parsing a large file can take a good part of the host's memory limit.
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    /// <summary>Takes over the HANDLE. Only the control loop calls this, one message at a time.</summary>
    public async Task OpenAsync(PdfDocumentOpenHandle open, SafeFileHandle source)
    {
        if (!Path.GetExtension(open.LogicalPath ?? "").Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            || open.SourceLength is < 0 or > NativeAbi.MaxPdfTextInputBytes)
        {
            source.Dispose();
            await channel.SendAsync(new PreviewError(open.RequestId, "Invalid PDF document request."));
            return;
        }

        var cancellation = new CancellationTokenSource();
        if (_documents.ContainsKey(open.RequestId) || !requests.TryAdd(open.RequestId, cancellation))
        {
            source.Dispose();
            cancellation.Dispose();
            await channel.SendAsync(new PreviewError(open.RequestId, "Duplicate request ID."));
            return;
        }
        var document = new OpenDocument();
        _documents[open.RequestId] = document;
        _ = Task.Run(() => LoadAsync(open, source, document, cancellation.Token));
    }

    /// <summary>Starts a request for pages. Only the control loop calls this, one message at a time.</summary>
    public async Task OpenPagesAsync(PdfPagesOpen open)
    {
        if (!PdfDocumentJson.IsValidPageRequest(open.FirstPageIndex, open.PageCount))
        {
            await channel.SendAsync(new PreviewError(open.RequestId, "Invalid PDF page request."));
            return;
        }
        if (requests.ContainsKey(open.RequestId)
            || !_documents.TryGetValue(open.DocumentRequestId, out OpenDocument? document)
            || !document.TryBeginPages(MaxPageRequestsPerDocument))
        {
            await channel.SendAsync(new PreviewError(open.RequestId, "PDF document is unavailable."));
            return;
        }
        _ = Task.Run(() => ReadPagesAsync(open, document));
    }

    /// <summary>Ends a document, or stops loading it. Pages that are on their way are given up.</summary>
    public void Close(string requestId)
    {
        if (requests.TryGetValue(requestId, out CancellationTokenSource? cancellation))
        {
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (_documents.TryRemove(requestId, out OpenDocument? document))
            document.Close();
    }

    private async Task LoadAsync(
        PdfDocumentOpenHandle open,
        SafeFileHandle source,
        OpenDocument document,
        CancellationToken cancellationToken)
    {
        bool entered = false;
        bool isReady = false;
        try
        {
            using SafeFileHandle ownedSource = source;
            await _loadGate.WaitAsync(cancellationToken);
            entered = true;
            int status = ParserNativePreview.TryOpenPdfDocumentHandle(
                ownedSource,
                open.SourceLength,
                open.LogicalPath,
                out ulong nativeDocument,
                cancellationToken);
            // A document that was closed meanwhile frees what has just been loaded.
            if (!document.TrySetNative(nativeDocument))
                throw new OperationCanceledException();
            cancellationToken.ThrowIfCancellationRequested();
            (int Status, string? Json) result = status == NativeAbi.StatusOk
                ? ParserNativePreview.TryGetPdfDocumentInfo(nativeDocument)
                : (status, null);
            if (result.Status != NativeAbi.StatusOk || result.Json is null)
            {
                await channel.SendAsync(new PreviewError(
                    open.RequestId,
                    ParserNativePreview.DescribeHandleFailure(result.Status)));
                return;
            }
            if (!PdfDocumentJson.TryParseInfo(result.Json, out PdfDocumentInfo? info, out string? error))
            {
                DiagLog.Write("ParserHost", $"invalid native PDF document request={open.RequestId}: {error}");
                await channel.SendAsync(PreviewError.InternalFailure(open.RequestId, "native-json", ".pdf"));
                return;
            }
            // Before the App hears of it, because it may ask for pages at once.
            isReady = true;
            await channel.SendAsync(new PdfDocumentReady(open.RequestId, info));
        }
        catch (OperationCanceledException)
        {
            await AnswerClosedAsync(open.RequestId);
        }
        catch (Exception ex)
        {
            DiagLog.Write("ParserHost", $"PDF document failed request={open.RequestId}: {ex}");
            try { await channel.SendAsync(PreviewError.InternalFailure(open.RequestId, "pdf-document", ".pdf")); } catch { }
        }
        finally
        {
            if (entered)
                _loadGate.Release();
            if (requests.TryRemove(open.RequestId, out CancellationTokenSource? current))
                current.Dispose();
            if (!isReady)
            {
                _documents.TryRemove(open.RequestId, out _);
                document.Close();
            }
        }
    }

    private async Task ReadPagesAsync(PdfPagesOpen open, OpenDocument document)
    {
        try
        {
            (int Status, string? Json) result = ParserNativePreview.TryGetPdfDocumentPages(
                document.Native,
                open.FirstPageIndex,
                open.PageCount,
                document.Closed);
            if (result.Status != NativeAbi.StatusOk || result.Json is null)
            {
                await channel.SendAsync(new PreviewError(
                    open.RequestId,
                    ParserNativePreview.DescribeHandleFailure(result.Status)));
                return;
            }
            if (!PdfDocumentJson.TryParsePages(
                    result.Json,
                    open.FirstPageIndex,
                    open.PageCount,
                    out PdfPageText[]? pages,
                    out string? error))
            {
                DiagLog.Write("ParserHost", $"invalid native PDF pages request={open.RequestId}: {error}");
                await channel.SendAsync(PreviewError.InternalFailure(open.RequestId, "native-json", ".pdf"));
                return;
            }
            await channel.SendAsync(new PdfPagesReady(open.RequestId, pages));
        }
        catch (OperationCanceledException)
        {
            await AnswerClosedAsync(open.RequestId);
        }
        catch (Exception ex)
        {
            DiagLog.Write("ParserHost", $"PDF pages failed request={open.RequestId}: {ex}");
            try { await channel.SendAsync(PreviewError.InternalFailure(open.RequestId, "pdf-pages", ".pdf")); } catch { }
        }
        finally
        {
            document.EndPages();
        }
    }

    // The App waits for every answer, so that a file that never stops parsing still ends in a timeout.
    private async Task AnswerClosedAsync(string requestId)
    {
        try { await channel.SendAsync(new PreviewError(requestId, "PDF document was closed.")); } catch { }
    }

    /// <summary>The native document of one request, which is freed exactly once.</summary>
    private sealed class OpenDocument
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _closed = new();
        private int _pageRequests;

        public ulong Native { get; private set; }

        public CancellationToken Closed => _closed.Token;

        /// <summary>False when the document was closed before it was loaded. It is freed then.</summary>
        public bool TrySetNative(ulong native)
        {
            lock (_gate)
            {
                if (!_closed.IsCancellationRequested)
                {
                    Native = native;
                    return true;
                }
            }
            ParserNativePreview.ClosePdfDocument(native);
            return false;
        }

        public bool TryBeginPages(int maxRequests)
        {
            lock (_gate)
            {
                if (Native == 0 || _pageRequests >= maxRequests || _closed.IsCancellationRequested)
                    return false;
                _pageRequests++;
                return true;
            }
        }

        public void EndPages()
        {
            lock (_gate)
                _pageRequests--;
        }

        public void Close()
        {
            ulong native;
            lock (_gate)
            {
                native = Native;
                Native = 0;
                _closed.Cancel();
            }
            if (native != 0)
                ParserNativePreview.ClosePdfDocument(native);
        }
    }
}
