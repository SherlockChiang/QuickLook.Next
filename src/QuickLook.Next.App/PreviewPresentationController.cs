using System.Diagnostics;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal enum PreviewRenderer { Pdf, Office, Table, Listing, Card, Text, Media, Raster, Status }

internal interface IPreviewPresentationView
{
    void Render(PreviewRenderer renderer, PreviewReady ready);
    void Reveal(bool activate);
    void RenderAnimation(PreviewReady ready, string path, NativeAnimationFrames frames, long elapsed);
}

internal sealed class PreviewPresentationController(
    PreviewCoordinator coordinator, PdfTextController pdfText, PdfDocumentSource? pdfDocument = null)
{
    public void Present(
        IPreviewPresentationView view,
        PreviewSessionSnapshot session,
        PreparedPreviewInput input,
        PreviewReady ready,
        PreviewRouteDecision decision,
        Func<string, CancellationToken, Task<NativeAnimationFrames?>> extract)
    {
        if (!IsCurrent()) return;
        view.Render(Prepare(input, ready, decision.Route), ready);
        if (!IsCurrent()) return;
        view.Reveal(decision.Route != PreviewRoute.CloudMetadata && ShouldActivateWindow(ready));
        if (decision.PrepareAnimation && IsCurrent())
            _ = TryUpgradeAsync(session, ready, extract, view.RenderAnimation);

        // Rendering and revealing can synchronously trigger window events.
        bool IsCurrent() => coordinator.Session.IsCurrentContent(session)
            && (decision.Route is not (PreviewRoute.ParserHost or PreviewRoute.RasterHost)
                || coordinator.Session.IsCurrentRequest(ready.RequestId));
    }

    public void PresentCloudMetadata(IPreviewPresentationView view, PreviewSessionSnapshot session, PreviewReady ready)
    {
        var state = coordinator.Session;
        if (!state.IsCurrent(session) || state.PendingPath != session.Path) return;
        state.CommitPath(session.Path);
        view.Render(PreviewRenderer.Text, ready);
        if (state.IsCurrentContent(session))
            view.Reveal(activate: false);
    }

    public PreviewRenderer Prepare(PreparedPreviewInput input, PreviewReady ready, PreviewRoute route)
    {
        bool raster = route == PreviewRoute.RasterHost;
        if (raster && ready.Kind == "pdf")
        {
            input.TransferPdfTextSource(pdfText);
            if (pdfDocument is not null)
                input.TransferPdfDocumentSource(pdfDocument, ready.PageCount);
        }

        return ready switch
        {
            { Kind: "pdf" } when raster => PreviewRenderer.Pdf,
            { OfficeLayout: not null } => PreviewRenderer.Office,
            { Table: not null } => PreviewRenderer.Table,
            { Listing: not null } => PreviewRenderer.Listing,
            { Card: not null } => PreviewRenderer.Card,
            { Markdown: not null } or { TextContent: not null } when route != PreviewRoute.Media => PreviewRenderer.Text,
            { MediaPath: not null } => PreviewRenderer.Media,
            _ when raster => PreviewRenderer.Raster,
            _ => PreviewRenderer.Status,
        };
    }

    public bool ShouldActivateWindow(PreviewReady ready)
    {
        bool contentNeedsFocus = ready.TextContent is not null
            || ready.Listing is not null
            || ready.Card is not null
            || ready.Table is not null
            || ready.Markdown is not null
            || ready.OfficeLayout is not null;
        bool activate = coordinator.Session.ShouldActivateWindow(contentNeedsFocus);
        if (contentNeedsFocus && !activate)
        {
            DiagLog.Write(
                "App",
                $"preview stays non-activating for Explorer follow-up; source={coordinator.Session.Source}; path={coordinator.Session.ActivePath ?? "<none>"}");
        }
        return activate;
    }

    // The renderer consumes the mapping on every path, including a failed render.
    public async Task TryUpgradeAsync(
        PreviewSessionSnapshot session,
        PreviewReady raster,
        Func<string, CancellationToken, Task<NativeAnimationFrames?>> extract,
        Action<PreviewReady, string, NativeAnimationFrames, long> render)
    {
        var (generation, cancellationToken, path, _) = session;
        string rasterRequestId = raster.RequestId;
        NativeAnimationFrames? frames = null;
        bool framesOwnershipTransferred = false;
        long handoffStarted = Stopwatch.GetTimestamp();
        try
        {
            frames = await extract(rasterRequestId, cancellationToken);

            if (frames is null
                || frames.FrameCount <= 1
                || !coordinator.Session.IsCurrent(session)
                || !coordinator.Session.IsCurrentPath(path)
                || !coordinator.Session.IsCurrentRequest(rasterRequestId))
            {
                return;
            }

            var ready = new PreviewReady(
                $"animated-native-{generation}",
                "image",
                System.IO.Path.GetFileName(path),
                frames.Width,
                frames.Height)
            {
                SourceWidth = raster.SourceWidth,
                SourceHeight = raster.SourceHeight,
            };
            coordinator.Session.SetRequestId(null);
            try
            {
                long elapsed = Math.Max(0, (long)Stopwatch.GetElapsedTime(handoffStarted).TotalMilliseconds);
                framesOwnershipTransferred = true;
                render(ready, path, frames, elapsed);
            }
            finally
            {
                await coordinator.CloseCurrentAsync(rasterRequestId);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"animated image upgrade failed gen={generation}; {ex}");
        }
        finally
        {
            if (!framesOwnershipTransferred)
                frames?.Dispose();
        }
    }
}
