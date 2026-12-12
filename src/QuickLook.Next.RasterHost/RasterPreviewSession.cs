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
    private long _lastGeneration;
    private Refresh? _activeRefresh;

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

    public Refresh? TryBeginRefresh(long generation)
    {
        Refresh? previous;
        Refresh next;
        lock (_gate)
        {
            if (generation <= _lastGeneration
                || !TryAcquire(RetainedRasterOperations.StaticImage, out var lease)
                || lease is null)
                return null;

            previous = _activeRefresh;
            _lastGeneration = generation;
            _activeRefresh = next = new Refresh(this, lease);
        }
        previous?.Cancel();
        return next;
    }

    public void CancelRefresh(long? generation = null)
    {
        Refresh? current;
        lock (_gate)
            current = generation is null || generation == _lastGeneration ? _activeRefresh : null;
        current?.Cancel();
    }

    public void Dispose()
    {
        Refresh? current;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            current = _activeRefresh;
            _activeRefresh = null;
            Handle.Dispose();
        }
        current?.Cancel();
    }

    internal sealed class Refresh(RasterPreviewSession owner, RetainedRasterSourceLease source) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private int _disposed;

        public RetainedRasterSourceLease Source { get; } = source;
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
            lock (owner._gate)
            {
                if (ReferenceEquals(owner._activeRefresh, this))
                    owner._activeRefresh = null;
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
