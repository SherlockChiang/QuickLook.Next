using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Copies the shown picture or a part of it, turned the way the user sees it.</summary>
internal sealed class ImageCopyController(
    PreviewSession session,
    CancellationToken lifetime,
    Func<ShownImagePixels?> capture,
    Func<nint> getWindow,
    Action<string> showStatus)
{
    private bool _busy;

    public async Task<bool> CopyAsync(ImageRegion? region)
    {
        if (_busy || capture() is not { } shown)
            return false;
        (int generation, CancellationToken token) = (session.Generation, session.Token);
        _busy = true;
        int turns = shown.QuarterTurns;
        bool copied = false;
        (int Width, int Height) size = default;
        try
        {
            // The preview may close meanwhile; the copy the user asked for still completes.
            var blocks = await shown.ReadAsync(region, (pixels, width, height) =>
            {
                size = (turns & 1) == 0 ? (width, height) : (height, width);
                return ImageClipboard.Prepare(pixels, width, height, turns);
            }, lifetime);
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
    }
}
