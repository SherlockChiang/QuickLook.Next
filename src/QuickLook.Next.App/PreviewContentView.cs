using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// WinUI handoff for a prepared preview. Use the same bounds for measurement
// and resize, including a later transition from a still image to native frames.
internal sealed class PreviewContentView(
    PreviewChromePresenter chrome,
    PreviewPanelController panels,
    PreviewWindowLayout layout,
    PreviewRevealController reveal,
    PreviewDocumentRenderer documents,
    PreviewImageRenderer images) : IPreviewPresentationView
{
    private (PreviewReady Ready, PreviewRenderResult Result)? _passed;

    /// <summary>Whether a listing that comes now only leads to one of its files.</summary>
    public required Func<bool> PassesListing { get; init; }

    private readonly PreviewCleanup _cleanup = new(
        images.Clear, documents.Clear, panels.ResetPreviewState, chrome.Reset);

    public void Reset() => _cleanup.Run();

    /// <summary>Leaves a video that still stands on screen, since nothing else was shown after it.</summary>
    public void ResetUnlessHeld()
    {
        if (documents.HoldsVideo)
            chrome.Reset();
        else
            Reset();
    }

    /// <summary>The next file is no video, or takes too long to become one.</summary>
    public void ClearHeldVideo()
    {
        if (!documents.HoldsVideo)
            return;
        documents.ClearMedia();
        panels.ResetPreviewState();
        reveal.BeginTransition();
    }

    public void RefreshPalette() => documents.RefreshPalette();

    public void Reveal(bool activate)
    {
        if (_passed is null)
            reveal.Reveal(activate);
    }

    /// <summary>
    /// The next image of an archive needs its listing first. The window neither shows that listing nor
    /// takes its size, unless the way ends there.
    /// </summary>
    public void RevealPassedListing()
    {
        if (_passed is not { } passed)
            return;
        _passed = null;
        chrome.Show(passed.Ready, showRasterTools: false);
        images.UpdateTools();
        layout.ResizeForPreview(PreviewWindowBounds.For(PreviewRenderer.Listing), passed.Result);
        chrome.SetStatus(passed.Result.Status);
        reveal.Reveal(activate: false);
    }

    public void Render(PreviewRenderer renderer, PreviewReady ready)
    {
        _passed = null;
        if (renderer == PreviewRenderer.Listing && PassesListing())
        {
            panels.Show(renderer);
            images.ClearRaster();
            var hidden = documents.Render(renderer, ready, layout.GetMaxContentSize(PreviewWindowBounds.For(renderer)));
            _passed = (ready, hidden);
            return;
        }
        if (renderer == PreviewRenderer.Status)
        {
            chrome.SetStatus(UiStrings.BuildPreviewStatus(ready.Kind, ready.Title));
            return;
        }

        bool raster = renderer == PreviewRenderer.Raster;
        chrome.Show(ready, showRasterTools: raster);
        images.UpdateTools();
        panels.Show(renderer);
        if (!raster)
            images.ClearRaster();

        var bounds = PreviewWindowBounds.For(renderer);
        var maxContent = layout.GetMaxContentSize(bounds);
        var result = raster
            ? images.Render(ready, maxContent)
            : documents.Render(renderer, ready, maxContent);
        layout.ResizeForPreview(bounds, result);
        if (raster)
            images.ScheduleAfterResize(ready);
        chrome.SetStatus(result.Status);
    }

    public void RenderAnimation(PreviewReady ready, string path, NativeAnimationFrames frames, long elapsed)
    {
        bool presenterOwnsFrames = false;
        try
        {
            chrome.Show(ready, showRasterTools: true);
            images.UpdateTools();
            var bounds = PreviewWindowBounds.Raster;
            var result = images.RenderAnimation(ready, path, frames, elapsed, layout.GetMaxContentSize(bounds));
            presenterOwnsFrames = true;
            // Keep the static surface visible until the first animation bitmap has been populated.
            panels.ShowAnimatedImage();
            images.FinishAnimationHandoff();
            layout.ResizeForPreview(bounds, result);
            chrome.SetStatus(frames.IsTruncated
                ? $"{result.Status} - {UiStrings.Get("AnimationFramesTruncated")}"
                : result.Status);
        }
        finally
        {
            if (!presenterOwnsFrames)
                frames.Dispose();
        }
    }

    /// <summary>The same file keeps playing; the player only knows more about it now.</summary>
    public void UpdateMedia(PreviewReady ready)
    {
        chrome.Show(ready, showRasterTools: false);
        var bounds = PreviewWindowBounds.For(PreviewRenderer.Media);
        layout.ResizeForPreview(bounds, MediaPreviewPresenter.Measure(ready, layout.GetMaxContentSize(bounds)));
    }

    public void ShowError(string title, string message)
    {
        documents.ClearMedia();
        panels.ShowError();
        chrome.ShowError(title, message);
        layout.ResizeForTextContent(520, 352);
        reveal.Reveal(activate: false);
    }
}
