using System.Diagnostics;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewRevealController(
    PreviewCoordinator coordinator,
    NativeBridge native,
    PreviewWindowController windowController,
    PreviewWindowLayout layout,
    DuplicateOpenCloseGuard duplicateOpenCloseGuard,
    ShellNavigationController shellNavigation,
    TextPreviewPresenter textPresenter,
    PreviewRevealView view,
    Action ensureCompositor,
    Action<bool> setBackgroundEfficiency,
    Action resetKeyboardCloseQueue,
    Func<PreviewSessionSnapshot, PreviewFailure, string?, bool> tryShowErrorPreview)
{
    private bool _previewVisible;
    private bool _previewRevealPending;
    private long _loadingShellShowStarted;

    private PreviewSession Session => coordinator.Session;
    private PreviewLifecycleTiming? Timing => coordinator.Timing;

    public bool IsVisible => _previewVisible;
    public bool CanReuseWindow => PreviewWindowPolicy.CanReuseWindow(_previewVisible, layout.IsTemporarilyHidden);
    public bool IsRevealPending => _previewRevealPending;
    public bool IsActiveForClose => _previewVisible || _previewRevealPending;

    public void BeginTransition()
    {
        CancelFrameCallbacks();
        DiagLog.Write("App", $"preview transition begin; visible={_previewVisible}; request={Session.CurrentRequestId}");
        native.SetPreviewVisible(true);
        _previewRevealPending = true;
        view.BeginTransition();
    }

    public void ShowLoadingShell()
    {
        if (CanReuseWindow)
        {
            MarkPhase(Session.Generation, "loading-indicator-visible");
            view.AnnounceLoading();
            return;
        }

        using var trace = DiagLog.TraceScope("App", "preview loading shell show", 50);
        _loadingShellShowStarted = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering -= OnLoadingShellFirstFrame;
        CompositionTarget.Rendering += OnLoadingShellFirstFrame;
        // The first Space-open owns the keyboard immediately. Explorer switches arrive while the
        // preview is already visible and remain non-activating so the shell can keep selecting.
        ShowWindow(
            activate: PreviewRevealPolicy.ShouldActivateLoadingShell(Session.Source),
            resizeToDefault: true);
        view.AnnounceLoading();
        MarkPhase(Session.Generation, "loading-shell-show-requested");
        layout.EndTransition();
    }

    public void Reveal(bool activate, bool finalContent = true)
    {
        bool textPreviewVisible = textPresenter.IsVisible;
        if (PreviewRevealPolicy.ShouldWaitForTextContent(
                finalContent, textPreviewVisible, textPresenter.ContentReady.IsCompletedSuccessfully))
        {
            _ = RevealTextWhenReadyAsync(activate, Session.Generation, Session.Token);
            return;
        }
        if (finalContent && textPreviewVisible)
            MarkPhase(Session.Generation, "text-render-complete");
        DiagLog.Write("App", $"preview reveal; activate={activate}; visible={_previewVisible}; tempHidden={layout.IsTemporarilyHidden}");
        _previewRevealPending = false;
        resetKeyboardCloseQueue();
        view.StopLoading();
        if (!CanReuseWindow)
        {
            ShowWindow(activate, resizeToDefault: false);
            layout.EndTransition();
        }
        else
        {
            windowController.Raise(activate);
            ensureCompositor();
        }
        view.ShowContent(finalContent);
        MarkPhase(Session.Generation, finalContent ? "reveal-called" : "placeholder-reveal");
        if (finalContent)
        {
            CompositionTarget.Rendering -= OnPreviewFinalFirstFrame;
            CompositionTarget.Rendering += OnPreviewFinalFirstFrame;
        }
        duplicateOpenCloseGuard.NoteReveal(Session.CurrentPath, Environment.TickCount64);
    }

    public void ShowWindow(bool activate, bool resizeToDefault = true)
    {
        using var trace = DiagLog.TraceScope("App", $"window show activate={activate}; resizeDefault={resizeToDefault}; visible={_previewVisible}", 100);
        bool openingFromHidden = !_previewVisible;
        windowController.SetNoActivateStyle(enabled: false);
        var appWindow = layout.GetAppWindow();
        if (!_previewVisible && resizeToDefault)
            layout.ResizeForTextContent(560, 340, raiseWindow: false);
        else if (openingFromHidden)
            layout.CenterPreviewWindowInCurrentDisplay(appWindow);
        bool fallbackShown = false;
        try { appWindow.Show(false); }
        catch
        {
            windowController.ShowNoActivate();
            fallbackShown = true;
        }
        if (fallbackShown)
        {
            if (activate)
                windowController.Activate();
        }
        else
        {
            windowController.Raise(activate);
        }
        ensureCompositor();
        _previewVisible = true;
        setBackgroundEfficiency(false);
        native.SetPreviewVisible(true);
        if (!_previewRevealPending)
            view.RestoreOpacity();
    }

    public void HideWindow()
    {
        using var trace = DiagLog.TraceScope("App", $"window hide visible={_previewVisible}; request={Session.CurrentRequestId}", 100);
        resetKeyboardCloseQueue();
        _previewRevealPending = false;
        layout.EndTransition();
        view.Reset();
        native.SetPreviewVisible(false);
        windowController.RestoreShellFocusIfOwned(shellNavigation.TakeSourceFrame());
        try { layout.GetAppWindow().Hide(); }
        catch { windowController.Hide(); }
        layout.ExitFullscreen();
        windowController.ReleaseTopmost();
        _previewVisible = false;
        setBackgroundEfficiency(true);
    }

    public void CancelFrameCallbacks()
    {
        CompositionTarget.Rendering -= OnLoadingShellFirstFrame;
        CompositionTarget.Rendering -= OnPreviewFinalFirstFrame;
        _loadingShellShowStarted = 0;
    }

    public void MarkPhase(int generation, string phase, string? detail = null)
    {
        if (Timing is { } timing && timing.Generation == generation)
            timing.Mark(phase, detail);
    }

    private void OnLoadingShellFirstFrame(object? sender, object e)
    {
        CompositionTarget.Rendering -= OnLoadingShellFirstFrame;
        long started = _loadingShellShowStarted;
        _loadingShellShowStarted = 0;
        if (started != 0)
            DiagLog.Write("App", $"loading shell first frame {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.0}ms");
        MarkPhase(Session.Generation, "loading-shell-first-frame");
    }

    private void OnPreviewFinalFirstFrame(object? sender, object e)
    {
        CompositionTarget.Rendering -= OnPreviewFinalFirstFrame;
        PreviewLifecycleTiming? timing = Timing;
        if (timing is null || timing.Generation != Session.Generation || timing.IsTerminal)
            return;
        timing.Mark("final-first-frame");
        timing.Complete("revealed");
    }

    private async Task RevealTextWhenReadyAsync(bool activate, int generation, CancellationToken token)
    {
        try
        {
            bool ready = await PreviewContentCompletion.WaitAsync(
                () => textPresenter.ContentReady,
                () => Session.IsCurrent(generation, token)
                    && textPresenter.IsVisible,
                token);
            if (ready) Reveal(activate);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagLog.Write("App", "text presentation failed: " + ex);
            if (Session.IsCurrent(generation, token)
                && Session.TryGetActiveSnapshot(Session.ActivePath ?? "", out var session))
                tryShowErrorPreview(session, new PreviewFailure(PreviewFailureKind.Content, true), "text-render");
        }
    }
}
