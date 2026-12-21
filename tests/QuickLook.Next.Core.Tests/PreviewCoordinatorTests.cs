using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewCoordinatorTests
{
    [Fact]
    public async Task LateCloseCannotReleaseReplacementRequestOrArchiveEntry()
    {
        var coordinator = new PreviewCoordinator();
        PreviewSession session = coordinator.Session;
        var oldEntry = new Entry();
        var newEntry = new Entry();
        var closed = new List<string>();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.AdoptArchiveEntry(oldEntry);
        coordinator.RegisterParser("old", id =>
        {
            closed.Add(id);
            return pending.Task;
        });
        Assert.Equal("old", coordinator.ParserRequestId);

        Task closing = coordinator.CloseCurrentAsync();
        Assert.Null(session.CurrentRequestId);
        Assert.Null(coordinator.ParserRequestId);
        Assert.False(coordinator.HasArchiveEntry);
        Assert.Equal(0, oldEntry.Disposals);

        coordinator.AdoptArchiveEntry(newEntry);
        coordinator.RegisterRaster("new", id =>
        {
            closed.Add(id);
            return Task.CompletedTask;
        });
        await coordinator.CloseCurrentAsync("old");
        pending.SetResult();
        await closing;

        Assert.Equal(1, oldEntry.Disposals);
        Assert.Equal(0, newEntry.Disposals);
        Assert.Null(coordinator.ParserRequestId);
        Assert.Equal("new", session.CurrentRequestId);
        Assert.True(coordinator.HasArchiveEntry);
        session.Clear();
        await coordinator.CloseCurrentAsync("new");
        await coordinator.CloseCurrentAsync("new");
        Assert.Equal(1, newEntry.Disposals);
        Assert.Equal(["old", "new"], closed);
    }

    [Fact]
    public async Task LocalPreviewReleasesEntryEvenWithoutAHost()
    {
        var coordinator = new PreviewCoordinator();
        var entry = new Entry();
        coordinator.AdoptArchiveEntry(entry);
        await coordinator.CloseCurrentAsync("stale");
        Assert.True(coordinator.HasArchiveEntry);
        await coordinator.CloseCurrentAsync();
        await coordinator.CloseCurrentAsync();
        Assert.Equal(1, entry.Disposals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedCloseStillReleasesEntry(bool timedOut)
    {
        var coordinator = new PreviewCoordinator();
        PreviewSession session = coordinator.Session;
        var entry = new Entry();
        coordinator.AdoptArchiveEntry(entry);
        coordinator.RegisterParser("parser", _ =>
            Task.FromException(timedOut ? new TimeoutException() : new IOException()));
        await coordinator.CloseCurrentAsync();
        Assert.Null(session.CurrentRequestId);
        Assert.Equal(1, entry.Disposals);
    }

    private sealed class Entry : IDisposable
    {
        public int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }
}
