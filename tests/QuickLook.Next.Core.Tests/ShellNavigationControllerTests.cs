using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ShellNavigationControllerTests
{
    [Theory]
    [InlineData((int)ShellNeighborStatus.Found, "shell.png", false)]
    [InlineData((int)ShellNeighborStatus.None, null, false)]
    [InlineData((int)ShellNeighborStatus.Unavailable, "fallback.png", true)]
    public async Task OnlyUnavailableShellLookupUsesFilmstripFallback(int status, string? expected, bool sync)
    {
        var source = new Source(() => new((ShellNeighborStatus)status, "shell.png"));
        var coordinator = new PreviewCoordinator();
        coordinator.Session.CommitPath("origin.png");
        var navigation = CreateNavigation(coordinator, source);
        await navigation.NavigateAsync(1, imagesOnly: true);
        Assert.Equal(expected, source.Previewed);
        Assert.Equal(expected, source.Selected);
        Assert.Equal(sync ? expected : null, source.Synced);
        Assert.Equal((nint)10, navigation.TakeSourceFrame());
        Assert.Equal((nint)0, navigation.TakeSourceFrame());
    }

    [Theory]
    [InlineData((int)ShellNeighborStatus.Found, "shell.png")]
    [InlineData((int)ShellNeighborStatus.Unavailable, "fallback.png")]
    public async Task ExplorerCanReturnToTheFirstFileAfterItsSelectionFollowedThePreview(int status, string next)
    {
        var source = new Source(() => new((ShellNeighborStatus)status, "shell.png"));
        var coordinator = new PreviewCoordinator();
        var session = coordinator.Session;
        session.Begin("first.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("first.png");
        await CreateNavigation(coordinator, source).NavigateAsync(1, imagesOnly: true);
        Assert.Equal(next, source.Previewed);
        session.Begin(next, PreviewNavigationSource.WindowNavigation);
        session.CommitPath(next);

        Assert.True(session.ShouldAcceptExplorerSwitch("first.png", previewVisible: true));
        // A click that leaves the followed file selected is still not a switch.
        Assert.False(session.ShouldAcceptExplorerSwitch(next, previewVisible: true));
        session.CancelOperation();
    }

    [Fact]
    public async Task ExplorerSelectionLeftBehindByThePreviewIsNotASwitch()
    {
        var source = new Source(() => ShellNeighborResult.Unavailable);
        var coordinator = new PreviewCoordinator();
        var session = coordinator.Session;
        session.Begin("first.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("first.png");
        var navigation = CreateNavigation(coordinator, source);
        navigation.SetSource(0, 0); // No Shell view could follow this navigation.
        await navigation.NavigateAsync(1, imagesOnly: true);
        session.Begin("fallback.png", PreviewNavigationSource.WindowNavigation);
        session.CommitPath("fallback.png");

        Assert.False(session.ShouldAcceptExplorerSwitch("first.png", previewVisible: true));
        Assert.True(session.ShouldAcceptExplorerSwitch("other.png", previewVisible: true));
        session.CancelOperation();
    }

    [Fact]
    public async Task NavigationDuringLookupDropsLateShellResult()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var source = new Source(() =>
        {
            started.SetResult();
            resume.Wait(TimeSpan.FromSeconds(10));
            return new(ShellNeighborStatus.Found, "late.png");
        });
        var coordinator = new PreviewCoordinator();
        coordinator.Session.Begin("origin.png", PreviewNavigationSource.ExplorerOpen);
        var navigation = CreateNavigation(coordinator, source);
        Task lookup = navigation.NavigateAsync(1, imagesOnly: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        coordinator.Session.Begin("new.png", PreviewNavigationSource.ExplorerSwitch);
        resume.Set();
        await lookup;
        Assert.Null(source.Previewed);
        Assert.Null(source.Selected);
        Assert.Null(source.Synced);
        coordinator.Session.CancelOperation();
    }

    [Fact]
    public async Task Mixed_selection_does_not_change_Explorer_or_fall_back_to_the_folder()
    {
        var source = new Source(() => throw new InvalidOperationException("Unexpected Shell lookup"));
        var coordinator = new PreviewCoordinator();
        var session = coordinator.Session;
        session.SetSelection(["first.png", "report.pdf", "last.jpg"]);
        session.Begin("first.png", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("first.png");
        var navigation = CreateNavigation(coordinator, source);

        Assert.Null(await navigation.PeekImageAsync(1, default));
        Assert.Equal("last.jpg", await navigation.PeekImageAsync(-1, default));
        await navigation.NavigateAsync(1, imagesOnly: true);
        Assert.Equal("report.pdf", source.Previewed);
        await navigation.NavigateAsync(-1, imagesOnly: false);
        Assert.Equal("last.jpg", source.Previewed);
        await navigation.SelectImageAsync("elsewhere.png");
        Assert.Equal("last.jpg", source.Previewed);
        Assert.Null(source.Synced);
        Assert.Equal("first.png", session.ExplorerAnchorPath);
        session.CancelOperation();
    }

    [Theory]
    [InlineData("first.png", 1, "second.jpg")]
    [InlineData("second.jpg", 1, "third.png")]
    [InlineData("third.png", 1, "second.jpg")]
    [InlineData("first.png", -1, "third.png")]
    [InlineData("second.jpg", -1, "third.png")]
    public async Task Comparing_a_selection_skips_other_files_and_the_shown_image(string from, int delta, string expected)
    {
        var source = new Source(() => throw new InvalidOperationException("Unexpected Shell lookup"));
        var coordinator = new PreviewCoordinator();
        coordinator.Session.SetSelection(["first.png", "report.pdf", "second.jpg", "third.png"]);
        coordinator.Session.CommitPath("first.png");
        Assert.Equal(expected, await CreateNavigation(coordinator, source).FindOtherImageAsync(from, delta, default));
        Assert.Null(source.Previewed);
        Assert.Null(source.Synced);
    }

    [Fact]
    public async Task Comparing_two_selected_images_has_no_third_one()
    {
        var source = new Source(() => throw new InvalidOperationException("Unexpected Shell lookup"));
        var coordinator = new PreviewCoordinator();
        coordinator.Session.SetSelection(["first.png", "second.jpg"]);
        coordinator.Session.CommitPath("first.png");
        var navigation = CreateNavigation(coordinator, source);
        Assert.Equal("second.jpg", await navigation.FindOtherImageAsync("first.png", 1, default));
        Assert.Null(await navigation.FindOtherImageAsync("second.jpg", 1, default));
        Assert.Null(await navigation.FindOtherImageAsync("second.jpg", -1, default));
    }

    [Fact]
    public async Task Comparison_reconciles_a_changed_group_without_moving_the_left_preview_or_Explorer()
    {
        var source = new Source(() => throw new InvalidOperationException("Unexpected Shell lookup"));
        var coordinator = new PreviewCoordinator();
        var session = coordinator.Session;
        session.SetSelection(["a.png", "b.png", "c.png"]);
        session.CommitPath("a.png");
        var navigation = CreateNavigation(coordinator, source);
        string? right = await navigation.FindOtherImageAsync("a.png", 1, default);
        Assert.Equal("b.png", right);

        session.SetSelection(["c.png", "a.png", "B.PNG"]);
        Assert.Equal(right, navigation.ComparisonAfterSelectionChange(right));
        session.SetSelection(["c.png", "a.png", "note.txt"]);
        Assert.Equal("c.png", navigation.ComparisonAfterSelectionChange(right));
        Assert.Equal("c.png", await navigation.FindOtherImageAsync("b.png", 1, default));
        Assert.Equal("c.png", await navigation.FindOtherImageAsync("b.png", -1, default));
        session.SetSelection(["a.png", "note.txt"]);
        Assert.Null(navigation.ComparisonAfterSelectionChange("c.png"));
        session.SetSelection([]);
        Assert.Null(navigation.ComparisonAfterSelectionChange("c.png"));
        Assert.Equal("a.png", session.ActivePath);
        Assert.Null(source.Previewed);
        Assert.Null(source.Synced);
    }

    [Fact]
    public async Task Comparing_a_folder_follows_Explorer_and_steps_over_the_shown_image()
    {
        string[] folder = ["a.png", "b.png", "shown.png", "d.png"];
        var source = new Source(() => throw new InvalidOperationException("Only a preview moves the selection"))
        {
            Peek = (path, delta) =>
            {
                int next = Array.IndexOf(folder, path) + delta;
                return next >= 0 && next < folder.Length
                    ? new(ShellNeighborStatus.Found, folder[next])
                    : new(ShellNeighborStatus.None, null);
            },
        };
        var coordinator = new PreviewCoordinator();
        coordinator.Session.CommitPath("shown.png");
        var navigation = CreateNavigation(coordinator, source);
        Assert.Equal("d.png", await navigation.FindOtherImageAsync("shown.png", 1, default));
        Assert.Equal("b.png", await navigation.FindOtherImageAsync("d.png", -1, default));
        Assert.Equal("d.png", await navigation.FindOtherImageAsync("b.png", 1, default));
        Assert.Null(await navigation.FindOtherImageAsync("d.png", 1, default));
        Assert.Null(await navigation.FindOtherImageAsync("a.png", -1, default));
    }

    [Fact]
    public async Task A_partial_selection_with_one_usable_file_still_preserves_Explorer_selection()
    {
        var intent = NativeIntent.TryParse("OPEN\t<hwnd=1>\t<view=2>\tfile.png\t<partial>")!;
        Assert.Equal(SelectionCoverage.Partial, intent.Coverage);
        Assert.Equal(["file.png"], intent.Paths);
        var source = new Source(() => throw new InvalidOperationException("Unexpected Shell lookup"));
        var coordinator = new PreviewCoordinator();
        var session = coordinator.Session;
        session.SetSelection(intent.Paths, intent.Coverage);
        session.Begin("file.png", PreviewNavigationSource.ExplorerOpen);
        await CreateNavigation(coordinator, source).NavigateAsync(1, imagesOnly: false);
        Assert.Null(source.Previewed);
        Assert.Null(source.Synced);
        session.CancelOperation();
    }

    [Fact]
    public async Task The_arrows_leave_the_files_that_one_item_may_be()
    {
        var intent = NativeIntent.TryParse("OPEN\t<hwnd=1>\t<view=2>\t1.cr3\t1.jpg\t<one-of>")!;
        Assert.Equal(SelectionCoverage.OneOf, intent.Coverage);
        var answers = new Queue<ShellNeighborResult>(
        [
            new(ShellNeighborStatus.Found, "1.jpg") { Alternatives = ["1.cr3", "1.jpg"] },
            new(ShellNeighborStatus.Found, "2.cr3") { Alternatives = ["2.cr3", "2.jpg"] },
            new(ShellNeighborStatus.Found, "3.png"),
        ]);
        var source = new Source(answers.Dequeue)
        {
            Peek = (_, _) => new(ShellNeighborStatus.Found, "2.cr3") { Alternatives = ["2.cr3", "2.jpg"] },
        };
        var coordinator = new PreviewCoordinator();
        var session = coordinator.Session;
        session.SetSelection(intent.Paths, intent.Coverage);
        session.Begin("1.cr3", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("1.cr3");
        var navigation = CreateNavigation(coordinator, source);

        Assert.Equal("2.cr3", await navigation.PeekImageAsync(1, default));
        Assert.Equal("2.cr3", await navigation.FindOtherImageAsync("1.cr3", 1, default));
        foreach (var (file, group, coverage) in new[]
        {
            ("1.jpg", new[] { "1.cr3", "1.jpg" }, SelectionCoverage.OneOf),
            ("2.cr3", ["2.cr3", "2.jpg"], SelectionCoverage.OneOf),
            ("3.png", [], SelectionCoverage.Exact),
        })
        {
            await navigation.NavigateAsync(1, imagesOnly: true);
            Assert.Equal(file, source.Previewed);
            session.Begin(file, PreviewNavigationSource.WindowNavigation);
            session.CommitPath(file);
            Assert.Equal(group, session.Selection);
            Assert.Equal(coverage, session.Coverage);
        }
        // The native lookup has selected the item already.
        Assert.Null(source.Synced);
        session.CancelOperation();
    }

    [Fact]
    public async Task A_dialog_that_cannot_answer_leaves_the_uncertain_files_in_the_order_of_the_folder()
    {
        var source = new Source(() => ShellNeighborResult.Unavailable);
        var coordinator = new PreviewCoordinator();
        var session = coordinator.Session;
        session.SetSelection(["1.cr3", "1.jpg"], SelectionCoverage.OneOf);
        session.Begin("1.jpg", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("1.jpg");
        await CreateNavigation(coordinator, source).NavigateAsync(1, imagesOnly: true);
        Assert.Equal("fallback.png", source.Previewed);
        session.Begin("fallback.png", PreviewNavigationSource.WindowNavigation);
        Assert.Empty(session.Selection);
        Assert.Equal(SelectionCoverage.Exact, session.Coverage);
        session.CancelOperation();
    }

    [Fact]
    public async Task Selected_files_with_uncertain_names_still_belong_together()
    {
        var intent = NativeIntent.TryParse("OPEN\t<hwnd=1>\t<view=2>\ta.png\tb.cr3\tb.jpg\t<same-name>")!;
        Assert.Equal(SelectionCoverage.SameName, intent.Coverage);
        var source = new Source(() => throw new InvalidOperationException("Unexpected Shell lookup"));
        var coordinator = new PreviewCoordinator();
        var session = coordinator.Session;
        session.SetSelection(intent.Paths, intent.Coverage);
        session.CommitPath("b.jpg");
        await CreateNavigation(coordinator, source).NavigateAsync(1, imagesOnly: false);
        Assert.Equal("a.png", source.Previewed);
        // Once only one of the files is left, there is no doubt.
        session.SetSelection(["b.jpg"], SelectionCoverage.OneOf);
        Assert.Empty(session.Selection);
        Assert.Equal(SelectionCoverage.Exact, session.Coverage);
    }

    [Fact]
    public async Task ArchiveEntryBlocksArrowAndFilmstripNavigation()
    {
        var source = new Source(() => ShellNeighborResult.Unavailable);
        var coordinator = new PreviewCoordinator();
        coordinator.Session.CommitPath("extracted.png");
        coordinator.AdoptArchiveEntry(new MemoryStream());
        var navigation = CreateNavigation(coordinator, source);
        Assert.False(navigation.CanNavigate);
        await navigation.NavigateAsync(1, imagesOnly: true);
        await navigation.SelectImageAsync("fallback.png");
        Assert.Null(source.Previewed);
        Assert.Null(source.Synced);
        await coordinator.CloseCurrentAsync();
    }

    [Fact]
    public async Task SelectingCommittedPathWhileAnotherIsPendingStillSyncsAndPreviews()
    {
        var source = new Source(() => ShellNeighborResult.Unavailable);
        var coordinator = new PreviewCoordinator();
        coordinator.Session.CommitPath("committed.png");
        coordinator.Session.Begin("pending.png", PreviewNavigationSource.WindowNavigation);
        var navigation = CreateNavigation(coordinator, source);
        await navigation.SelectImageAsync("committed.png");
        Assert.Equal("committed.png", source.Previewed);
        Assert.Equal("committed.png", source.Selected);
        Assert.Equal("committed.png", source.Synced);
        coordinator.Session.CancelOperation();
    }

    [Theory]
    [InlineData((int)ShellNeighborStatus.Found, "peeked.png")]
    [InlineData((int)ShellNeighborStatus.None, null)]
    [InlineData((int)ShellNeighborStatus.Unavailable, "fallback.png")]
    public async Task PeekingAtTheNextImageNeverMovesTheSelectionOrThePreview(int status, string? expected)
    {
        var source = new Source(() => throw new InvalidOperationException("A peek must not navigate."))
        {
            Peeked = new((ShellNeighborStatus)status, status == (int)ShellNeighborStatus.Found ? "peeked.png" : null),
        };
        var coordinator = new PreviewCoordinator();
        coordinator.Session.CommitPath("origin.png");
        var navigation = CreateNavigation(coordinator, source);
        Assert.Equal(expected, await navigation.PeekImageAsync(1, CancellationToken.None));
        Assert.Null(source.Previewed);
        Assert.Null(source.Selected);
        Assert.Null(source.Synced);
    }

    [Fact]
    public async Task ArrowsAndTheFilmstripStayInTheListingThatOpenedTheImage()
    {
        var source = new Source(() => new(ShellNeighborStatus.Found, "shell.png"));
        var coordinator = new PreviewCoordinator();
        var session = coordinator.Session;
        session.Begin("folder", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("folder");
        var navigation = CreateNavigation(coordinator, source);
        ListingHistory history = null!;
        history = new(session, new NoListing(), (path, _) =>
        {
            session.Begin(path, PreviewNavigationSource.WindowNavigation);
            history.OnLoading();
            session.CommitPath(path);
            return Task.CompletedTask;
        }, () => false);
        navigation.Listing = history;
        Assert.True(navigation.CanBrowse);

        await history.OpenChildAsync(
            new(new("", "", "size", true, false, "b", 0), [], [new("c", "c.png", true), new("b", "b.png", true), new("a", "a.png", true)]),
            "b.png", null);
        Assert.Equal("a.png", await navigation.PeekImageAsync(1, CancellationToken.None));
        await navigation.NavigateAsync(1, imagesOnly: true);
        Assert.Equal("a.png", session.CurrentPath);
        Assert.Equal("a.png", source.Selected);
        await navigation.SelectImageAsync("c.png");
        Assert.Equal("c.png", session.CurrentPath);
        Assert.True(history.CanGoBack);
        Assert.Null(source.Previewed);
        Assert.Null(source.Synced);
        session.CancelOperation();
    }

    private sealed class NoListing : IListingView
    {
        public bool InSubdirectory => false;
        public void Up() { }
        public void Restore(ListingLocation location) { }
        public ListingLocation? Capture() => null;
        public Task OpenSelectedAsync() => Task.CompletedTask;
        public void Reveal() { }
    }

    private static ShellNavigationController CreateNavigation(PreviewCoordinator coordinator, Source source)
    {
        var navigation = new ShellNavigationController(coordinator, source, _ => null, source, () => 30, path =>
        {
            source.Previewed = path;
            return Task.CompletedTask;
        });
        navigation.SetSource(10, 20);
        return navigation;
    }

    private sealed class Source(Func<ShellNeighborResult> lookup) : IShellNavigation, IFilmstripNavigation
    {
        public string? Previewed { get; set; }
        public string? Selected { get; private set; }
        public string? Synced { get; private set; }
        public ShellNeighborResult Peeked { get; init; } = ShellNeighborResult.Unavailable;
        public Func<string, int, ShellNeighborResult>? Peek { get; init; }

        public ShellNeighborResult FindShellNeighbor(
            nint frame, nint view, nint preview, string path, int delta, string extensionFilter) => lookup();
        public ShellNeighborResult PeekShellNeighbor(
            nint frame, nint view, string path, int delta, string extensionFilter) => Peek?.Invoke(path, delta) ?? Peeked;
        public void SyncShellSelection(nint frame, nint view, nint preview, string path) => Synced = path;
        public string? GetRelativePath(string currentPath, int delta) => "fallback.png";
        public void SelectCurrent(string path) => Selected = path;
    }
}
