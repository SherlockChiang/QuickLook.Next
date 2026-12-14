using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewRevealController(
    DispatcherQueue dispatcherQueue,
    PreviewCoordinator coordinator,
    NativeBridge native,
    PreviewWindowController windowController,
    PreviewWindowLayout layout,
    DuplicateOpenCloseGuard duplicateOpenCloseGuard,
    PreviewDisplayTracker previewDisplayTracker,
    SwitchIntentDebouncer<(NativeIntent Intent, long ReceivedAt)> switchDebouncer,
    ShellNavigationController shellNavigation,
    PreviewDialogs dialogs,
    Func<bool> isSettingsWindowOpen,
    Func<TextPreviewPresenter?> getTextPresenter,
    Func<bool> prefersReducedMotion,
    Func<Compositor?> ensureCompositor,
    Action<bool> setBackgroundEfficiency,
    Action resetKeyboardCloseQueue,
    Action queueCloseIntent,
    Func<PreviewSessionSnapshot, PreviewFailure, string?, bool> tryShowErrorPreview,
    FrameworkElement PreviewContentHost,
    FrameworkElement ErrorPanel,
    TextBlock ErrorText,
    ProgressRing LoadingRing,
    FrameworkElement TextPreviewContainer,
    TextBlock StatusText,
    double maxTextWindowWidth,
    double maxTextWindowHeight)
{
    private bool _previewVisible;
    private bool _previewRevealPending;
    private bool _previewWindowActivated;
    private bool _focusLossCloseQueued;
    private long _loadingShellShowStarted;

    private PreviewSession Session => coordinator.Session;
    private PreviewLifecycleTiming? Timing => coordinator.Timing;

    public bool IsVisible => _previewVisible;
    public bool IsRevealPending => _previewRevealPending;
    public bool IsActiveForClose => _previewVisible || _previewRevealPending;

    public void BeginTransition()
    {
        CancelFrameCallbacks();
        DiagLog.Write("App", $"preview transition begin; visible={_previewVisible}; request={Session.CurrentRequestId}");
        native.SetPreviewVisible(true);
        _previewRevealPending = true;
        PreviewContentHost.Opacity = 0;
        PreviewContentHost.IsHitTestVisible = false;
        ErrorPanel.Visibility = Visibility.Collapsed;
        LoadingRing.Visibility = Visibility.Visible;
        LoadingRing.IsActive = true;
    }

    public void ShowLoadingShell()
    {
        if (PreviewRevealPolicy.ShouldReuseVisibleLoadingIndicator(_previewVisible, layout.IsTemporarilyHidden))
        {
            MarkPhase(Session.Generation, "loading-indicator-visible");
            AnnounceLifecycle(
                LoadingRing,
                StatusText.Text,
                AutomationNotificationKind.Other,
                AutomationNotificationProcessing.MostRecent);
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
        AnnounceLifecycle(
            LoadingRing,
            StatusText.Text,
            AutomationNotificationKind.Other,
            AutomationNotificationProcessing.MostRecent);
        MarkPhase(Session.Generation, "loading-shell-show-requested");
        layout.EndTransition();
    }

    public void Reveal(bool activate, bool finalContent = true)
    {
        bool textPreviewVisible = TextPreviewContainer.Visibility == Visibility.Visible;
        if (getTextPresenter() is { } presenter
            && PreviewRevealPolicy.ShouldWaitForTextContent(
                finalContent,
                textPreviewVisible,
                presenter.ContentReady.IsCompletedSuccessfully))
        {
            _ = RevealTextWhenReadyAsync(activate, Session.Generation, Session.Token);
            return;
        }
        if (finalContent && textPreviewVisible)
            MarkPhase(Session.Generation, "text-render-complete");
        DiagLog.Write("App", $"preview reveal; activate={activate}; visible={_previewVisible}; tempHidden={layout.IsTemporarilyHidden}");
        _previewRevealPending = false;
        resetKeyboardCloseQueue();
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        if (PreviewRevealPolicy.ShouldShowWindowOnReveal(_previewVisible, layout.IsTemporarilyHidden))
        {
            ShowWindow(activate, resizeToDefault: false);
            layout.EndTransition();
        }
        else
        {
            windowController.Raise(activate);
            ensureCompositor();
        }
        FadeInContent();
        bool isError = ErrorPanel.Visibility == Visibility.Visible;
        switch (PreviewRevealPolicy.ResolveAnnouncement(finalContent, isError))
        {
            case PreviewRevealAnnouncement.Completed:
                AnnounceLifecycle(
                    PreviewContentHost,
                    UiStrings.PreviewReadyAnnouncement,
                    AutomationNotificationKind.ActionCompleted,
                    AutomationNotificationProcessing.MostRecent);
                break;
            case PreviewRevealAnnouncement.Aborted:
                AnnounceLifecycle(
                    ErrorText,
                    ErrorText.Text,
                    AutomationNotificationKind.ActionAborted,
                    AutomationNotificationProcessing.ImportantMostRecent);
                break;
            default:
                AnnounceLifecycle(
                    PreviewContentHost,
                    StatusText.Text,
                    AutomationNotificationKind.Other,
                    AutomationNotificationProcessing.MostRecent);
                break;
        }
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
            layout.ResizeWindowForContent(560, 340, maxTextWindowWidth, maxTextWindowHeight, raiseWindow: false);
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
            PreviewContentHost.Opacity = 1;
    }

    public void HideWindow()
    {
        using var trace = DiagLog.TraceScope("App", $"window hide visible={_previewVisible}; request={Session.CurrentRequestId}", 100);
        previewDisplayTracker.Stop();
        switchDebouncer.Cancel();
        resetKeyboardCloseQueue();
        _previewRevealPending = false;
        layout.EndTransition();
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        PreviewContentHost.Opacity = 1;
        PreviewContentHost.IsHitTestVisible = true;
        native.SetPreviewVisible(false);
        windowController.RestoreShellFocusIfOwned(shellNavigation.TakeSourceFrame());
        try { layout.GetAppWindow().Hide(); }
        catch { windowController.Hide(); }
        layout.ExitFullscreen();
        windowController.ReleaseTopmost();
        _previewVisible = false;
        setBackgroundEfficiency(true);
    }

    public void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        _previewWindowActivated = args.WindowActivationState != WindowActivationState.Deactivated;
        if (_previewWindowActivated || _focusLossCloseQueued)
            return;

        _focusLossCloseQueued = true;
        int generation = Session.Generation;
        dispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.Low,
            () =>
            {
                _focusLossCloseQueued = false;
                if (Session.Generation != generation
                    || !PreviewWindowPolicy.ShouldCloseAfterDeactivation(
                        AppSettings.Current.ClosePreviewOnFocusLoss,
                        _previewVisible,
                        _previewWindowActivated,
                        dialogs.IsOpen,
                        isSettingsWindowOpen()))
                {
                    return;
                }

                DiagLog.Write("App", "preview close after confirmed focus loss");
                queueCloseIntent();
            });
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

    public void CompleteTiming(int generation, string outcome)
    {
        if (Timing is { } timing && timing.Generation == generation)
            timing.Complete(outcome);
    }

    public void AnnounceLifecycle(
        FrameworkElement element,
        string message,
        AutomationNotificationKind kind,
        AutomationNotificationProcessing processing)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        int generation = Session.Generation;
        dispatcherQueue.TryEnqueue(() =>
        {
            if (Session.Generation != generation)
                return;
            AutomationPeer? peer = FrameworkElementAutomationPeer.FromElement(element)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
            peer?.RaiseNotificationEvent(
                kind,
                processing,
                message,
                "preview.lifecycle");
        });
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
                () => getTextPresenter()!.ContentReady,
                () => Session.IsCurrent(generation, token)
                    && TextPreviewContainer.Visibility == Visibility.Visible,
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

    private void FadeInContent()
    {
        PreviewContentHost.Opacity = 1;
        PreviewContentHost.IsHitTestVisible = true;
        if (prefersReducedMotion())
            return;

        var visual = ElementCompositionPreview.GetElementVisual(PreviewContentHost);
        var compositor = visual.Compositor;
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0f, 0f);
        animation.InsertKeyFrame(
            1f,
            1f,
            compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.1f, 0.9f),
                new Vector2(0.2f, 1f)));
        animation.Duration = TimeSpan.FromMilliseconds(110);
        visual.StartAnimation("Opacity", animation);
    }
}
