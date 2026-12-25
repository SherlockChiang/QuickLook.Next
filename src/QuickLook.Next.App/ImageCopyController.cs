using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// Copies the shown picture, turned the way the user sees it. Still images are decoded again at
/// full size by RasterHost; an animation copies the frame on screen.
/// </summary>
internal sealed class ImageCopyController(
    PreviewSession session,
    CancellationToken lifetime,
    PreviewImageInput input,
    AnimatedImagePreviewPresenter animated,
    Func<RasterHostSupervisor> getHost,
    Func<nint> getWindow,
    Action<string> showStatus)
{
    private bool _busy;

    public async Task CopyAsync()
    {
        if (_busy || input.Active is not ImageViewPresenter active)
            return;
        // An animation has all its frames here; its host request ended when playback began.
        string? requestId = session.CurrentRequestId;
        bool animation = ReferenceEquals(active, animated);
        if (requestId is null && !animation)
            return;
        (int generation, CancellationToken token) = (session.Generation, session.Token);
        _busy = true;
        int turns = active.QuarterTurns;
        bool copied = false;
        try
        {
            // The preview may close meanwhile; the copy the user asked for still completes.
            IReadOnlyList<ImageClipboard.Block>? blocks = animation
                ? animated.TryCopyFrame(out byte[] frame, out int width, out int height)
                    ? await Task.Run(() => ImageClipboard.Prepare(frame, width, height, turns), lifetime)
                    : null
                : await getHost().ReadImagePixelsAsync(
                    requestId!,
                    (pixels, w, h) => ImageClipboard.Prepare(pixels, w, h, turns),
                    lifetime);
            if (blocks is not null)
            {
                await ImageClipboard.SetAsync(getWindow(), blocks, lifetime);
                copied = true;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "copy image failed: " + ex.Message);
        }
        finally
        {
            _busy = false;
        }
        if (session.IsCurrent(generation, token))
            showStatus(UiStrings.Get(copied ? "ImageCopied" : "CopyImageFailed"));
    }
}
