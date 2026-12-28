using System.Diagnostics;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal interface IPreviewNavigationTarget : IPreviewOpenTarget
{
    bool IsVisible { get; }
    bool IsActiveForClose { get; }
    void ZoomBy(double factor);
    void ToggleFullscreen();
    void DetachExplorer();
    void ShowSelection();
    void FollowExplorer(nint window, nint view, bool usePrimaryFallback);
    void CancelFrameCallbacks();
    void ResetPreview();
    void HidePreviewWindow();
}

// Native callbacks arrive on a worker thread. Post is the only cross-thread entry point;
// all decisions about visibility, sessions and ownership run on the UI dispatcher.
internal sealed class PreviewNavigationWorkflow(
    PreviewCoordinator coordinator,
    IPreviewNavigationTarget target,
    Func<Action, bool> enqueue,
    Func<int, CancellationToken, Task>? delayAsync = null)
{
    private const int SwitchDebounceMs = 30;
    private const int DuplicateOpenCloseGuardMs = 750;
    private readonly SwitchIntentDebouncer<(NativeIntent Intent, long ReceivedAt)> _switchDebouncer =
        new(SwitchDebounceMs, enqueue, delayAsync);

    public DuplicateOpenCloseGuard ToggleGuard { get; } = new(DuplicateOpenCloseGuardMs);
    private PreviewSession Session => coordinator.Session;
    private TaskCompletionSource? _closing;
    private int _closingGeneration;
    private bool _stopped;

    public bool IsPinned { get; private set; }

    public void SetPinned(bool pinned)
    {
        IsPinned = pinned && !_stopped && target.IsVisible;
        if (IsPinned)
            _switchDebouncer.Cancel();
    }

    public void Post(NativeIntent intent)
    {
        long receivedAt = Stopwatch.GetTimestamp();
        enqueue(() =>
        {
            if (_stopped) return;
            double queueDelayMs = Stopwatch.GetElapsedTime(receivedAt).TotalMilliseconds;
            DiagLog.Write("App", $"native intent={intent.Intent}; path={intent.PrimaryPath ?? "<none>"}; visible={target.IsVisible}; uiQueue={queueDelayMs:0.0}ms");
            if (intent.Intent == PreviewIntent.Switch)
            {
                if (target.IsVisible && !IsPinned)
                {
                    _switchDebouncer.Schedule(
                        (intent, receivedAt),
                        pending => _ = DispatchSafelyAsync(pending.Intent, pending.ReceivedAt));
                }
            }
            else
            {
                _switchDebouncer.Cancel();
                _ = DispatchSafelyAsync(intent, receivedAt);
            }
        });
    }

    private async Task DispatchSafelyAsync(NativeIntent intent, long receivedAt = 0)
    {
        try
        {
            await HandleAsync(intent, receivedAt);
        }
        catch (OperationCanceledException)
        {
            DiagLog.Write("App", "preview operation canceled");
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "intent handler FAILED: " + ex);
            DiagLog.Write("App", "intent error: " + ex.Message);
        }
    }

    public void QueueCloseIntent()
        => _ = DispatchSafelyAsync(new NativeIntent(PreviewIntent.Close, []));

    public Task CloseAsync() => CloseCoreAsync(stopping: false);

    // Final shutdown also invalidates native intents already posted to the dispatcher.
    // A destroyed HWND must not be hidden or asked to restore Explorer focus.
    public Task StopAsync() => CloseCoreAsync(stopping: true);

    private Task CloseCoreAsync(bool stopping)
    {
        if (_stopped) return _closing?.Task ?? Task.CompletedTask;
        _stopped = stopping;
        IsPinned = false;
        _switchDebouncer.Cancel();
        if (_closing is { Task.IsCompleted: false } && Session.Generation == _closingGeneration)
            return _closing.Task;

        // A control can raise another close synchronously from ResetPreview.
        // Publish the completion before entering any window callback.
        _closingGeneration = Session.Generation;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closing = completion;
        _ = CompleteCloseAsync(completion);
        return completion.Task;
    }

    private async Task CompleteCloseAsync(TaskCompletionSource completion)
    {
        try
        {
            try { target.CancelFrameCallbacks(); }
            finally
            {
                ToggleGuard.Clear();
                await coordinator.ClosePreviewAsync(Reset, Hide);
            }
            completion.SetResult();
        }
        catch (Exception ex)
        {
            completion.SetException(ex);
        }

        void Reset()
        {
            _closingGeneration = Session.Generation;
            target.ResetPreview();
        }

        void Hide()
        {
            if (!_stopped) target.HidePreviewWindow();
        }
    }

    public Task OpenDroppedAsync(IReadOnlyList<string> paths, bool partial, int generation)
    {
        // A data provider may finish after a different preview has opened or after close.
        if (_stopped || !target.IsVisible || generation != Session.Generation || paths.Count == 0)
            return Task.CompletedTask;
        target.DetachExplorer();
        Session.SetSelection(paths, partial ? SelectionCoverage.Partial : SelectionCoverage.Exact);
        Session.ClearExplorerAnchor();
        return OpenWindowAsync(paths[0]);
    }

    public Task OpenWindowAsync(string path, IDisposable? archiveEntry = null)
    {
        if (_stopped)
        {
            archiveEntry?.Dispose();
            return Task.CompletedTask;
        }
        // A manual navigation supersedes any Explorer selection still waiting in the debounce queue.
        _switchDebouncer.Cancel();
        return coordinator.OpenAsync(target, path, PreviewNavigationSource.WindowNavigation, archiveEntry);
    }

    internal async Task HandleAsync(NativeIntent intent, long receivedAt = 0)
    {
        if (_stopped) return;
        // +/- zoom the image preview (only when one is showing; the global key isn't swallowed elsewhere).
        if (intent.Intent is PreviewIntent.ZoomIn or PreviewIntent.ZoomOut)
        {
            target.ZoomBy(intent.Intent == PreviewIntent.ZoomIn ? 1.15 : 1.0 / 1.15);
            return;
        }

        if (intent.Intent == PreviewIntent.Close)
        {
            await CloseAsync();
            return;
        }

        if (intent.Intent == PreviewIntent.Reload)
        {
            string? reloadPath = Session.ActivePath;
            if (target.IsActiveForClose && !string.IsNullOrWhiteSpace(reloadPath))
                await coordinator.OpenAsync(target, reloadPath, Session.Source, receivedAt: receivedAt);
            return;
        }

        if (intent.Intent == PreviewIntent.Fullscreen)
        {
            if (target.IsActiveForClose)
                target.ToggleFullscreen();
            return;
        }

        if (intent.Intent is PreviewIntent.Open or PreviewIntent.Switch && intent.PrimaryPath is { } path)
        {
            bool isExplorerSwitch = intent.Intent == PreviewIntent.Switch;
            bool group = intent.Paths.Count > 1 || intent.Coverage == SelectionCoverage.Partial;
            bool sameGroup = group && Session.IsSelection(intent.Paths, intent.Coverage);
            bool changedGroup = (group || Session.BrowsingSelection) && !sameGroup;
            // Explorer still owns the entire selection while the window moves through its members.
            if (isExplorerSwitch && (IsPinned || !target.IsVisible || sameGroup
                || (!changedGroup && !Session.ShouldAcceptExplorerSwitch(path, target.IsVisible))))
                return;

            // The shown file keeps the focus in Explorer and only got other neighbors. A video plays on.
            if (isExplorerSwitch && changedGroup
                && string.Equals(Session.ActivePath, path, StringComparison.OrdinalIgnoreCase))
            {
                Session.SetSelection(intent.Paths, intent.Coverage);
                Session.MoveExplorerAnchor(path);
                target.FollowExplorer(intent.SourceWindowHandle, intent.SourceViewHandle, usePrimaryFallback: false);
                target.ShowSelection();
                return;
            }

            if (intent.Intent == PreviewIntent.Open && target.IsVisible && !changedGroup
                && (sameGroup || string.Equals(Session.ActivePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                if (ToggleGuard.ShouldIgnoreToggleClose(path, Environment.TickCount64))
                {
                    DiagLog.Write("App", $"duplicate open ignored after reveal; path={path}");
                    return;
                }

                await CloseAsync();
                return;
            }

            PreviewNavigationSource source = intent.Intent == PreviewIntent.Open
                ? PreviewNavigationSource.ExplorerOpen
                : PreviewNavigationSource.ExplorerSwitch;
            Session.SetSelection(intent.Paths, intent.Coverage);
            target.FollowExplorer(intent.SourceWindowHandle, intent.SourceViewHandle, usePrimaryFallback: !isExplorerSwitch);
            await coordinator.OpenAsync(target, path, source, receivedAt: receivedAt);
        }
    }
}
