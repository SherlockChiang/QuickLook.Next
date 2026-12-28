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
        var run = new Browser();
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
        await run.History.StepArchiveAsync(run.History.Neighbor(direction)!);
        Assert.Equal(["a.jpg", "root.zip"], run.Opened);
        Assert.Equal([direction > 0 ? "b.jpg" : "c.txt"], run.Steps);
        // This listing is only on the way.
        Assert.Equal(["root.zip"], run.PassedThrough);
        Assert.False(run.History.PassesThrough);
    }

    [Fact]
    public async Task Listing_comes_up_when_the_next_entry_cannot_be_opened()
    {
        var run = new Browser { EntryFails = true };
        await run.Child("a.jpg");
        await run.History.StepArchiveAsync(run.History.Neighbor(1)!);
        Assert.Equal(1, run.Revealed);
        Assert.False(run.History.PassesThrough);
        Assert.Equal("root.zip", run.Session.CurrentPath);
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
        Task first = run.History.StepArchiveAsync(run.History.Neighbor(1)!);
        Assert.True(run.History.PassesThrough);
        Assert.True(run.History.OwnsSteps);
        Assert.Null(run.History.Neighbor(1)?.File);
        run.Delay.SetResult();
        await first;
        Assert.Equal(["b.jpg"], run.Steps);
        Assert.False(run.History.OwnsSteps);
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
        var run = new Browser();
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
        Task first = run.History.StepArchiveAsync(run.History.Neighbor(1)!);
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
        public bool EntryFails { get; init; }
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

        public ListingLocation? Capture() => null;

        public Task OpenSelectedAsync()
        {
            var row = Restored[^1].Position.Selected!;
            Steps.Add(row);
            return !EntryFails && row == "a.jpg" ? Child("new-temporary.zip") : Task.CompletedTask;
        }
    }
}
