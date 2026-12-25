using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.RasterHost;

/// <summary>
/// Measures one audio file at a time and keeps it open between requests, because only the same decoder
/// can go on exactly where it stopped. A newer request, another preview or the deadline stops the
/// current request. Every request gets exactly one reply.
/// </summary>
internal sealed class AudioWaveformScheduler(
    Func<ControlMessage, Task> send,
    Func<SafeFileHandle, long, string, IAudioLevelReader> createReader,
    TimeSpan? timeout = null)
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _slot = new(1, 1);
    private Request? _latest;
    // Only touched while holding the slot.
    private (string WaveformId, IAudioLevelReader Reader)? _open;

    /// <summary>Takes ownership of the source.</summary>
    public Task OpenAsync(PreviewAudioWaveformOpen open, SafeFileHandle source)
        => RunAsync(open.RequestId, open.WaveformId, source, token =>
        {
            CloseReader();
            IAudioLevelReader reader = createReader(source, open.SourceLength, open.LogicalPath);
            _open = (open.WaveformId, reader);
            return reader.Seek(TimeSpan.FromMilliseconds(open.StartMilliseconds), token);
        });

    public Task ContinueAsync(PreviewAudioWaveformContinue next)
        => RunAsync(next.RequestId, next.WaveformId, null, token =>
            _open is { } open && open.WaveformId == next.WaveformId ? open.Reader.ReadNext(token) : null);

    /// <summary>Stops the waveform and releases its file. Null means whichever is open.</summary>
    public async Task CloseAsync(string? waveformId)
    {
        if (Volatile.Read(ref _latest) is { } latest && (waveformId ?? latest.WaveformId) == latest.WaveformId)
            latest.Deadline.Cancel();
        await _slot.WaitAsync();
        try
        {
            if (_open is { } open && (waveformId ?? open.WaveformId) == open.WaveformId)
                await Task.Run(CloseReader);
        }
        finally
        {
            _slot.Release();
        }
    }

    private async Task RunAsync(
        string requestId, string waveformId, SafeFileHandle? source, Func<CancellationToken, AudioLevels?> measure)
    {
        // Not disposed: a newer request may still cancel it. Its timer ends by itself.
        var deadline = new CancellationTokenSource(_timeout);
        Interlocked.Exchange(ref _latest, new Request(waveformId, deadline))?.Deadline.Cancel();
        AudioLevels? levels = null;
        try
        {
            Task<AudioLevels?> worker = MeasureAsync(source, measure, deadline.Token);
            levels = await worker.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("RasterHost", "audio waveform failed: " + ex.Message);
        }
        await send(new PreviewAudioWaveformReady(requestId, levels));
    }

    // A Windows codec may ignore cancellation. The slot and the source stay taken until it really returns.
    private async Task<AudioLevels?> MeasureAsync(
        SafeFileHandle? source, Func<CancellationToken, AudioLevels?> measure, CancellationToken token)
    {
        using (source)
        {
            await _slot.WaitAsync(token);
            try
            {
                return await Task.Run(() => Measure(measure, token), CancellationToken.None);
            }
            finally
            {
                _slot.Release();
            }
        }
    }

    private AudioLevels? Measure(Func<CancellationToken, AudioLevels?> measure, CancellationToken token)
    {
        try
        {
            AudioLevels? levels = measure(token);
            token.ThrowIfCancellationRequested();
            if (levels is { Ended: true })
                CloseReader();
            return levels;
        }
        catch
        {
            // An interrupted decoder is somewhere in between and cannot go on.
            CloseReader();
            throw;
        }
    }

    private void CloseReader()
    {
        _open?.Reader.Dispose();
        _open = null;
    }

    private sealed record Request(string WaveformId, CancellationTokenSource Deadline);
}
