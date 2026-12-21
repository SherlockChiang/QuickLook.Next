using Xunit;

namespace QuickLook.Next.App;

public sealed class SwitchIntentDebouncerTests
{
    [Fact]
    public async Task RapidSchedulesCancelEarlierDelaysAndDeliverOnlyLatestItem()
    {
        var queue = new Queue<Action>();
        var enqueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gates = new List<(TaskCompletionSource Tcs, CancellationToken Token)>();
        var delivered = new List<string>();

        var debouncer = new SwitchIntentDebouncer<string>(
            30,
            action =>
            {
                queue.Enqueue(action);
                enqueued.TrySetResult();
                return true;
            },
            (_, token) =>
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() => tcs.TrySetCanceled(token));
                gates.Add((tcs, token));
                return tcs.Task;
            });

        debouncer.Schedule("first", delivered.Add);
        debouncer.Schedule("second", delivered.Add);

        Assert.Equal(2, gates.Count);
        Assert.True(gates[0].Token.IsCancellationRequested);
        Assert.False(gates[1].Token.IsCancellationRequested);

        gates[1].Tcs.SetResult();
        await enqueued.Task;
        DrainPending(queue);

        Assert.Equal(["second"], delivered);
    }

    [Fact]
    public async Task CancelPreventsQueuedCallbackFromRunningAndIsIdempotent()
    {
        var queue = new Queue<Action>();
        var readyToEnqueue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<string>();

        var debouncer = new SwitchIntentDebouncer<string>(
            30,
            action =>
            {
                queue.Enqueue(action);
                readyToEnqueue.TrySetResult();
                return true;
            },
            (_, _) => delayGate.Task);

        debouncer.Schedule("stale", delivered.Add);
        delayGate.SetResult();
        await readyToEnqueue.Task;

        debouncer.Cancel();
        debouncer.Cancel();
        DrainPending(queue);

        Assert.Empty(delivered);
    }

    [Fact]
    public async Task FailedEnqueueCleansUpWithoutBreakingSubsequentSchedules()
    {
        var queue = new Queue<Action>();
        bool allowEnqueue = false;
        var firstAttemptDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAttemptDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<string>();

        var debouncer = new SwitchIntentDebouncer<string>(
            10,
            action =>
            {
                if (!allowEnqueue)
                {
                    firstAttemptDone.TrySetResult();
                    return false;
                }
                queue.Enqueue(action);
                secondAttemptDone.TrySetResult();
                return true;
            },
            (_, _) => Task.CompletedTask);

        debouncer.Schedule("dropped", delivered.Add);
        await firstAttemptDone.Task;
        Assert.Empty(delivered);

        allowEnqueue = true;
        debouncer.Schedule("kept", delivered.Add);
        await secondAttemptDone.Task;
        DrainPending(queue);

        Assert.Equal(["kept"], delivered);
    }

    private static void DrainPending(Queue<Action> queue)
    {
        while (queue.Count > 0)
            queue.Dequeue().Invoke();
    }
}
