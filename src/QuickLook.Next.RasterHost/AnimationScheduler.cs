using System.Collections.Concurrent;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

internal sealed class AnimationScheduler(
    Func<ControlMessage, Task> send,
    Func<string?> getActiveRequestId,
    Action<Task> trackWorker)
{
    // Keep registration, cancellation and ownership of the published section together.
    // A child remains registered after the worker exits until the App closes its packet.
    private sealed class Request(string parentId)
    {
        public string ParentId { get; } = parentId;
        public CancellationTokenSource Cancellation { get; } = new();
        public SemaphoreSlim Handoff { get; } = new(1, 1);
        public NativeAnimationPacket? Packet { get; set; }
    }

    private readonly ConcurrentDictionary<string, Request> _requests = new();
    private readonly ConcurrentDictionary<string, PreparedGifDecodeState> _prepared = new();
    private volatile bool _stopping;

    public void PrepareHandle(RasterOpen open, RetainedRasterSourceLease source)
    {
        try
        {
            var state = PreparedGifDecodeState.StartHandle(
                source.Handle,
                source.Length,
                source.LogicalName,
                open.TargetWidth,
                open.TargetHeight);
            RetainPrepared(open.RequestId, state);
        }
        catch (Exception ex) when (ex is IOException
            or ObjectDisposedException
            or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            DiagLog.Write(
                "RasterHost",
                $"could not start concurrent GIF HANDLE decode request={open.RequestId}: {ex.Message}");
        }
    }

    public void PreparePath(RasterOpen open)
    {
        var state = PreparedGifDecodeState.StartPath(
            open.Path,
            open.TargetWidth,
            open.TargetHeight);
        RetainPrepared(open.RequestId, state);
    }

    private void RetainPrepared(string requestId, PreparedGifDecodeState state)
    {
        // Open workers run in parallel with close and pipe shutdown. Recheck after
        // registration so a late preparation cannot miss the cancellation sweep.
        if (!_prepared.TryAdd(requestId, state))
            trackWorker(state.CancelAndDisposeAsync());
        else if ((_stopping || requestId != getActiveRequestId())
            && _prepared.TryRemove(new KeyValuePair<string, PreparedGifDecodeState>(requestId, state)))
            trackWorker(state.CancelAndDisposeAsync());
    }

    public async Task<PreparedGifDecodeState?> TakePreparedAsync(PreviewAnimationFramesOpen animation)
    {
        if (!_prepared.TryRemove(animation.PreviewRequestId, out var candidate))
            return null;
        if (candidate.MatchesTarget(animation.TargetWidth, animation.TargetHeight))
            return candidate;

        await candidate.CancelAndDisposeAsync();
        DiagLog.Write(
            "RasterHost",
            $"discarded prepared GIF packet for target mismatch: parent={animation.PreviewRequestId}; " +
            $"prepared={candidate.TargetWidth}x{candidate.TargetHeight}; " +
            $"requested={animation.TargetWidth}x{animation.TargetHeight}");
        return null;
    }

    public void DiscardPrepared(string requestId)
    {
        if (_prepared.TryRemove(requestId, out PreparedGifDecodeState? state))
            trackWorker(state.CancelAndDisposeAsync());
    }

    public void StartPrepared(PreviewAnimationFramesOpen animation, PreparedGifDecodeState prepared)
        => Schedule(animation, prepared.TakeAsync, prepared.CancelAndDisposeAsync, prepared);

    public void StartDecode(PreviewAnimationFramesOpen animation, string? path, RetainedRasterSourceLease? source)
    {
        Schedule(animation, token => source is null
            ? NativeAnimationPacketDecoder.TryDecodeAsync(path!, animation.TargetWidth, animation.TargetHeight, token)
            : NativeAnimationPacketDecoder.TryDecodeHandleAsync(
                source.Handle, source.Length, source.LogicalName, animation.TargetWidth, animation.TargetHeight, token),
            () =>
            {
                source?.Dispose();
                return Task.CompletedTask;
            });
    }

    internal void Schedule(
        PreviewAnimationFramesOpen animation,
        Func<CancellationToken, Task<NativeAnimationPacket?>> decode,
        Func<Task> releaseInput,
        PreparedGifDecodeState? prepared = null)
    {
        var request = new Request(animation.PreviewRequestId);
        if (!_requests.TryAdd(animation.RequestId, request))
        {
            request.Cancellation.Dispose();
            request.Handoff.Dispose();
            trackWorker(releaseInput());
            trackWorker(send(new PreviewError(animation.RequestId, "Duplicate animation request ID.")));
            return;
        }

        trackWorker(Task.Run(async () =>
        {
            NativeAnimationPacket? packet = null;
            bool published = false;
            CancellationToken token = request.Cancellation.Token;

            // Close must also fence failed completions if the App reuses a child ID.
            async Task SendFailureAsync(PreviewError error)
            {
                await request.Handoff.WaitAsync();
                try
                {
                    if (!token.IsCancellationRequested && request.ParentId == getActiveRequestId())
                        await send(error);
                }
                finally
                {
                    request.Handoff.Release();
                }
            }

            try
            {
                // Once decoded, the packet owns its section independently of the file.
                try
                {
                    packet = await decode(token);
                }
                finally
                {
                    await releaseInput();
                }
                token.ThrowIfCancellationRequested();
                if (packet is null)
                {
                    await SendFailureAsync(new PreviewError(animation.RequestId, prepared is null
                        ? "Animation frame decode failed."
                        : "Prepared GIF frame decode failed."));
                    return;
                }
                if (prepared is not null)
                {
                    DiagLog.Write(
                        "RasterHost",
                        $"reused concurrently prepared GIF packet: request={animation.RequestId}; " +
                        $"frames={packet.FrameCount}; size={packet.Width}x{packet.Height}; bytes={packet.PacketLength}; " +
                        $"decode={prepared.ElapsedMilliseconds}ms");
                }

                await request.Handoff.WaitAsync(token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (request.ParentId != getActiveRequestId())
                        return;

                    await send(new PreviewAnimationFramesReady(
                        animation.RequestId,
                        request.ParentId,
                        packet.Section.Handle.DangerousGetHandle().ToInt64(),
                        packet.FrameCount,
                        packet.Width,
                        packet.Height,
                        packet.PacketLength,
                        packet.IsTruncated));
                    request.Packet = packet;
                    packet = null;
                    published = true;
                }
                finally
                {
                    request.Handoff.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                string phase = prepared is null ? "animation-decode" : "animation-handoff";
                DiagLog.Write("RasterHost", $"{phase} failed request={animation.RequestId}: {ex}");
                try { await SendFailureAsync(PreviewError.InternalFailure(animation.RequestId, phase)); } catch { }
            }
            finally
            {
                packet?.Dispose();
                if (!published)
                    Remove(animation.RequestId, request);
                request.Cancellation.Dispose();
            }
        }));
    }

    public Task CloseAsync(string requestId)
        => _requests.TryGetValue(requestId, out var request)
            ? CloseAsync(requestId, request)
            : Task.CompletedTask;

    private async Task CloseAsync(string requestId, Request request)
    {
        try { request.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        await request.Handoff.WaitAsync();
        try
        {
            request.Packet?.Dispose();
            request.Packet = null;
            Remove(requestId, request);
        }
        finally
        {
            request.Handoff.Release();
        }
    }

    private void Remove(string requestId, Request request)
        => _requests.TryRemove(new KeyValuePair<string, Request>(requestId, request));

    public void CloseParent(string parentId)
    {
        foreach (var pair in _requests)
            if (pair.Value.ParentId == parentId)
                trackWorker(CloseAsync(pair.Key, pair.Value));
        DiscardPrepared(parentId);
    }

    public void CancelAll()
    {
        _stopping = true;
        foreach (var pair in _requests)
            trackWorker(CloseAsync(pair.Key, pair.Value));
        foreach (string requestId in _prepared.Keys)
            DiscardPrepared(requestId);
    }
}
