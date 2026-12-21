using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

internal sealed class PreparedGifDecodeState
{
    private readonly CancellationTokenSource _cancellation;
    private readonly Task<NativeAnimationPacket?> _worker;
    private readonly long _startedTimestamp;
    private int _claimed;

    private PreparedGifDecodeState(
        uint targetWidth,
        uint targetHeight,
        CancellationTokenSource cancellation,
        Task<NativeAnimationPacket?> worker,
        long startedTimestamp)
    {
        TargetWidth = targetWidth;
        TargetHeight = targetHeight;
        _cancellation = cancellation;
        _worker = worker;
        _startedTimestamp = startedTimestamp;
    }

    public uint TargetWidth { get; }
    public uint TargetHeight { get; }
    public long ElapsedMilliseconds
        => Math.Max(0, (long)Stopwatch.GetElapsedTime(_startedTimestamp).TotalMilliseconds);

    public static PreparedGifDecodeState StartHandle(
        SafeFileHandle sourceHandle,
        long sourceLength,
        string logicalName,
        uint targetWidth,
        uint targetHeight)
    {
        SafeFileHandle decodeHandle = WindowsHandleTransfer.ReopenReadOnlyFile(
            sourceHandle,
            sourceLength);
        var cancellation = new CancellationTokenSource();
        long started = Stopwatch.GetTimestamp();
        Task<NativeAnimationPacket?> worker = DecodeHandleAsync(
            decodeHandle,
            sourceLength,
            logicalName,
            targetWidth,
            targetHeight,
            cancellation.Token);
        return new PreparedGifDecodeState(
            targetWidth,
            targetHeight,
            cancellation,
            worker,
            started);
    }

    public static PreparedGifDecodeState StartPath(
        string path,
        uint targetWidth,
        uint targetHeight)
    {
        var cancellation = new CancellationTokenSource();
        long started = Stopwatch.GetTimestamp();
        Task<NativeAnimationPacket?> worker = DecodePathAsync(
            path,
            targetWidth,
            targetHeight,
            cancellation.Token);
        return new PreparedGifDecodeState(
            targetWidth,
            targetHeight,
            cancellation,
            worker,
            started);
    }

    public bool MatchesTarget(uint targetWidth, uint targetHeight)
        => TargetWidth == targetWidth && TargetHeight == targetHeight;

    public async Task<NativeAnimationPacket?> TakeAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _claimed, 1) != 0)
            return null;

        CancellationTokenRegistration registration = cancellationToken.Register(
            static state =>
            {
                try { ((CancellationTokenSource)state!).Cancel(); }
                catch (ObjectDisposedException) { }
            },
            _cancellation);
        try
        {
            return await _worker;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            registration.Dispose();
            _cancellation.Dispose();
        }
    }

    public async Task CancelAndDisposeAsync()
    {
        if (Interlocked.Exchange(ref _claimed, 1) != 0)
            return;
        try { _cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
        await DisposeWorkerAsync();
    }

    private async Task DisposeWorkerAsync()
    {
        try
        {
            NativeAnimationPacket? packet = await _worker;
            packet?.Dispose();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _cancellation.Dispose();
        }
    }

    private static async Task<NativeAnimationPacket?> DecodeHandleAsync(
        SafeFileHandle handle,
        long sourceLength,
        string logicalName,
        uint targetWidth,
        uint targetHeight,
        CancellationToken cancellationToken)
    {
        using (handle)
        {
            return await NativeAnimationPacketDecoder.TryDecodeHandleAsync(
                handle,
                sourceLength,
                logicalName,
                targetWidth,
                targetHeight,
                cancellationToken);
        }
    }

    private static async Task<NativeAnimationPacket?> DecodePathAsync(
        string path,
        uint targetWidth,
        uint targetHeight,
        CancellationToken cancellationToken)
        => await NativeAnimationPacketDecoder.TryDecodeAsync(
            path,
            targetWidth,
            targetHeight,
            cancellationToken);
}
