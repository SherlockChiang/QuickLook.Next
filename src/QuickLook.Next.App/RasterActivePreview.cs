using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// The preview that a restarted RasterHost still has to serve. For a local file it also owns the file
/// object the preview was opened from, so a new host never has to find the file by its path.
/// </summary>
internal sealed class RasterActivePreview
{
    // Each costs a host and a long wait. A document that needs more is not worth going on with.
    private const int MaxPagesGivenUp = 8;

    private readonly object _gate = new();
    private string? _requestId;
    private string? _path;
    private PreviewOpenHandle? _open;
    private SafeFileHandle? _source;
    private bool _shown;
    private bool _waiting;
    private bool _handedOver;
    private int _pagesGivenUp;

    public (string? RequestId, string? Path) Current
    {
        get { lock (_gate) return (_requestId, _path); }
    }

    public void Begin(string requestId, string path) => Replace(requestId, path, null, null);

    /// <summary>Takes ownership of the source, which is null when the preview cannot be handed over.</summary>
    public void Begin(PreviewOpenHandle open, SafeFileHandle? source)
        => Replace(open.RequestId, open.LogicalPath, open, source);

    /// <summary>Only a preview that reached the screen is handed over; a failed open stays failed.</summary>
    public void MarkShown(string requestId)
    {
        lock (_gate)
            _shown |= _requestId == requestId;
    }

    public void End(string requestId)
    {
        lock (_gate)
        {
            if (_requestId == requestId)
                Replace(null, null, null, null);
        }
    }

    public void Clear() => Replace(null, null, null, null);

    /// <summary>A new host starts, and knows nothing about this preview until <see cref="OnHostReady"/>.</summary>
    public void OnHostStarting()
    {
        lock (_gate)
            _waiting = _requestId is not null;
    }

    /// <summary>False while a request for this preview would reach a host that does not have it yet.</summary>
    public bool IsServed(string requestId)
    {
        lock (_gate)
            return !_waiting || _requestId != requestId;
    }

    /// <summary>
    /// The new host has this preview, or will never have it. True for the first call only: what the
    /// lost host left unanswered should then be asked for again.
    /// </summary>
    public bool OnHostReady(string requestId)
    {
        lock (_gate)
        {
            if (!_waiting || _requestId != requestId)
                return false;
            _waiting = false;
            return true;
        }
    }

    /// <summary>
    /// The host was ended because of one page, which is given up. That says nothing about the others,
    /// so the document may be handed over again, a limited number of times.
    /// </summary>
    public void OnPageGivenUp(string requestId)
    {
        lock (_gate)
        {
            if (_requestId == requestId && ++_pagesGivenUp <= MaxPagesGivenUp)
                _handedOver = false;
        }
    }

    /// <summary>
    /// The message that gives a new host the preview on screen, or null if there is none. Once per
    /// preview, because this file may be what ended the last host, unless a page was given up for it.
    /// An image is only kept there; a document is opened again and answers with
    /// <see cref="PreviewReady"/>.
    /// </summary>
    public PreviewOpenHandle? HandOver(Func<SafeFileHandle, long> duplicateToHost)
    {
        lock (_gate)
        {
            if (!_shown || _handedOver || _open is not { } open || _source is not { } source)
                return null;
            long hostHandle = duplicateToHost(source);
            _handedOver = true;
            return open with
            {
                SourceHandle = hostHandle,
                RetainOnly = open.Probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase),
            };
        }
    }

    private void Replace(string? requestId, string? path, PreviewOpenHandle? open, SafeFileHandle? source)
    {
        lock (_gate)
        {
            _source?.Dispose();
            (_requestId, _path, _open, _source) = (requestId, path, open, source);
            _shown = _waiting = _handedOver = false;
            _pagesGivenUp = 0;
        }
    }
}
