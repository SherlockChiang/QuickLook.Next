using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewFileActionWorkflowTests
{
    private static Task<bool> RunOpenAsync(
        PreviewSession session, string? path, Func<string, Task<bool>> open, Action close, Action<string>? showStatus = null)
        => PreviewFileActionWorkflow.OpenAsync(
            session, path, open, () => { close(); return Task.CompletedTask; }, showStatus ?? (_ => { }), "failed", _ => { });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_NeedsNoFinishedPreviewAndClosesItAfterwards(bool committed)
    {
        var session = new PreviewSession();
        var preview = session.Begin(@"C:\preview\a.docx", PreviewNavigationSource.ExplorerOpen);
        if (committed)
            session.CommitPath(preview.Path);
        var steps = new List<string>();

        Assert.True(await RunOpenAsync(
            session, preview.Path, path => { steps.Add(path); return Task.FromResult(true); }, () => steps.Add("closed")));

        Assert.Equal([preview.Path, "closed"], steps);
    }

    [Fact]
    public async Task Open_RefusesAFileThatIsNoLongerShown()
    {
        var session = new PreviewSession();
        session.CommitPath(session.Begin(@"C:\preview\a.docx", PreviewNavigationSource.ExplorerOpen).Path);
        session.Begin(@"C:\preview\b.docx", PreviewNavigationSource.WindowNavigation);
        bool touched = false;

        foreach (string? path in new[] { @"C:\preview\a.docx", "", null })
            Assert.False(await RunOpenAsync(session, path, _ => { touched = true; return Task.FromResult(true); }, () => touched = true));
        session.BeginClose();
        session.Clear();
        Assert.False(await RunOpenAsync(session, @"C:\preview\b.docx", _ => { touched = true; return Task.FromResult(true); }, () => touched = true));

        Assert.False(touched);
    }

    [Fact]
    public async Task Open_KeepsThePreviewWhenSomeoneDeclines()
    {
        var session = new PreviewSession();
        var preview = session.Begin(@"C:\preview\a.exe", PreviewNavigationSource.ExplorerOpen);
        bool closed = false;
        string? status = null;

        Assert.False(await RunOpenAsync(session, preview.Path, _ => Task.FromResult(false), () => closed = true, text => status = text));

        Assert.False(closed);
        Assert.Null(status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_DoesNotDisturbTheFileThatIsShownMeanwhile(bool succeeds)
    {
        var session = new PreviewSession();
        var preview = session.Begin(@"C:\preview\a.docx", PreviewNavigationSource.ExplorerOpen);
        var starting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool closed = false;
        string? status = null;
        Task<bool> opening = RunOpenAsync(session, preview.Path, _ => starting.Task, () => closed = true, text => status = text);

        // The same file counts as another preview after it was opened again.
        session.Begin(preview.Path, PreviewNavigationSource.WindowNavigation);
        if (succeeds)
            starting.SetResult(true);
        else
            starting.SetException(new FileNotFoundException());

        Assert.Equal(succeeds, await opening);
        Assert.False(closed);
        Assert.Null(status);
    }

    [Fact]
    public async Task Open_TellsAboutAFailureAndStaysOpen()
    {
        var session = new PreviewSession();
        var preview = session.Begin(@"C:\preview\a.docx", PreviewNavigationSource.ExplorerOpen);
        bool closed = false;
        string? status = null;

        Assert.False(await RunOpenAsync(
            session, preview.Path, _ => Task.FromException<bool>(new FileNotFoundException()), () => closed = true, text => status = text));

        Assert.False(closed);
        Assert.Equal("failed", status);
    }

    [Fact]
    public async Task Open_CanLeaveThePreviewOpen()
    {
        var session = new PreviewSession();
        var preview = session.Begin(@"C:\preview\entry.jpg", PreviewNavigationSource.WindowNavigation);

        Assert.True(await PreviewFileActionWorkflow.OpenAsync(
            session, preview.Path, _ => Task.FromResult(true), leave: null, _ => { }, "failed", _ => { }));
        Assert.True(session.IsCurrent(preview));
    }

    [Fact]
    public async Task Copy_IsRejectedWhenNoPathIsCommittedOrPreviewIsPending()
    {
        var session = new PreviewSession();
        bool clipboardWritten = false;

        Assert.False(await RunCopyAsync(session, _ => true, (_, _) => Task.FromResult("file"), _ => clipboardWritten = true));

        session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen);
        Assert.False(await RunCopyAsync(session, _ => true, (_, _) => Task.FromResult("file"), _ => clipboardWritten = true));
        Assert.False(clipboardWritten);
    }

    [Fact]
    public async Task Copy_IgnoresCompletionAfterPreviewSwitchOrSamePathReopen()
    {
        var session = new PreviewSession();
        var first = session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath(first.Path);

        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? clipboard = null;
        string? status = null;
        int refreshes = 0;

        Task<bool> copyTask = PreviewFileActionWorkflow.CopyAsync(
            session,
            _ => true,
            (_, _) => pending.Task,
            path => path,
            value => clipboard = value,
            text => status = text,
            _ => refreshes++,
            "file-copied",
            "path-copied",
            _ => { });

        // Switching to another file invalidates the in-flight copy.
        var second = session.Begin(@"C:\preview\b.png", PreviewNavigationSource.WindowNavigation);
        session.CommitPath(second.Path);
        pending.SetResult("payload-a");

        Assert.False(await copyTask);
        Assert.Null(clipboard);
        Assert.Null(status);
        Assert.Equal(0, refreshes);

        // Reopening the same path must also invalidate an in-flight copy from the earlier generation.
        var pendingReopen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> copySecondTask = PreviewFileActionWorkflow.CopyAsync(
            session,
            _ => true,
            (_, _) => pendingReopen.Task,
            path => path,
            value => clipboard = value,
            text => status = text,
            _ => refreshes++,
            "file-copied",
            "path-copied",
            _ => { });

        var reopened = session.Begin(@"C:\preview\b.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath(reopened.Path);
        pendingReopen.SetResult("payload-b-stale");

        Assert.False(await copySecondTask);
        Assert.Null(clipboard);
        Assert.Null(status);
        Assert.Equal(0, refreshes);
    }

    [Fact]
    public async Task Copy_IgnoresCompletionAfterPreviewClose()
    {
        var session = new PreviewSession();
        var first = session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath(first.Path);

        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? clipboard = null;

        Task<bool> copyTask = RunCopyAsync(session, _ => true, (_, _) => pending.Task, value => clipboard = value);
        session.BeginClose();
        session.Clear();
        pending.SetResult("payload-a");

        Assert.False(await copyTask);
        Assert.Null(clipboard);
    }

    [Fact]
    public async Task Copy_CancellationExitsCleanlyWithoutErrorCallback()
    {
        var session = new PreviewSession();
        var first = session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath(first.Path);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? loggedError = null;
        string? clipboard = null;

        Task<bool> copyTask = PreviewFileActionWorkflow.CopyAsync(
            session,
            _ => true,
            async (_, token) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "unreachable";
            },
            path => path,
            value => clipboard = value,
            _ => { },
            _ => { },
            "file-copied",
            "path-copied",
            ex => loggedError = ex);

        await started.Task;
        session.BeginClose();

        Assert.False(await copyTask);
        Assert.Null(loggedError);
        Assert.Null(clipboard);
    }

    [Theory]
    [InlineData(true, "file-copied", "file:C:\\preview\\item.png")]
    [InlineData(false, "path-copied", "C:\\preview\\item.png")]
    public async Task Copy_SucceedsForCommittedFileOrDirectoryAndRefreshesFilmstrip(
        bool fileExists,
        string expectedStatus,
        string expectedPayload)
    {
        var session = new PreviewSession();
        var snapshot = session.Begin(@"C:\preview\item.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath(snapshot.Path);

        string? clipboard = null;
        string? status = null;
        PreviewSessionSnapshot? refreshed = null;

        bool ok = await PreviewFileActionWorkflow.CopyAsync(
            session,
            _ => fileExists,
            (path, _) => Task.FromResult("file:" + path),
            path => path,
            value => clipboard = value,
            text => status = text,
            s => refreshed = s,
            "file-copied",
            "path-copied",
            _ => { });

        Assert.True(ok);
        Assert.Equal(expectedPayload, clipboard);
        Assert.Equal(expectedStatus, status);
        Assert.Equal(snapshot, refreshed);
    }

    [Fact]
    public async Task Delete_DoesNotConfirmWhenPendingOrMissing()
    {
        var session = new PreviewSession();
        int confirms = 0;

        session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen);
        Assert.False(await PreviewFileActionWorkflow.DeleteAsync(
            session,
            _ => true,
            (_, _) => { confirms++; return Task.FromResult(true); },
            _ => null,
            _ => { },
            _ => { },
            _ => { },
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            "deleted",
            "failed",
            _ => { }));

        session.CommitPath(@"C:\preview\a.png");
        Assert.False(await PreviewFileActionWorkflow.DeleteAsync(
            session,
            _ => false,
            (_, _) => { confirms++; return Task.FromResult(true); },
            _ => null,
            _ => { },
            _ => { },
            _ => { },
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            "deleted",
            "failed",
            _ => { }));

        Assert.Equal(0, confirms);
    }

    [Fact]
    public async Task Delete_DeclinedConfirmationDoesNotDelete()
    {
        var session = new PreviewSession();
        var snapshot = session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath(snapshot.Path);

        bool deleted = false;
        bool ok = await PreviewFileActionWorkflow.DeleteAsync(
            session,
            _ => true,
            (_, _) => Task.FromResult(false),
            _ => null,
            _ => deleted = true,
            _ => { },
            _ => { },
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            "deleted",
            "failed",
            _ => { });

        Assert.False(ok);
        Assert.False(deleted);
    }

    [Fact]
    public async Task Delete_DoesNotDeleteWhenPreviewSwitchesReopensOrClosesDuringConfirmation()
    {
        foreach (string mode in new[] { "switch", "reopen", "close" })
        {
            var session = new PreviewSession();
            var first = session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen);
            session.CommitPath(first.Path);

            var confirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool deleted = false;
            string? status = null;
            int closes = 0;

            Task<bool> deleteTask = PreviewFileActionWorkflow.DeleteAsync(
                session,
                _ => true,
                (_, _) => confirm.Task,
                _ => null,
                _ => deleted = true,
                _ => { },
                text => status = text,
                _ => Task.CompletedTask,
                () => { closes++; return Task.CompletedTask; },
                "deleted",
                "failed",
                _ => { });

            switch (mode)
            {
                case "switch":
                    session.CommitPath(session.Begin(@"C:\preview\b.png", PreviewNavigationSource.WindowNavigation).Path);
                    break;
                case "reopen":
                    session.CommitPath(session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen).Path);
                    break;
                case "close":
                    session.BeginClose();
                    session.Clear();
                    break;
            }

            confirm.SetResult(true);
            Assert.False(await deleteTask);
            Assert.False(deleted);
            Assert.Null(status);
            Assert.Equal(0, closes);
        }
    }

    [Fact]
    public async Task Delete_StopsBeforeNavigationIfSessionChangesDuringDelete()
    {
        var session = new PreviewSession();
        var first = session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath(first.Path);

        bool removed = false;
        string? status = null;
        string? previewed = null;
        int closes = 0;

        bool ok = await PreviewFileActionWorkflow.DeleteAsync(
            session,
            _ => true,
            (_, _) => Task.FromResult(true),
            _ => @"C:\preview\b.png",
            _ => session.Begin(@"C:\preview\c.png", PreviewNavigationSource.ExplorerSwitch),
            _ => removed = true,
            text => status = text,
            next => { previewed = next; return Task.CompletedTask; },
            () => { closes++; return Task.CompletedTask; },
            "deleted",
            "failed",
            _ => { });

        Assert.False(ok);
        Assert.False(removed);
        Assert.Null(status);
        Assert.Null(previewed);
        Assert.Equal(0, closes);
    }

    [Fact]
    public async Task Delete_SucceedsAndPreviewsNextExistingFileOrClosesWhenMissing()
    {
        var session = new PreviewSession();
        session.CommitPath(session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen).Path);

        var removed = new List<string>();
        string? status = null;
        string? previewed = null;
        int closes = 0;

        bool okWithNext = await PreviewFileActionWorkflow.DeleteAsync(
            session,
            path => path is @"C:\preview\a.png" or @"C:\preview\b.png",
            (_, _) => Task.FromResult(true),
            _ => @"C:\preview\b.png",
            _ => { },
            removed.Add,
            text => status = text,
            next => { previewed = next; return Task.CompletedTask; },
            () => { closes++; return Task.CompletedTask; },
            "deleted",
            "failed",
            _ => { });

        Assert.True(okWithNext);
        Assert.Equal([@"C:\preview\a.png"], removed);
        Assert.Equal("deleted", status);
        Assert.Equal(@"C:\preview\b.png", previewed);
        Assert.Equal(0, closes);

        session.CommitPath(session.Begin(@"C:\preview\b.png", PreviewNavigationSource.WindowNavigation).Path);
        previewed = null;

        bool okWithoutNext = await PreviewFileActionWorkflow.DeleteAsync(
            session,
            path => path == @"C:\preview\b.png",
            (_, _) => Task.FromResult(true),
            _ => @"C:\preview\missing.png",
            _ => { },
            removed.Add,
            text => status = text,
            next => { previewed = next; return Task.CompletedTask; },
            () => { closes++; return Task.CompletedTask; },
            "deleted",
            "failed",
            _ => { });

        Assert.True(okWithoutNext);
        Assert.Equal([@"C:\preview\a.png", @"C:\preview\b.png"], removed);
        Assert.Null(previewed);
        Assert.Equal(1, closes);
    }

    [Fact]
    public async Task Delete_FailureReportsStatusOnlyWhenSessionRemainsCurrent()
    {
        var session = new PreviewSession();
        session.CommitPath(session.Begin(@"C:\preview\a.png", PreviewNavigationSource.ExplorerOpen).Path);

        string? status = null;
        Exception? logged = null;

        bool okCurrent = await PreviewFileActionWorkflow.DeleteAsync(
            session,
            _ => true,
            (_, _) => Task.FromResult(true),
            _ => null,
            _ => throw new IOException("locked"),
            _ => { },
            text => status = text,
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            "deleted",
            "failed",
            ex => logged = ex);

        Assert.False(okCurrent);
        Assert.IsType<IOException>(logged);
        Assert.Equal("failed", status);

        status = null;
        logged = null;
        bool okStale = await PreviewFileActionWorkflow.DeleteAsync(
            session,
            _ => true,
            (_, _) => Task.FromResult(true),
            _ => null,
            _ =>
            {
                session.Begin(@"C:\preview\b.png", PreviewNavigationSource.ExplorerSwitch);
                throw new IOException("locked");
            },
            _ => { },
            text => status = text,
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            "deleted",
            "failed",
            ex => logged = ex);

        Assert.False(okStale);
        Assert.IsType<IOException>(logged);
        Assert.Null(status);
    }

    private static Task<bool> RunCopyAsync(
        PreviewSession session,
        Func<string, bool> fileExists,
        Func<string, CancellationToken, Task<string>> prepareFile,
        Action<string> setClipboard)
        => PreviewFileActionWorkflow.CopyAsync(
            session,
            fileExists,
            prepareFile,
            path => path,
            setClipboard,
            _ => { },
            _ => { },
            "file-copied",
            "path-copied",
            _ => { });
}
