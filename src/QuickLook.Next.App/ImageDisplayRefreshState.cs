using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// UI-thread state. Display events can race initial decode, navigation and surface delivery.
internal sealed class ImageDisplayRefreshState
{
    private string? _requestId;
    private bool _requestedHdr;
    private uint _targetWidth;
    private uint _targetHeight;
    private (bool Hdr, uint TargetWidth, uint TargetHeight) _displayed;
    private long _generation;
    private long _displayedGeneration;

    public void Begin(string requestId, bool hdrEnabled)
    {
        _requestId = requestId;
        _requestedHdr = hdrEnabled;
        _targetWidth = 0;
        _targetHeight = 0;
        _displayed = (hdrEnabled, 0, 0);
        _generation = 0;
        _displayedGeneration = 0;
    }

    public void Clear() => _requestId = null;

    /// <summary>The host is a new one, so a refresh that was not displayed yet may be asked for again.</summary>
    public void OnHostReplaced(string requestId)
    {
        if (_requestId == requestId)
            (_requestedHdr, _targetWidth, _targetHeight) = _displayed;
    }

    /// <summary>Re-render after the display's HDR state changed, keeping any zoom decode box.</summary>
    public PreviewImageRefresh? Request(string requestId, bool hdrEnabled)
    {
        if (_requestId != requestId || _requestedHdr == hdrEnabled)
            return null;
        _requestedHdr = hdrEnabled;
        return Next(requestId);
    }

    /// <summary>
    /// Re-render into a larger decode box for a zoomed view. Each request asks for one box at most
    /// once; a failed or smaller box is not retried for the same open.
    /// </summary>
    public PreviewImageRefresh? RequestLargerDecode(string requestId, uint targetWidth, uint targetHeight)
    {
        if (_requestId != requestId
            || targetWidth == 0
            || targetHeight == 0
            || (targetWidth <= _targetWidth && targetHeight <= _targetHeight))
        {
            return null;
        }
        _targetWidth = Math.Max(targetWidth, _targetWidth);
        _targetHeight = Math.Max(targetHeight, _targetHeight);
        return Next(requestId);
    }

    private PreviewImageRefresh Next(string requestId)
        => new(requestId, ++_generation, _requestedHdr)
        {
            TargetWidth = _targetWidth,
            TargetHeight = _targetHeight,
        };

    public bool CanAccept(PreviewSurface surface, bool hdrEnabled)
        => surface.RequestId == _requestId
            && surface.ImageGeneration > 0
            && surface.ImageGeneration == _generation
            && surface.ImageGeneration > _displayedGeneration
            && _requestedHdr == hdrEnabled;

    public PreviewImageRefreshClose? Commit(PreviewSurface surface)
    {
        long previous = _displayedGeneration;
        _displayedGeneration = surface.ImageGeneration;
        _displayed = (_requestedHdr, _targetWidth, _targetHeight);
        return previous > 0
            ? new PreviewImageRefreshClose(surface.RequestId, previous)
            : null;
    }
}
