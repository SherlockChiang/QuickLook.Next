using System.IO;
using Microsoft.UI.Dispatching;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class ImageSidecarScheduler(
    DispatcherQueue dispatcherQueue,
    PreviewSession session,
    Func<bool> isCloudOrigin,
    RasterHostSupervisor supervisor,
    ImageSidecarController sidecars,
    ExifPreviewPresenter exif)
{
    public const int LoadDelayMs = 180;

    public void Schedule(PreviewReady ready)
    {
        string? path = session.CurrentPath;
        if (string.IsNullOrWhiteSpace(path))
            return;
        if (isCloudOrigin())
        {
            DiagLog.Write("App", $"image sidecars skipped for cloud-origin preview: {path}");
            Clear();
            exif.ShowUnavailable();
            return;
        }

        int generation = session.Generation;
        CancellationToken token = session.Token;
        _ = LoadImageMetadataAsync(ready.RequestId, path, generation, token);
        dispatcherQueue.TryEnqueue(() =>
        {
            if (!session.IsCurrent(generation, token) || !session.IsCurrentPath(path))
                return;
            _ = StartSidecarLoadsAfterDelayAsync(path, generation, token);
        });
    }

    private readonly PreviewCleanup _cleanup = new(sidecars.Clear, exif.Reset);

    public void Clear() => _cleanup.Run();

    private void StartFilmstripLoad(string imagePath, int generation, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !ShellNavigationController.IsImagePath(imagePath))
        {
            Clear();
            return;
        }

        _ = sidecars.LoadFilmstripAsync(imagePath, generation, token);
    }

    private async Task StartSidecarLoadsAfterDelayAsync(string path, int generation, CancellationToken token)
    {
        try
        {
            await Task.Delay(LoadDelayMs, token);
            if (!session.IsCurrent(generation, token) || !session.IsCurrentPath(path))
                return;
            bool stillRequiresHydration = await Task.Run(() => CloudFileStatus.MayRequireHydration(path), token);
            if (stillRequiresHydration)
            {
                DiagLog.Write("App", $"image sidecars skipped while cloud hydration remains pending: {path}");
                return;
            }

            dispatcherQueue.TryEnqueue(() =>
            {
                if (!session.IsCurrent(generation, token) || !session.IsCurrentPath(path))
                    return;
                StartFilmstripLoad(path, generation, token);
            });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task LoadImageMetadataAsync(
        string previewRequestId,
        string path,
        int generation,
        CancellationToken token)
    {
        try
        {
            using var trace = DiagLog.TraceScope(
                "App",
                $"HANDLE image metadata load gen={generation}; request={previewRequestId}; path={path}",
                250);
            ImageMetadata? metadata = null;
            try
            {
                metadata = await supervisor.GetImageMetadataAsync(
                    previewRequestId,
                    token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DiagLog.Write("App", "HANDLE image metadata load failed: " + ex.Message);
            }
            if (!session.IsCurrent(generation, token)
                || !session.IsCurrentPath(path))
                return;
            dispatcherQueue.TryEnqueue(() =>
            {
                if (!session.IsCurrent(generation, token) || !session.IsCurrentPath(path))
                    return;
                if (metadata is null)
                    exif.ShowUnavailable();
                else
                    exif.Render(metadata);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "HANDLE image metadata load failed: " + ex.Message);
        }
    }
}
