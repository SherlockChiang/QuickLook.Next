using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// The coordinator decides whether a cloud path is eligible for ShellBroker.
// Both asynchronous results still belong to the failed raster request.
internal sealed class CloudThumbnailWorkflow(
    PreviewSession state,
    Func<PreviewSessionSnapshot, string, Task<NativeRasterImage?>> fetch,
    Func<PreviewReady, NativeRasterImage, bool> attach,
    Action<PreviewReady, ImageWaveform?> reveal,
    Func<NativeRasterImage, CancellationToken, Task<ImageWaveform>>? buildWaveform = null)
{
    private static Task<ImageWaveform> BuildWaveformAsync(NativeRasterImage image, CancellationToken token)
        => Task.Run(() => ImageWaveformBuilder.Create(image.Bgra, image.Width, image.Height), token);

    public async Task<bool> TryShowAsync(PreviewSessionSnapshot session, string requestId)
    {
        bool IsCurrent() => state.IsCurrentContent(session) && state.IsCurrentRequest(requestId);
        if (!IsCurrent()) return false;
        try
        {
            NativeRasterImage? image = await fetch(session, requestId);
            if (!IsCurrent() || image is null) return false;

            var ready = new PreviewReady(
                requestId, "thumbnail", Path.GetFileName(session.Path), image.Width, image.Height);
            if (!attach(ready, image))
                throw new InvalidDataException("ShellBroker returned an invalid raster packet.");
            if (!IsCurrent()) return false;

            ImageWaveform? waveform = PreviewSurfaceWorkflow.IsGifPath(session.Path)
                ? null
                : await (buildWaveform ?? BuildWaveformAsync)(image, session.Token);
            if (!IsCurrent()) return false;
            reveal(ready, waveform);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagLog.Write("App", "ShellBroker fallback failed: " + ex);
            return false;
        }
    }
}
