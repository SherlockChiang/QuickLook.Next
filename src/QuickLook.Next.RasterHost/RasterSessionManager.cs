using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

internal sealed record RasterOpen(
    string RequestId,
    string Path,
    FileProbe Probe,
    uint TargetWidth,
    uint TargetHeight,
    bool PrepareAnimation,
    bool HdrDisplayEnabled = false,
    bool RetainOnly = false);

// The control loop serializes Begin and Close with surface publication. Workers may
// attach a retained input or finish concurrently. Compare the actual open, not just
// its wire ID, so an older worker cannot modify a replacement with the same ID.
internal sealed class RasterSessionManager
{
    private readonly object _gate = new();
    private RasterOpen? _current;
    private bool _ready;
    private RasterPreviewSession? _source;
    private CancellationTokenSource? _opening;

    public string? ActiveRequestId
    {
        get { lock (_gate) return _current?.RequestId; }
    }

    public RasterOpen? ActiveOpen
    {
        get { lock (_gate) return _ready ? _current : null; }
    }

    public bool IsCurrent(RasterOpen open)
    {
        lock (_gate)
            return ReferenceEquals(_current, open);
    }

    public RasterPreviewSession? SourceFor(string requestId)
    {
        lock (_gate)
            return _current?.RequestId == requestId ? _source : null;
    }

    public CancellationToken Begin(RasterOpen open, bool needsAdoption)
    {
        CancellationTokenSource? previous;
        RasterPreviewSession? source;
        var opening = new CancellationTokenSource();
        CancellationToken token = opening.Token;
        lock (_gate)
        {
            previous = _opening;
            source = _source;
            _current = open;
            _opening = opening;
            _ready = !needsAdoption;
            _source = null;
        }
        Stop(previous, source);
        return token;
    }

    // Takes ownership only on success. A PDF has no retained raster source.
    public bool TryActivate(RasterOpen open, RasterPreviewSession? source = null)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, open) || _ready)
                return false;
            _source = source;
            _ready = true;
            return true;
        }
    }

    public void ReleaseSource(RasterOpen open)
    {
        RasterPreviewSession? source;
        lock (_gate)
        {
            if (!ReferenceEquals(_current, open))
                return;
            source = _source;
            _source = null;
            _ready = false;
        }
        source?.Dispose();
    }

    public void FinishOpen(RasterOpen open)
    {
        CancellationTokenSource? completed;
        lock (_gate)
        {
            if (!ReferenceEquals(_current, open))
                return;
            completed = _opening;
            _opening = null;
        }
        completed?.Dispose();
    }

    public bool Close(string requestId)
    {
        CancellationTokenSource? opening;
        RasterPreviewSession? source;
        lock (_gate)
        {
            if (_current?.RequestId != requestId)
                return false;
            opening = _opening;
            source = _source;
            _current = null;
            _opening = null;
            _source = null;
            _ready = false;
        }
        Stop(opening, source);
        return true;
    }

    private static void Stop(CancellationTokenSource? opening, RasterPreviewSession? source)
    {
        try { opening?.Cancel(); }
        catch (AggregateException ex)
        {
            DiagLog.Write("RasterHost", "open cancellation callback failed: " + ex);
        }
        finally
        {
            opening?.Dispose();
            source?.Dispose();
        }
    }
}
