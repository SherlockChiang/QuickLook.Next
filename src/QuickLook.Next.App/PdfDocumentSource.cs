using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>A PDF that a parser host keeps open.</summary>
/// <param name="Generation">The host process that has it.</param>
internal sealed record PdfDocumentSession(string RequestId, int Generation, PdfDocumentInfo Info);

internal interface IPdfDocumentHost
{
    /// <summary>Null when the document cannot be read.</summary>
    Task<PdfDocumentSession?> OpenAsync(
        SafeFileHandle source, long length, string logicalPath, CancellationToken cancellationToken);

    /// <summary>At least the first page, or none when the document was closed before. Null when it cannot be read.</summary>
    Task<PdfPageText[]?> ReadPagesAsync(
        PdfDocumentSession document, int firstPage, int pageCount, CancellationToken cancellationToken);

    /// <summary>The host closes a document when it needs the room for a search.</summary>
    bool IsOpen(PdfDocumentSession document);

    /// <summary>Whether the process that has or had the document still runs.</summary>
    bool IsRunning(PdfDocumentSession document);

    void Close(PdfDocumentSession document);
}

/// <summary>
/// The table of contents and the text places of the shown PDF. Nothing is read before someone asks,
/// and only the exact file that is shown. Used on the window's thread only.
/// </summary>
internal sealed class PdfDocumentSource(IPdfDocumentHost host)
{
    /// <summary>Other requests may end the process that has the document. This many get it.</summary>
    private const int MaxOpens = 3;
    /// <summary>Kept pages. A selection may be much larger.</summary>
    public const int MaxKeptPages = 128;

    private readonly Dictionary<int, (PdfPageLines Lines, long Used)> _pages = [];
    private readonly Dictionary<int, Task> _reading = [];
    private SafeFileHandle? _source;
    private long _length;
    private string _path = "";
    private int _pageCount;
    private CancellationTokenSource? _lifetime;
    private Task<PdfDocumentSession?>? _opening;
    private PdfDocumentSession? _session;
    private int _opens;
    private long _uses;

    /// <summary>The document was read. Pages may follow.</summary>
    public event Action<PdfDocumentInfo>? Opened;

    /// <summary>Whether there is a document that has not failed.</summary>
    public bool IsAvailable => _source is not null;

    public PdfDocumentInfo? Info => _session?.Info;

    /// <summary>Takes over the handle of the shown file.</summary>
    /// <param name="pageCount">Pages that are shown. A document with another number cannot tell what is on them.</param>
    public void SetSource(SafeFileHandle source, long length, string logicalPath, int pageCount)
    {
        Clear();
        (_source, _length, _path, _pageCount) = (source, length, logicalPath, pageCount);
        _lifetime = new CancellationTokenSource();
    }

    public void Clear()
    {
        GiveUp();
        _pages.Clear();
        (_opens, _uses) = (0, 0);
    }

    /// <summary>The number of pages and the table of contents, or null when the document cannot be read.</summary>
    public async Task<PdfDocumentInfo?> OpenAsync() => (await GetSessionAsync())?.Info;

    /// <summary>The text of a page that was read before.</summary>
    public PdfPageLines? Page(int index)
    {
        if (!_pages.TryGetValue(index, out var page))
            return null;
        _pages[index] = (page.Lines, ++_uses);
        return page.Lines;
    }

    /// <summary>Reads a page, and those after it up to the last one that is wanted as well.</summary>
    public async Task<PdfPageLines?> ReadAsync(int index, int last)
    {
        CancellationTokenSource? lifetime = _lifetime;
        while (ReferenceEquals(lifetime, _lifetime) && Page(index) is null && IsAvailable
            && index >= 0 && (Info is not { } info || index < info.PageCount))
        {
            if (!_reading.TryGetValue(index, out Task? reading) || reading.IsCompleted)
            {
                int count = 1;
                while (count < PdfDocumentJson.MaxPagesPerRequest && index + count <= last
                    && !_pages.ContainsKey(index + count) && !_reading.ContainsKey(index + count))
                {
                    count++;
                }
                reading = ReadCoreAsync(index, count);
                if (!reading.IsCompleted)
                    Track(reading, index, count);
            }
            await reading;
        }
        return ReferenceEquals(lifetime, _lifetime) ? Page(index) : null;
    }

    private async void Track(Task reading, int first, int count)
    {
        for (int page = first; page < first + count; page++)
            _reading[page] = reading;
        await reading;
        for (int page = first; page < first + count; page++)
        {
            if (_reading.TryGetValue(page, out Task? current) && ReferenceEquals(current, reading))
                _reading.Remove(page);
        }
    }

    private async Task ReadCoreAsync(int first, int count)
    {
        CancellationTokenSource? lifetime = _lifetime;
        if (await GetSessionAsync() is not { } session || lifetime is null || !ReferenceEquals(lifetime, _lifetime)
            || first >= session.Info.PageCount)
        {
            return;
        }
        count = Math.Min(count, session.Info.PageCount - first);
        PdfPageText[]? pages = null;
        try
        {
            pages = await host.ReadPagesAsync(session, first, count, lifetime.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !lifetime.IsCancellationRequested)
        {
            DiagLog.Write("App", "PDF pages failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        catch (OperationCanceledException)
        {
        }
        if (!ReferenceEquals(lifetime, _lifetime))
            return;
        if (pages is { Length: 0 } && !host.IsOpen(session))
            return;
        // The first page is always there. A host that failed while it read this file does not get it again.
        if (pages is not { Length: > 0 })
        {
            GiveUp();
            return;
        }
        foreach (PdfPageText page in pages)
            _pages[page.PageIndex] = (new PdfPageLines(page), ++_uses);
        while (_pages.Count > MaxKeptPages)
            _pages.Remove(_pages.MinBy(page => page.Value.Used).Key);
    }

    private async Task<PdfDocumentSession?> GetSessionAsync()
    {
        if (_session is { } open && host.IsOpen(open))
            return open;
        if (_source is null)
            return null;
        Task<PdfDocumentSession?> opening = _opening ??= OpenCoreAsync(_source, _lifetime!);
        try
        {
            return await opening;
        }
        finally
        {
            if (ReferenceEquals(_opening, opening))
                _opening = null;
        }
    }

    private async Task<PdfDocumentSession?> OpenCoreAsync(SafeFileHandle source, CancellationTokenSource lifetime)
    {
        PdfDocumentSession? session = null;
        try
        {
            if (_session is not { } last || !host.IsRunning(last))
                _opens++;
            if (_opens <= MaxOpens)
            {
                using SafeFileHandle lease = WindowsHandleTransfer.ReopenReadOnlyFile(source, _length);
                session = await host.OpenAsync(lease, _length, _path, lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "PDF document failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        if (!ReferenceEquals(lifetime, _lifetime))
        {
            if (session is not null)
                host.Close(session);
            return null;
        }
        if (session is not null && session.Info.PageCount != _pageCount)
        {
            DiagLog.Write("App", $"PDF document has {session.Info.PageCount} pages of {_pageCount}");
            host.Close(session);
            session = null;
        }
        if (session is null)
        {
            GiveUp();
            return null;
        }
        bool isFirst = _session is null;
        _session = session;
        if (isFirst)
            Opened?.Invoke(session.Info);
        return session;
    }

    // Pages that were read stay useful.
    private void GiveUp()
    {
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _source?.Dispose();
        _source = null;
        _opening = null;
        _reading.Clear();
        if (_session is { } session && host.IsOpen(session))
            host.Close(session);
        _session = null;
    }
}
