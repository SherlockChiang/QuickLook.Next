using Microsoft.UI.Dispatching;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewImageRenderer(
    PreviewSession session,
    DispatcherQueue dispatcher,
    RasterPreviewPresenter raster,
    AnimatedImagePreviewPresenter animated,
    ImageWaveformPresenter waveform,
    ImageRefreshController refresh,
    ImageSidecarScheduler sidecars,
    ImagePrefetchController prefetch,
    Action updatePlayback)
{
    private readonly PreviewCleanup _cleanup = new(raster.Clear, animated.Clear, waveform.Clear, sidecars.Clear);

    public void Clear() => _cleanup.Run();

    public void UpdateTools()
    {
        updatePlayback();
        raster.UpdateZoomLabel();
    }

    public void ClearRaster() => raster.Clear();

    public PreviewRenderResult Render(PreviewReady ready, (double Width, double Height) maxContent)
        => raster.Render(ready, maxContent);

    public void ScheduleAfterResize(PreviewReady ready)
    {
        // Resizing can synchronously close the preview before this call.
        if (!session.IsCurrentRequest(ready.RequestId)) return;
        int generation = session.Generation;
        var token = session.Token;
        dispatcher.TryEnqueue(() =>
        {
            if (!session.IsCurrent(generation, token) || !session.IsCurrentRequest(ready.RequestId))
                return;
            raster.UpdateLayout();
            _ = refresh.ScheduleDisplayAsync();
        });
        sidecars.Schedule(ready);
        _ = prefetch.ScheduleAsync(ready.RequestId);
    }

    public PreviewRenderResult RenderAnimation(
        PreviewReady ready, string path, NativeAnimationFrames frames, long elapsed,
        (double Width, double Height) maxContent)
        => animated.RenderNativeFrames(
            path, ready, frames, maxContent,
            enableWaveform: !PreviewSurfaceWorkflow.IsGifPath(path),
            initialElapsedMilliseconds: elapsed);

    public void FinishAnimationHandoff()
    {
        raster.Clear();
        waveform.Clear();
        updatePlayback();
    }
}
