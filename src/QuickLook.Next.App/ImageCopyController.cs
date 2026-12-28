using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// Copies the shown picture or a part of it, turned the way the user sees it. Still images are decoded
/// again at full size by RasterHost; an animation copies the frame on screen.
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

    public async Task<bool> CopyAsync(ImageRegion? region)
    {
        if (_busy || input.Active is not ImageViewPresenter active)
            return false;
        // An animation has all its frames here; its host request ended when playback began.
        string? requestId = session.CurrentRequestId;
        bool animation = ReferenceEquals(active, animated);
        if (requestId is null && !animation)
            return false;
        (int generation, CancellationToken token) = (session.Generation, session.Token);
        _busy = true;
        int turns = active.QuarterTurns;
        bool copied = false;
        (int Width, int Height) size = default;
        try
        {
            // The preview may close meanwhile; the copy the user asked for still completes.
            IReadOnlyList<ImageClipboard.Block>? blocks = animation
                ? animated.TryCopyFrame(out byte[] frame, out int width, out int height)
                    ? await Task.Run(() =>
                    {
                        if (region is not null)
                            (frame, width, height) = region.CutFrom(frame, width, height);
                        return Prepare(frame, width, height);
                    }, lifetime)
                    : null
                : await getHost().ReadImagePixelsAsync(requestId!, region, Prepare, lifetime);
            if (blocks is not null)
            {
                await ImageClipboard.SetAsync(getWindow(), blocks, lifetime);
                copied = true;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return false;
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
            showStatus(copied && region is not null
                ? UiStrings.Format(UiStrings.Get("ImageRegionCopiedFormat"), size.Width, size.Height)
                : UiStrings.Get(copied ? "ImageCopied" : "CopyImageFailed"));
        return copied;

        IReadOnlyList<ImageClipboard.Block> Prepare(ReadOnlySpan<byte> pixels, int width, int height)
        {
            size = (turns & 1) == 0 ? (width, height) : (height, width);
            return ImageClipboard.Prepare(pixels, width, height, turns);
        }
    }
}
