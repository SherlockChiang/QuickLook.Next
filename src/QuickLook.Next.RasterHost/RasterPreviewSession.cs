using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

[Flags]
internal enum RetainedRasterOperations
{
    None = 0,
    StaticImage = 1,
    Animation = 2,
    Metadata = 4,
}

// One retained input per open. Workers own their reopened handles, so closing a preview
// can stop new leases and cancel refreshes without invalidating a decode in progress.
internal sealed class RasterPreviewSession(
    SafeFileHandle handle,
    long length,
    string logicalName,
    RetainedRasterOperations operations) : IDisposable
{
    private readonly object _gate = new();
    private bool _disposed;
    // The whole image and its sharp region refresh independently, each keeping only the newest.
    private readonly Lane _image = new();
    private readonly Lane _region = new();

    internal sealed class Lane
    {
        public long LastGeneration;
        public Refresh? Active;
    }

    public SafeFileHandle Handle { get; } = handle;
    public long Length { get; } = length;
    public string LogicalName { get; } = logicalName;
    public RetainedRasterOperations Operations { get; } = operations;

    public bool TryAcquire(RetainedRasterOperations operation, out RetainedRasterSourceLease? lease)
    {
        lock (_gate)
        {
            lease = null;
            if (_disposed
                || Handle.IsClosed
                || Handle.IsInvalid
                || (Operations & operation) != operation)
                return false;

            try
            {
                lease = new RetainedRasterSourceLease(
                    WindowsHandleTransfer.ReopenReadOnlyFile(Handle, Length),
                    Length,
                    LogicalName);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public Refresh? TryBeginRefresh(long generation) => TryBegin(_image, generation);

    public Refresh? TryBeginRegion(long generation) => TryBegin(_region, generation);

    private Refresh? TryBegin(Lane lane, long generation)
    {
        Refresh? previous;
        Refresh next;
        lock (_gate)
        {
            if (generation <= lane.LastGeneration
                || !TryAcquire(RetainedRasterOperations.StaticImage, out var lease)
                || lease is null)
                return null;

            previous = lane.Active;
            lane.LastGeneration = generation;
            lane.Active = next = new Refresh(this, lane, lease);
        }
        previous?.Cancel();
        return next;
    }

    public void CancelRefresh(long? generation = null) => Cancel(_image, generation);

    public void CancelRegion(long generation) => Cancel(_region, generation);

    private void Cancel(Lane lane, long? generation)
    {
        Refresh? current;
        lock (_gate)
            current = generation is null || generation == lane.LastGeneration ? lane.Active : null;
        current?.Cancel();
    }

    public void Dispose()
    {
        Refresh? image, region;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            (image, region) = (_image.Active, _region.Active);
            _image.Active = _region.Active = null;
            Handle.Dispose();
        }
        image?.Cancel();
        region?.Cancel();
    }

    internal sealed class Refresh : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly RasterPreviewSession _owner;
        private readonly Lane _lane;
        private int _disposed;

        internal Refresh(RasterPreviewSession owner, Lane lane, RetainedRasterSourceLease source)
            => (_owner, _lane, Source) = (owner, lane, source);

        public RetainedRasterSourceLease Source { get; }
        public CancellationToken Token => _cancellation.Token;

        internal void Cancel()
        {
            // A worker can finish between the session snapshot and cancellation.
            try { _cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            lock (_owner._gate)
            {
                if (ReferenceEquals(_lane.Active, this))
                    _lane.Active = null;
            }
            Source.Dispose();
            _cancellation.Dispose();
        }
    }
}

internal sealed class RetainedRasterSourceLease(
    SafeFileHandle handle,
    long length,
    string logicalName) : IDisposable
{
    private int _disposed;

    public SafeFileHandle Handle { get; } = handle;
    public long Length { get; } = length;
    public string LogicalName { get; } = logicalName;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            Handle.Dispose();
    }
}
