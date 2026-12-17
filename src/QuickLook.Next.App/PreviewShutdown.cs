using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// Both tray exit and Window.Closed enter here on the dispatcher. Publish the
// completion before cancellation, which itself can synchronously close a window.
internal sealed class PreviewShutdown(
    CancellationTokenSource lifetime,
    Func<Task> stopNavigation,
    PreviewCleanup services)
{
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stopping;

    public async Task StopAsync()
    {
        if (_stopping)
        {
            await _completion.Task;
            return;
        }

        _stopping = true;
        try
        {
            try { lifetime.Cancel(); }
            catch (AggregateException ex) { DiagLog.Write("App", "lifetime cancellation failed: " + ex); }
            try { await stopNavigation(); }
            catch (Exception ex) { DiagLog.Write("App", "preview shutdown failed: " + ex); }
            try { services.Run(); }
            catch (Exception ex) { DiagLog.Write("App", "service shutdown failed: " + ex); }
        }
        finally
        {
            _completion.SetResult();
        }
    }
}
