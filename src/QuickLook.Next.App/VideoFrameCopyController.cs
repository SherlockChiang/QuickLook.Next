using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Capture the time at invocation, even if playback continues while Windows extracts the frame.</summary>
internal sealed class VideoFrameCopyController(PreviewSession session, Func<nint> window, Action<string> showStatus)
{
    private bool _busy;

    public async Task CopyAsync(VideoFrameReader reader, TimeSpan position, MediaFacts facts)
    {
        if (_busy || !session.TryBeginFileAction(out var snapshot))
            return;
        _busy = true;
        bool copied = false;
        try
        {
            // Keep the original pixels through 4K. Bound the transient BGRA and clipboard allocations.
            var size = VideoFramePolicy.Fit(facts.Width, facts.Height, 4096, 4096);
            if (size.Width == 0)
                return;

            using var request = CancellationTokenSource.CreateLinkedTokenSource(snapshot.Token);
            request.CancelAfter(TimeSpan.FromSeconds(10));
            nint owner = window();
            var pixels = await reader.ReadAsync(position, size.Width, size.Height, request.Token);
            var blocks = await Task.Run(
                () => ImageClipboard.Prepare(pixels.Bgra, pixels.Width, pixels.Height, 0), request.Token);
            // SetAsync also takes ownership on cancellation.
            await ImageClipboard.SetAsync(owner, blocks, request.Token);
            copied = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"copy video frame failed: {ex.HResult:X8}");
        }
        finally
        {
            _busy = false;
            if (session.IsCurrentContent(snapshot))
                showStatus(UiStrings.Get(copied ? "VideoFrameCopied" : "CopyVideoFrameFailed"));
        }
    }
}
