using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// The preview that a restarted RasterHost still has to serve. For an image it also owns the file
/// object the preview was opened from, so a new host never has to find the file by its path.
/// </summary>
internal sealed class RasterActivePreview
{
    private readonly object _gate = new();
    private string? _requestId;
    private string? _path;
    private PreviewOpenHandle? _open;
    private SafeFileHandle? _source;
    private bool _shown;

    public (string? RequestId, string? Path) Current
    {
        get { lock (_gate) return (_requestId, _path); }
    }

    public void Begin(string requestId, string path) => Replace(requestId, path, null, null);

    /// <summary>Takes ownership of the source, which is null when the preview cannot be handed over.</summary>
    public void Begin(PreviewOpenHandle open, SafeFileHandle? source)
        => Replace(open.RequestId, open.LogicalPath, open, source);

    /// <summary>Only an image that reached the screen is handed over; a failed open stays failed.</summary>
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

    /// <summary>
    /// The message that gives a new host the image on screen, or null if there is none. Once per
    /// preview: this image may be what ended the last host.
    /// </summary>
    public PreviewOpenHandle? HandOver(Func<SafeFileHandle, long> duplicateToHost)
    {
        lock (_gate)
        {
            if (!_shown || _open is not { } open || _source is not { } source)
                return null;
            long hostHandle = duplicateToHost(source);
            _source = null;
            source.Dispose();
            return open with { SourceHandle = hostHandle, RetainOnly = true };
        }
    }

    private void Replace(string? requestId, string? path, PreviewOpenHandle? open, SafeFileHandle? source)
    {
        lock (_gate)
        {
            _source?.Dispose();
            (_requestId, _path, _open, _source, _shown) = (requestId, path, open, source, false);
        }
    }
}
