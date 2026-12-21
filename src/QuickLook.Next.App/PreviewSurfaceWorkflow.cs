using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal static class PreviewSurfaceWorkflow
{
    public static bool IsGifPath(string? path)
        => string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase);

    public static void DispatchSurface(
        PreviewSession session,
        ImageRefreshController imageRefresh,
        PreviewSurface surface,
        Func<bool> ensureCompositor,
        Func<bool> hasPdfPresenter,
        Func<PreviewSurface, (bool Attached, string? Error)> attachPdf,
        Func<bool> hasRasterPresenter,
        Func<PreviewSurface, (bool Attached, string? Error)> attachRaster,
        Action<PreviewSurface> onRasterAttached,
        Action<string, string?> showSurfaceFailure,
        Action<string?> onPdfAttachFailed,
        Action<nint> closeSharedHandle,
        Action<string>? log = null)
    {
        bool handleConsumed = false;
        bool refreshAccepted = false;
        try
        {
            if (!ensureCompositor())
            {
                log?.Invoke("surface ignored: compositor unavailable");
                showSurfaceFailure(surface.RequestId, null);
                return;
            }

            if (!session.IsCurrentRequest(surface.RequestId))
                return;
            if (surface.ImageGeneration != 0 && !imageRefresh.CanAccept(surface))
                return;

            if (surface.PageIndex >= 0)
            {
                if (!hasPdfPresenter())
                    return;

                handleConsumed = true;
                (bool attached, string? pdfError) = attachPdf(surface);
                if (!attached)
                    onPdfAttachFailed(pdfError);
                return;
            }

            if (!hasRasterPresenter())
            {
                log?.Invoke("surface ignored: raster presenter unavailable");
                return;
            }

            handleConsumed = true;
            (bool rasterAttached, string? error) = attachRaster(surface);
            if (!rasterAttached)
            {
                if (surface.ImageGeneration == 0)
                    showSurfaceFailure(surface.RequestId, error);
                else
                    log?.Invoke("image refresh surface attach failed: " + error);
                return;
            }

            if (surface.ImageGeneration > 0)
            {
                refreshAccepted = true;
                imageRefresh.Commit(surface);
            }

            onRasterAttached(surface);
        }
        catch (Exception ex)
        {
            log?.Invoke($"FATAL ERROR in OnSurfaceReceived: {ex}");
        }
        finally
        {
            if (!handleConsumed)
                closeSharedHandle((nint)surface.SharedHandle);
            if (!refreshAccepted)
                imageRefresh.Release(surface.RequestId, surface.ImageGeneration);
        }
    }
}
