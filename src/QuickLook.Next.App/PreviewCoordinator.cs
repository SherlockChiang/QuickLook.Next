using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// UI dispatcher only. The host request and optional archive file belong to the same preview.
// A local preview can own the file even when it never starts a host request.
internal sealed class PreviewCoordinator
{
    private sealed record HostRequest(string Id, bool IsParser, Func<string, Task> Close);

    private HostRequest? _request;
    private IDisposable? _archiveEntry;

    public PreviewSession Session { get; } = new();
    public bool HasArchiveEntry => _archiveEntry is not null;
    public string? ParserRequestId => _request is { IsParser: true } parser && Session.IsCurrentRequest(parser.Id)
        ? parser.Id
        : null;

    public void AdoptArchiveEntry(IDisposable entry)
    {
        if (_archiveEntry is not null)
            throw new InvalidOperationException("The previous archive entry is still in use.");
        _archiveEntry = entry;
    }

    public void RegisterParser(string id, Func<string, Task> close) => Register(new(id, true, close));

    public void RegisterRaster(string id, Func<string, Task> close) => Register(new(id, false, close));

    private void Register(HostRequest request)
    {
        if (_request is not null)
            throw new InvalidOperationException("The previous preview request is still active.");
        _request = request;
        Session.SetRequestId(request.Id);
    }

    public async Task CloseCurrentAsync(string? expectedId = null)
    {
        // Detach before yielding. A delayed close must never take a newer preview's file.
        HostRequest? request = _request;
        if (expectedId is not null && request?.Id != expectedId)
            return;

        _request = null;
        Session.SetRequestId(null);
        using IDisposable? entry = _archiveEntry;
        _archiveEntry = null;
        if (request is null)
            return;

        try
        {
            using var trace = DiagLog.TraceScope("App", $"close request={request.Id}", 100);
            await request.Close(request.Id).WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (TimeoutException)
        {
            DiagLog.Write("App", $"close timed out; request={request.Id}");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            DiagLog.Write("App", $"close ignored after host disconnect; request={request.Id}; {ex.GetType().Name}: {ex.Message}");
        }
    }
}
