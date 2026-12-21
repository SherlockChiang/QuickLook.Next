using System.Collections.Concurrent;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class AnimationSchedulerTests
{
    private static readonly PreviewAnimationFramesOpen Open = new("child", "parent", 32, 32);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DuplicateReleasesOnlyItsOwnInputAndLeavesTheOriginalCancelable()
    {
        var workers = new List<Task>();
        var messages = new ConcurrentQueue<ControlMessage>();
        var scheduler = new AnimationScheduler(message =>
        {
            messages.Enqueue(message);
            return Task.CompletedTask;
        }, () => Open.PreviewRequestId, workers.Add);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        int originalReleases = 0;
        int duplicateReleases = 0;
        scheduler.Schedule(Open, async token =>
        {
            started.SetResult(token);
            await Task.Delay(Timeout, token);
            return null;
        }, () =>
        {
            originalReleases++;
            return Task.CompletedTask;
        });
        CancellationToken original = await started.Task.WaitAsync(Timeout);

        scheduler.Schedule(Open, _ => throw new InvalidOperationException("Duplicate decode ran"), () =>
        {
            duplicateReleases++;
            return Task.CompletedTask;
        });
        Assert.False(original.IsCancellationRequested);
        Assert.Equal(1, duplicateReleases);
        Assert.Equal(0, originalReleases);
        scheduler.CloseParent(Open.PreviewRequestId);
        await Task.WhenAll(workers).WaitAsync(Timeout);
        Assert.True(original.IsCancellationRequested);
        Assert.Equal(1, originalReleases);
        Assert.Equal(1, duplicateReleases);
        Assert.Equal(Open.RequestId, Assert.IsType<PreviewError>(Assert.Single(messages)).RequestId);
    }

    [Fact]
    public async Task CloseDuringSendWaitsForHandoffBeforeReleasingTheSection()
    {
        using var section = SharedSectionOwner.Create(64);
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new List<Task>();
        var scheduler = new AnimationScheduler(async message =>
        {
            Assert.IsType<PreviewAnimationFramesReady>(message);
            sending.SetResult();
            await resume.Task.WaitAsync(Timeout);
        }, () => Open.PreviewRequestId, workers.Add);

        scheduler.Schedule(Open, _ => PacketAsync(section), () => Task.CompletedTask);
        await sending.Task.WaitAsync(Timeout);
        Task closing = scheduler.CloseAsync(Open.RequestId);
        Assert.False(closing.IsCompleted);
        Assert.False(section.Handle.IsClosed);
        resume.SetResult();
        await closing.WaitAsync(Timeout);
        await Task.WhenAll(workers).WaitAsync(Timeout);
        Assert.True(section.Handle.IsClosed);
    }

    [Fact]
    public async Task LateCompletionCannotRemoveAReplacementWithTheSameId()
    {
        using var first = SharedSectionOwner.Create(64);
        using var second = SharedSectionOwner.Create(64);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new List<Task>();
        var messages = new ConcurrentQueue<ControlMessage>();
        var scheduler = new AnimationScheduler(message =>
        {
            messages.Enqueue(message);
            return Task.CompletedTask;
        }, () => Open.PreviewRequestId, workers.Add);
        scheduler.Schedule(Open, async _ =>
        {
            await resume.Task.WaitAsync(Timeout);
            return await PacketAsync(first);
        }, () => Task.CompletedTask);
        await scheduler.CloseAsync(Open.RequestId);
        scheduler.Schedule(Open, _ => PacketAsync(second), () => Task.CompletedTask);
        await workers[1].WaitAsync(Timeout);
        resume.SetResult();
        await Task.WhenAll(workers).WaitAsync(Timeout);

        Assert.True(first.Handle.IsClosed);
        Assert.False(second.Handle.IsClosed);
        Assert.IsType<PreviewAnimationFramesReady>(Assert.Single(messages));
        scheduler.CancelAll();
        await Task.WhenAll(workers).WaitAsync(Timeout);
        Assert.True(second.Handle.IsClosed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureAfterCloseIsNotSentToANewRequest(bool throws)
    {
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new List<Task>();
        var messages = new List<ControlMessage>();
        var scheduler = new AnimationScheduler(message =>
        {
            messages.Add(message);
            return Task.CompletedTask;
        }, () => Open.PreviewRequestId, workers.Add);
        scheduler.Schedule(Open, async _ =>
        {
            await resume.Task.WaitAsync(Timeout);
            if (throws)
                throw new IOException();
            return null;
        }, () => Task.CompletedTask);

        await scheduler.CloseAsync(Open.RequestId);
        resume.SetResult();
        await Task.WhenAll(workers).WaitAsync(Timeout);
        Assert.Empty(messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleParentOrFailedSendReleasesUnpublishedSection(bool failSend)
    {
        using var section = SharedSectionOwner.Create(64);
        var workers = new List<Task>();
        var messages = new List<ControlMessage>();
        var scheduler = new AnimationScheduler(message =>
        {
            if (failSend && message is PreviewAnimationFramesReady)
                throw new IOException();
            messages.Add(message);
            return Task.CompletedTask;
        }, () => failSend ? Open.PreviewRequestId : "replacement", workers.Add);
        scheduler.Schedule(Open, _ => PacketAsync(section), () => Task.CompletedTask);
        await Task.WhenAll(workers).WaitAsync(Timeout);
        Assert.True(section.Handle.IsClosed);
        if (failSend)
            Assert.IsType<PreviewError>(Assert.Single(messages));
        else
            Assert.Empty(messages);
    }

    private static Task<NativeAnimationPacket?> PacketAsync(SharedSectionOwner section)
        => Task.FromResult<NativeAnimationPacket?>(new NativeAnimationPacket(section, 64, 2, 1, 1, false));
}
