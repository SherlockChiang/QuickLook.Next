using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class FileCardPresenter(
    PreviewSession session,
    NativeThumbnailScheduler thumbnails,
    Func<bool> isCloudOrigin,
    Func<ParserHostSupervisor?> getParser,
    Func<double> getScale,
    FileCardView view)
{
    private readonly PreviewCardPolicy _policy = new(
        UiStrings.Get, UiStrings.LocalizePreviewKind, PreviewMetadataFormatter.FormatBytes);

    public PreviewRenderResult Render(PreviewReady ready, (double Width, double Height) maxContent)
    {
        string? path = session.CurrentPath;
        FileCard card = _policy.Describe(ready, path);
        view.Show(card);
        if (session.ShouldFocusContent())
            view.FocusContent();
        // The Shell may read an online-only file for its icon.
        if (!string.IsNullOrWhiteSpace(path) && !isCloudOrigin())
            _ = LoadIconAsync(path, session.Generation, session.Token);
        if (card.ShowsLetters)
            _ = LoadLettersAsync(ready.RequestId, session.Generation, session.Token);
        var (width, height) = FileCardLayout.Measure(card, maxContent);
        return new(UiStrings.BuildPreviewStatus(ready.Kind, ready.Title), width, height);
    }

    public void Clear() => view.Clear();

    public void RefreshPalette() => view.RefreshPalette();

    private async Task LoadIconAsync(string path, int generation, CancellationToken token)
    {
        try
        {
            int size = Math.Min(256, Pixels(FileCardLayout.IconEdge));
            NativeRasterImage? icon = await thumbnails.LoadIconAsync(path, size, token);
            if (icon is not null && session.IsCurrent(generation, token) && session.IsCurrentPath(path))
                view.ShowIcon(icon);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "file card icon failed: " + ex.GetType().Name);
        }
    }

    // The host draws them from the file it still holds. The path never leads back to it.
    private async Task LoadLettersAsync(string requestId, int generation, CancellationToken token)
    {
        NativeRasterImage? letters = null;
        try
        {
            if (getParser() is { } parser)
                letters = await parser.DrawFontLettersAsync(
                    requestId, Math.Min(NativeAbi.MaxFontSampleWidth, Pixels(FileCardLayout.LettersWidth)), token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "font letters failed: " + ex.GetType().Name);
        }
        if (session.IsCurrent(generation, token) && session.IsCurrentRequest(requestId))
            view.ShowLetters(letters);
    }

    private int Pixels(double length) => (int)Math.Ceiling(length * getScale());
}
