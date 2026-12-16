using System.Diagnostics;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal interface IPreviewNavigationTarget : IPreviewOpenTarget
{
    bool IsVisible { get; }
    bool IsActiveForClose { get; }
    void ZoomBy(double factor);
    void ToggleFullscreen();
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

    public void Post(NativeIntent intent)
    {
        long receivedAt = Stopwatch.GetTimestamp();
        enqueue(() =>
        {
            double queueDelayMs = Stopwatch.GetElapsedTime(receivedAt).TotalMilliseconds;
            DiagLog.Write("App", $"native intent={intent.Intent}; path={intent.PrimaryPath ?? "<none>"}; visible={target.IsVisible}; uiQueue={queueDelayMs:0.0}ms");
            if (intent.Intent == PreviewIntent.Switch)
            {
                if (target.IsVisible)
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

    public Task CloseAsync()
    {
        _switchDebouncer.Cancel();
        target.CancelFrameCallbacks();
        ToggleGuard.Clear();
        return coordinator.ClosePreviewAsync(target.ResetPreview, target.HidePreviewWindow);
    }

    public Task OpenWindowAsync(string path, IDisposable? archiveEntry = null)
    {
        // A manual navigation supersedes any Explorer selection still waiting in the debounce queue.
        _switchDebouncer.Cancel();
        return coordinator.OpenAsync(target, path, PreviewNavigationSource.WindowNavigation, archiveEntry);
    }

    internal async Task HandleAsync(NativeIntent intent, long receivedAt = 0)
    {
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
            if (isExplorerSwitch && !Session.ShouldAcceptExplorerSwitch(path, target.IsVisible))
                return;

            if (intent.Intent == PreviewIntent.Open
                && target.IsVisible
                && string.Equals(Session.ActivePath, path, StringComparison.OrdinalIgnoreCase))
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
            target.FollowExplorer(intent.SourceWindowHandle, intent.SourceViewHandle, usePrimaryFallback: !isExplorerSwitch);
            await coordinator.OpenAsync(target, path, source, receivedAt: receivedAt);
        }
    }
}
