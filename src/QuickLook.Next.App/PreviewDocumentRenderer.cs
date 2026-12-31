using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewDocumentRenderer(
    PreviewSession session,
    PreviewRevealController reveal,
    PdfPreviewPresenter pdf,
    TextPreviewPresenter text,
    TablePreviewPresenter table,
    OfficePreviewPresenter office,
    ListingPreviewPresenter listing,
    FileCardPresenter card,
    PreviewHeroPresenter hero,
    MediaPreviewPresenter media)
{
    private readonly PreviewCleanup _cleanup = new(
        media.Clear, pdf.Clear, text.Clear, table.Clear, office.Clear, listing.Reset, card.Clear, hero.Clear);

    public void Clear() => _cleanup.Run();

    /// <summary>The shown video stands still until the next one replaces it.</summary>
    public bool HoldsVideo => media.IsHolding;

    public void ClearMedia() => media.Clear();

    public void RefreshPalette()
    {
        table.RefreshPalette();
        office.RefreshPalette();
        text.RefreshPalette();
        card.RefreshPalette();
    }

    public PreviewRenderResult Render(PreviewRenderer renderer, PreviewReady ready, (double Width, double Height) maxContent)
        => renderer switch
        {
            PreviewRenderer.Pdf => pdf.Render(ready.RequestId, ready, maxContent),
            PreviewRenderer.Office => office.Render(ready, maxContent),
            PreviewRenderer.Table => table.Render(ready, maxContent),
            PreviewRenderer.Listing => RenderListing(ready, maxContent),
            PreviewRenderer.Card => card.Render(ready, maxContent),
            PreviewRenderer.Text => RenderText(ready, maxContent),
            PreviewRenderer.Media => media.Render(ready, maxContent),
            _ => throw new ArgumentOutOfRangeException(nameof(renderer)),
        };

    private PreviewRenderResult RenderText(PreviewReady ready, (double Width, double Height) maxContent)
    {
        var settings = AppSettings.Current;
        bool wrap = TextWrappingPolicy.ShouldWrap(settings.TextWrapping, ready.TextFormat, ready.Markdown is not null);
        int generation = session.Generation;
        reveal.MarkPhase(generation, "text-render-start", $"chars={ready.TextContent?.Length ?? 0}");
        var result = text.Render(
            ready, maxContent, wrap, settings.TextSize, settings.TextLineNumbers, session.ShouldFocusContent());
        reveal.MarkPhase(generation, "text-render-scheduled", $"status={result.Status}");
        hero.StartLoad(ready);
        return result;
    }

    private PreviewRenderResult RenderListing(PreviewReady ready, (double Width, double Height) maxContent)
    {
        var result = listing.Render(ready, maxContent);
        hero.ShowListingFallback(ready);
        hero.StartLoad(ready);
        return result;
    }
}
