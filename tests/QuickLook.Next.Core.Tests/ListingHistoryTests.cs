using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ListingHistoryTests
{
    [Fact]
    public async Task Back_restores_filter_sort_mode_scroll_and_group_without_retaining_a_child_file()
    {
        var run = new Browser();
        run.Session.SetSelection(["root.zip", "other.zip"], SelectionCoverage.Partial);
        await run.Child("a.jpg");
        Assert.True(run.History.CanGoBack);
        Assert.True(run.History.OwnsSteps);
        Assert.Empty(run.Session.Selection);
        await run.History.ReturnAsync();
        Assert.Equal("root.zip", run.Session.CurrentPath);
        Assert.Equal(Browser.Location, Assert.Single(run.Restored));
        Assert.Equal(SelectionCoverage.Partial, run.Session.Coverage);
        Assert.Equal(["root.zip", "other.zip"], run.Session.Selection);
        Assert.False(run.History.CanGoBack);
        Assert.Empty(run.Steps);
    }

    [Fact]
    public async Task Mixed_listing_keeps_image_arrows_and_all_file_navigation_separate()
    {
        var run = new Browser();
        await run.Child("a.jpg");
        Assert.Equal("b.jpg", run.History.Neighbor(-1, imagesOnly: true)?.Row);
        Assert.Equal("c.txt", run.History.Neighbor(-1)?.Row);
        Assert.Null(run.History.Neighbor(0));
        Assert.Null((Browser.Location with { Entries = [new("a.jpg", null, true)] }).Neighbor(1, false));
    }

    [Fact]
    public async Task Forward_replays_the_logical_row_and_a_different_child_clears_it()
    {
        var run = new Browser { ReopensArchive = true };
        await run.Child("expired-temporary.zip");
        await run.History.ReturnAsync();
        Assert.True(run.History.CanGoForward);
        await run.History.ForwardAsync();
        Assert.Equal("new-temporary.zip", run.Session.CurrentPath);
        Assert.False(run.History.CanGoForward);
        await run.History.ReturnAsync();
        await run.Child("other.txt");
        Assert.False(run.History.CanGoForward);
    }

    [Fact]
    public async Task Directory_forward_restores_position_without_opening_a_file()
    {
        var run = new Browser();
        run.History.RememberDirectory(Browser.Location);
        await run.History.ForwardAsync();
        Assert.Equal(Browser.Location.Position, Assert.Single(run.Restored).Position);
        Assert.Empty(run.Opened);
        run.History.RememberDirectory(Browser.Location);
        run.Switch("other.zip");
        Assert.False(run.History.CanGoForward);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task Adjacent_image_is_chosen_only_from_the_reopened_listing(int direction)
    {
        var run = new Browser();
        await run.Child("a.jpg");
        await run.History.StepArchiveAsync(direction, imagesOnly: false);
        string next = direction > 0 ? "b.jpg" : "c.txt";
        Assert.Equal(["a.jpg", "root.zip", next], run.Opened);
        Assert.Equal([next], run.Steps);
        // This listing is only on the way.
        Assert.Equal(["root.zip"], run.PassedThrough);
        Assert.False(run.History.PassesThrough);
    }

    [Fact]
    public async Task Listing_comes_up_when_the_next_entry_cannot_be_opened()
    {
        var run = new Browser { Unreadable = ["a.jpg", "b.jpg", "c.txt"] };
        await run.Child("a.jpg");
        await run.History.StepArchiveAsync(1, imagesOnly: false);
        Assert.Equal(["b.jpg", "c.txt", "a.jpg"], run.Steps);
        // Only the last failure needs a notice.
        Assert.Equal(["a.jpg"], run.Notices);
        Assert.Equal(1, run.Revealed);
        Assert.False(run.History.PassesThrough);
        Assert.False(run.History.SkipsUnreadable);
        Assert.Equal("root.zip", run.Session.CurrentPath);
        Assert.False(run.History.CanGoBack);
    }

    [Theory]
    [InlineData(1, false, "b.jpg", "c.txt")]
    [InlineData(-1, false, "c.txt", "b.jpg")]
    [InlineData(1, true, "b.jpg", "a.jpg")]
    public async Task A_step_passes_over_an_entry_that_cannot_be_read(int direction, bool imagesOnly, string unreadable, string shown)
    {
        var run = new Browser { Unreadable = [unreadable] };
        await run.Child("a.jpg");
        await run.History.StepArchiveAsync(direction, imagesOnly);
        Assert.Equal([unreadable, shown], run.Steps);
        Assert.Equal(shown, run.Session.CurrentPath);
        Assert.Empty(run.Notices);
        Assert.Equal(0, run.Revealed);
        Assert.False(run.History.SkipsUnreadable);
        // The keys go on from there, and the way back leads to that entry.
        Assert.True(run.History.OwnsSteps);
        await run.History.ReturnAsync();
        Assert.Equal(shown, run.Restored[^1].Position.Selected);
    }

    [Fact]
    public async Task A_step_gives_up_after_a_few_unreadable_entries()
    {
        var entries = Enumerable.Range(0, 50).Select(i => new ListingEntry($"{i}.jpg", null, true)).ToArray();
        var run = new Browser { Unreadable = [.. entries.Skip(1).Select(entry => entry.Row)] };
        await run.History.OpenChildAsync(Browser.Location.At(entries[0]) with { Entries = entries }, "0.jpg", null);
        await run.History.StepArchiveAsync(1, imagesOnly: false);
        Assert.Equal(9, run.Steps.Count);
        Assert.Equal(["9.jpg"], run.Notices);
        Assert.Equal(1, run.Revealed);
    }

    [Fact]
    public async Task Another_preview_ends_the_search_for_a_readable_entry()
    {
        var run = new Browser { Unreadable = ["b.jpg"], SwitchOnFailure = true };
        await run.Child("a.jpg");
        await run.History.StepArchiveAsync(1, imagesOnly: false);
        Assert.Equal(["b.jpg"], run.Steps);
        Assert.Equal("unrelated.pdf", run.Session.CurrentPath);
        Assert.Equal(0, run.Revealed);
        Assert.False(run.History.CanGoBack);
    }

    [Fact]
    public async Task Files_of_a_folder_follow_each_other_without_the_listing()
    {
        var run = new Browser();
        var images = new[] { "c.jpg", "a.jpg", "b.jpg" }.Select(name => new ListingEntry(name, @"C:\dir\" + name, true)).ToArray();
        await run.History.OpenChildAsync(new(Browser.Location.Position, [], images), @"C:\dir\a.jpg", null);
        Assert.Equal(@"C:\dir\b.jpg", run.History.Neighbor(1)?.File);
        Assert.Equal(@"C:\dir\c.jpg", run.History.Neighbor(-1)?.File);

        await run.History.OpenSiblingAsync(run.History.Neighbor(1)?.File!);
        Assert.Equal(@"C:\dir\c.jpg", run.History.Neighbor(1)?.File);
        // An image that the filter hides stays within the folder too.
        await run.History.OpenSiblingAsync(@"C:\dir\hidden.jpg");
        Assert.Equal([@"C:\dir\a.jpg", @"C:\dir\b.jpg", @"C:\dir\hidden.jpg"], run.Opened);
        Assert.Empty(run.PassedThrough);

        await run.History.ReturnAsync();
        Assert.Equal("root.zip", run.Session.CurrentPath);
        Assert.Equal("b.jpg", Assert.Single(run.Restored).Position.Selected);
    }

    [Fact]
    public async Task Another_key_while_the_archive_reopens_stays_with_the_listing()
    {
        var run = new Browser();
        await run.Child("photo.jpg");
        run.Delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task first = run.History.StepArchiveAsync(1, imagesOnly: false);
        Assert.True(run.History.PassesThrough);
        Assert.True(run.History.OwnsSteps);
        Assert.Null(run.History.Neighbor(1)?.File);
        run.Delay.SetResult();
        await first;
        Assert.Equal(["b.jpg"], run.Steps);
        Assert.Equal("b.jpg", run.Session.CurrentPath);
    }

    [Fact]
    public async Task Directory_back_precedes_file_history()
    {
        var run = new Browser();
        await run.Child("sub.zip");
        run.InSubdirectory = true;
        await run.History.ReturnAsync();
        Assert.False(run.InSubdirectory);
        Assert.True(run.History.CanGoBack);
        Assert.Equal("sub.zip", run.Session.CurrentPath);
    }

    [Fact]
    public async Task Reopening_nested_archive_replays_parent_row_instead_of_expired_temp_path()
    {
        var run = new Browser { ReopensArchive = true };
        await run.Child("old-temporary.zip");
        run.Temporary = true;
        await run.Child("photo.jpg");
        run.Temporary = false;
        await run.History.ReturnAsync();
        Assert.Equal(["old-temporary.zip", "photo.jpg", "root.zip", "new-temporary.zip"], run.Opened);
        Assert.Equal(["root.zip"], run.PassedThrough);
        Assert.Equal(["a.jpg"], run.Steps);
        Assert.Equal(2, run.Restored.Count);
        Assert.True(run.History.CanGoBack);
    }

    [Fact]
    public async Task Stale_return_cannot_step_or_restore_over_a_replacement_preview()
    {
        var run = new Browser();
        await run.Child("photo.jpg");
        run.Delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task first = run.History.StepArchiveAsync(1, imagesOnly: false);
        await run.History.ReturnAsync();
        run.Switch("unrelated.pdf");
        run.Delay.SetResult();
        await first;
        Assert.False(run.History.CanGoBack);
        Assert.Empty(run.Steps);
        Assert.Empty(run.Restored);
        Assert.False(run.History.PassesThrough);
        Assert.Equal("unrelated.pdf", run.Session.CurrentPath);
    }

    [Fact]
    public async Task External_navigation_including_the_same_path_discards_the_stack()
    {
        var run = new Browser();
        await run.Child("a.jpg");
        run.Switch("a.jpg");
        await run.History.ReturnAsync();
        Assert.Empty(run.Restored);
        Assert.False(run.History.CanGoBack);
    }

    [Fact]
    public async Task Deep_navigation_is_bounded()
    {
        var run = new Browser();
        for (int i = 0; i < 50; i++)
            await run.Child($"folder{i}");
        for (int i = 0; i < 50; i++)
            await run.History.ReturnAsync();
        Assert.Equal(32, run.Restored.Count);
        Assert.False(run.History.CanGoBack);
    }

    [Fact]
    public async Task Folder_breadcrumb_jumps_once_and_keeps_each_forward_step()
    {
        var run = new Browser();
        run.Switch("root");
        foreach (var (name, child) in new[] { ("root", "one"), ("one", "two"), ("two", "three") })
            await run.History.OpenChildAsync(At(name, "", child), child, null);
        Assert.Equal(["root", "one", "two"], Names(run));
        await run.History.ReturnToAsync(new("root", 4, ""));
        Assert.Equal("three", run.Session.CurrentPath);
        await run.History.ReturnToAsync(run.History.Trail[0]);
        Assert.Equal(["one", "two", "three", "root"], run.Opened);
        Assert.Equal("one", run.Restored.Single().Position.Selected);
        Assert.Empty(run.History.Trail);
        foreach (string name in new[] { "one", "two", "three" })
        {
            await run.History.ForwardAsync();
            Assert.Equal(name, run.Session.CurrentPath);
        }
        Assert.False(run.History.CanGoForward);
    }

    [Fact]
    public async Task Breadcrumbs_lead_through_nested_archives_without_their_temporary_paths()
    {
        var run = new Browser { ReopensArchive = true };
        run.Switch("root");
        await run.History.OpenChildAsync(At("Project", "", "outer.zip"), "outer.zip", null);
        var outer = At("outer.zip", "docs/deep/", "a.jpg") with
        {
            Parents = [At("", "", "docs/").Position, At("", "docs/", "docs/deep/").Position with { Scroll = 40 }]
        };
        await run.History.OpenChildAsync(outer, "temporary-1.zip", null);
        run.Temporary = true;
        await run.History.OpenChildAsync(At("inner.zip", "", "b.jpg"), "temporary-2.jpg", null);
        Assert.Equal(["Project", "outer.zip", "docs", "deep", "inner.zip"], Names(run));

        // The archive on the disk opens again, at a directory above the one that was left.
        await run.History.ReturnToAsync(run.History.Trail[2]);
        Assert.Equal("outer.zip", run.Session.CurrentPath);
        var docs = Assert.Single(run.Restored);
        Assert.Equal(outer.Parents[1], docs.Position);
        Assert.Equal([outer.Parents[0]], docs.Parents);
        Assert.Equal(["Project"], Names(run));

        await run.History.ForwardAsync();
        Assert.Equal(outer.Position, run.Restored[^1].Position);
        Assert.Equal("outer.zip", run.Session.CurrentPath);
        await run.History.ForwardAsync();
        Assert.Equal("new-temporary.zip", run.Session.CurrentPath);
        Assert.Equal("b.jpg", run.Restored[^1].Position.Selected);
        await run.History.ForwardAsync();
        Assert.Equal("b.jpg", run.Session.CurrentPath);
        Assert.False(run.History.CanGoForward);
    }

    [Fact]
    public async Task Breadcrumb_leads_to_a_nested_archive_through_the_one_on_the_disk()
    {
        var run = new Browser { ReopensArchive = true };
        await run.History.OpenChildAsync(At("root.zip", "", "a.jpg"), "temporary-1.zip", null);
        run.Temporary = true;
        await run.History.OpenChildAsync(At("inner.zip", "photos/", "b.jpg"), "temporary-2.jpg", null);
        Assert.Equal(["root.zip", "inner.zip", "photos"], Names(run));
        await run.History.ReturnToAsync(run.History.Trail[1]);
        Assert.Equal("new-temporary.zip", run.Session.CurrentPath);
        Assert.Equal("", run.Restored[^1].Position.Directory);
        Assert.Equal(["root.zip"], run.PassedThrough);
        await run.History.ForwardAsync();
        Assert.Equal("photos/", run.Restored[^1].Position.Directory);
        Assert.Equal("new-temporary.zip", run.Session.CurrentPath);
    }

    [Fact]
    public async Task Physical_breadcrumb_can_leave_an_archive_subdirectory_and_restore_it_on_forward()
    {
        var run = new Browser();
        run.Switch("root");
        var folder = At("Root folder", "", "nested.zip");
        await run.History.OpenChildAsync(folder, "nested.zip", null);
        run.InSubdirectory = true;
        run.Shown = Browser.Location.WithoutEntries();
        await run.History.ReturnToAsync(run.History.Trail[0]);
        Assert.Equal("root", run.Session.CurrentPath);
        Assert.Equal(folder.Position, run.Restored.Single().Position);
        run.InSubdirectory = false;
        await run.History.ForwardAsync();
        Assert.Equal("nested.zip", run.Session.CurrentPath);
        Assert.Equal(run.Shown.Position, run.Restored[^1].Position);
    }

    private static string[] Names(Browser run) => [.. run.History.Trail.Select(crumb => crumb.Name)];

    private static ListingLocation At(string name, string directory, string selected)
        => new(new(directory, "", "name", true, false, selected, 0), [], [], name);

    private sealed class Browser : IListingView
    {
        public static readonly ListingLocation Location = new(
            new("photos/", "jpg", "size", false, true, "a.jpg", 717), [], [new("a.jpg", null, true), new("b.jpg", null, true), new("c.txt", null, false)]);
        public PreviewSession Session { get; } = new();
        public ListingHistory History { get; }
        public bool InSubdirectory { get; set; }
        public bool Temporary { get; set; }
        public TaskCompletionSource? Delay { get; set; }
        public List<ListingLocation> Restored { get; } = [];
        public List<string> Opened { get; } = [];
        public List<string> Steps { get; } = [];
        public List<string> PassedThrough { get; } = [];
        public string[] Unreadable { get; init; } = [];
        /// <summary>The row stands for an archive inside of the archive.</summary>
        public bool ReopensArchive { get; init; }
        public bool SwitchOnFailure { get; init; }
        public List<string> Notices { get; } = [];
        public int Revealed { get; private set; }

        public Browser()
        {
            History = new(Session, this, OpenAsync, () => Temporary);
            Switch("root.zip");
        }

        public void Switch(string path)
        {
            Session.Begin(path, PreviewNavigationSource.ExplorerSwitch);
            History.OnLoading();
            Session.CommitPath(path);
        }

        public Task Child(string path) => History.OpenChildAsync(Location, path, null);

        private async Task OpenAsync(string path, IDisposable? entry)
        {
            Opened.Add(path);
            var snapshot = Session.Begin(path, PreviewNavigationSource.WindowNavigation);
            History.OnLoading();
            if (Delay is not null)
                await Delay.Task;
            if (!Session.IsCurrent(snapshot))
                return;
            Session.CommitPath(path);
            if (History.PassesThrough)
                PassedThrough.Add(path);
        }

        public void Reveal() => Revealed++;
        public void Up() => InSubdirectory = false;
        public void Restore(ListingLocation location) => Restored.Add(location);

        public ListingLocation? Shown { get; set; }
        public ListingLocation? Capture() => Shown;

        public Task OpenSelectedAsync()
        {
            var location = Restored[^1];
            var row = location.Position.Selected!;
            Steps.Add(row);
            if (!Unreadable.Contains(row))
                return History.OpenChildAsync(location with { Entries = Location.Entries }, row == "a.jpg" && ReopensArchive ? "new-temporary.zip" : row, null);
            if (!History.SkipsUnreadable)
                Notices.Add(row);
            if (SwitchOnFailure)
                Switch("unrelated.pdf");
            return Task.CompletedTask;
        }
    }
}
