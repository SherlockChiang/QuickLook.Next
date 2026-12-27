using System.Diagnostics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewSurfaceReceiver(
    PreviewCoordinator coordinator,
    ImageRefreshController imageRefresh,
    ImageDetailController imageDetail,
    Func<Compositor?> ensureCompositor,
    Func<PdfPreviewPresenter?> getPdfPresenter,
    Func<RasterPreviewPresenter?> getRasterPresenter,
    Func<ImageWaveformPresenter?> getWaveformPresenter,
    Func<ImageSidecarController?> getSidecars,
    TextBlock StatusText,
    FrameworkElement PreviewContentHost,
    Func<PreviewSessionSnapshot, PreviewFailure, string?, bool> tryShowErrorPreview,
    Action<FrameworkElement, string, AutomationNotificationKind, AutomationNotificationProcessing> announceLifecycle)
{
    private PreviewSession Session => coordinator.Session;

    public void OnSurfaceReceived(PreviewSurface surface)
    {
        using var trace = DiagLog.TraceScope(
            "App",
            $"surface received request={surface.RequestId}; page={surface.PageIndex}; size={surface.Width}x{surface.Height}",
            50);
        if (surface.RegionGeneration != 0)
        {
            imageDetail.OnSurface(surface, handle => CompositionInterop.CloseSharedHandle(handle));
            return;
        }
        Compositor? compositor = null;
        var attachWatch = Stopwatch.StartNew();
        PreviewSurfaceWorkflow.DispatchSurface(
            Session,
            imageRefresh,
            surface,
            ensureCompositor: () =>
            {
                compositor = ensureCompositor();
                return compositor is not null;
            },
            hasPdfPresenter: () => getPdfPresenter() is not null,
            attachPdf: pdfSurface =>
            {
                attachWatch.Restart();
                bool ok = getPdfPresenter()!.AttachSurface(pdfSurface, out string? pdfError);
                attachWatch.Stop();
                if (ok)
                {
                    DiagLog.Write(
                        "App",
                        $"pdf page surface attach/apply {attachWatch.ElapsedMilliseconds}ms; request={pdfSurface.RequestId}; page={pdfSurface.PageIndex}; size={pdfSurface.Width}x{pdfSurface.Height}");
                }
                return (ok, pdfError);
            },
            hasRasterPresenter: () => getRasterPresenter() is not null,
            attachRaster: rasterSurface =>
            {
                attachWatch.Restart();
                bool ok = getRasterPresenter()!.AttachSurface(compositor!, rasterSurface, out string? error);
                attachWatch.Stop();
                return (ok, error);
            },
            onRasterAttached: rasterSurface =>
            {
                DiagLog.Write(
                    "App",
                    $"image surface attach {attachWatch.ElapsedMilliseconds}ms; size={rasterSurface.Width}x{rasterSurface.Height}; format={rasterSurface.Format}; hdr={rasterSurface.IsHdr}; generation={rasterSurface.ImageGeneration}");
                var layoutWatch = Stopwatch.StartNew();
                _ = imageDetail.OnImageReplacedAsync();
                getRasterPresenter()!.UpdateLayout();
                if (rasterSurface.ImageGeneration == 0)
                {
                    getWaveformPresenter()?.Show(
                        PreviewSurfaceWorkflow.IsGifPath(Session.CurrentPath) ? null : rasterSurface.Waveform);
                }
                layoutWatch.Stop();
                DiagLog.Write(
                    "App",
                    $"image presenter apply {layoutWatch.ElapsedMilliseconds}ms; size={rasterSurface.Width}x{rasterSurface.Height}");
                _ = imageRefresh.ScheduleDisplayAsync();
            },
            showSurfaceFailure: (requestId, error) => ShowSurfaceFailure(requestId, error ?? UiStrings.SurfaceFailed),
            onPdfAttachFailed: pdfError =>
            {
                DiagLog.Write("App", "pdf page surface attach failed: " + pdfError);
                StatusText.Text = UiStrings.PdfPageFailed;
            },
            closeSharedHandle: handle => CompositionInterop.CloseSharedHandle(handle),
            log: message => DiagLog.Write("App", message));
    }

    public void OnImageWaveformReceived(PreviewImageWaveform message)
    {
        if (Session.IsCurrentRequest(message.RequestId) && !PreviewSurfaceWorkflow.IsGifPath(Session.CurrentPath))
            getWaveformPresenter()?.Show(message.Waveform);
    }

    public void OnImageThumbnailReceived(PreviewImageThumbnail message)
    {
        if (!Session.IsCurrentRequest(message.RequestId)
            || Session.CurrentPath is not { } path
            || !message.HasValidPixels())
            return;

        ImageSource? source = PreviewHeroPresenter.CreateBitmapSource(
            new NativeRasterImage(message.Bgra, message.Width, message.Height));
        if (source is not null)
            getSidecars()?.SetPreviewThumbnail(path, source);
    }

    public void OnHostReplaced(string requestId)
    {
        if (Session.IsCurrentRequest(requestId))
            getPdfPresenter()?.OnHostReplaced(requestId);
    }

    public void OnPdfPageErrorReceived(PreviewPageError error)
    {
        if (!Session.IsCurrentRequest(error.RequestId)
            || getPdfPresenter()?.HandlePageError(error) != true)
            return;

        StatusText.Text = error.TimedOut
            ? UiStrings.Format(UiStrings.PdfPageTimedOutStatusFormat, error.PageIndex + 1)
            : UiStrings.Format(UiStrings.PdfPageFailedStatusFormat, error.PageIndex + 1);
        announceLifecycle(
            PreviewContentHost,
            StatusText.Text,
            AutomationNotificationKind.ActionAborted,
            AutomationNotificationProcessing.ImportantMostRecent);
    }

    public void ShowSurfaceFailure(string requestId, string message)
    {
        string? path = Session.ActivePath;
        if (!Session.IsCurrentRequest(requestId)
            || string.IsNullOrWhiteSpace(path)
            || !Session.TryGetActiveSnapshot(path, out PreviewSessionSnapshot session))
            return;

        DiagLog.Write("App", "surface preview failed: " + message);
        _ = coordinator.CloseCurrentAsync(requestId);
        tryShowErrorPreview(
            session,
            new PreviewFailure(PreviewFailureKind.Surface, false),
            "surface-attach");
    }
}
