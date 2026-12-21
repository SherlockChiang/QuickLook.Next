namespace QuickLook.Next.App;

internal sealed class SwitchIntentDebouncer<T>(
    int delayMs,
    Func<Action, bool> enqueue,
    Func<int, CancellationToken, Task>? delayAsync = null)
{
    private readonly Func<int, CancellationToken, Task> _delayAsync =
        delayAsync ?? (static (ms, token) => Task.Delay(ms, token));
    private CancellationTokenSource? _cts;

    public void Schedule(T item, Action<T> onReady)
    {
        Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _delayAsync(delayMs, cts.Token).ContinueWith(task =>
        {
            if (task.IsCanceled || task.IsFaulted)
            {
                DisposeQuietly(cts);
                return;
            }

            if (!enqueue(() =>
                {
                    try
                    {
                        if (!ReferenceEquals(_cts, cts) || cts.IsCancellationRequested)
                            return;
                        _cts = null;
                        onReady(item);
                    }
                    finally
                    {
                        DisposeQuietly(cts);
                    }
                }))
            {
                DisposeQuietly(cts);
            }
        }, TaskScheduler.Default);
    }

    public void Cancel()
    {
        CancellationTokenSource? cts = _cts;
        if (cts is null)
            return;

        _cts = null;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        DisposeQuietly(cts);
    }

    private static void DisposeQuietly(CancellationTokenSource cts)
    {
        try { cts.Dispose(); }
        catch (ObjectDisposedException) { }
    }
}
