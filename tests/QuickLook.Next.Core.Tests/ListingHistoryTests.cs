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

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task Adjacent_image_is_chosen_only_from_the_reopened_listing(int direction)
    {
        var run = new Browser();
        await run.Child("a.jpg");
        await run.History.ReturnAsync(direction);
        Assert.Equal(["a.jpg", "root.zip"], run.Opened);
        Assert.Equal([direction], run.Steps);
        // This listing is only on the way.
        Assert.Equal(["root.zip"], run.PassedThrough);
        Assert.False(run.History.PassesThrough);
    }

    [Fact]
    public async Task Listing_comes_up_when_the_next_entry_cannot_be_opened()
    {
        var run = new Browser { EntryFails = true };
        await run.Child("a.jpg");
        await run.History.ReturnAsync(1);
        Assert.Equal(1, run.Revealed);
        Assert.False(run.History.PassesThrough);
        Assert.Equal("root.zip", run.Session.CurrentPath);
        Assert.False(run.History.CanGoBack);
    }

    [Fact]
    public async Task Files_of_a_folder_follow_each_other_without_the_listing()
    {
        var run = new Browser();
        var images = new[] { "c.jpg", "a.jpg", "b.jpg" }.Select(name => new ListingImage(name, @"C:\dir\" + name)).ToArray();
        await run.History.OpenChildAsync(new(Browser.Location.Position, [], images), @"C:\dir\a.jpg", null);
        Assert.Equal(@"C:\dir\b.jpg", run.History.Peek(1));
        Assert.Equal(@"C:\dir\c.jpg", run.History.Peek(-1));

        await run.History.OpenSiblingAsync(run.History.Peek(1)!);
        Assert.Equal(@"C:\dir\c.jpg", run.History.Peek(1));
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
        Task first = run.History.ReturnAsync(1);
        Assert.True(run.History.PassesThrough);
        Assert.True(run.History.OwnsSteps);
        Assert.Null(run.History.Peek(1));
        run.Delay.SetResult();
        await first;
        Assert.Equal([1], run.Steps);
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
        Assert.Equal([0], run.Steps);
        Assert.Equal(2, run.Restored.Count);
        Assert.True(run.History.CanGoBack);
    }

    [Fact]
    public async Task Stale_return_cannot_step_or_restore_over_a_replacement_preview()
    {
        var run = new Browser();
        await run.Child("photo.jpg");
        run.Delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task first = run.History.ReturnAsync(1);
        await run.History.ReturnAsync(-1);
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
            new("photos/", "jpg", "size", false, true, "a.jpg", 717), [], [new("a.jpg", null), new("b.jpg", null)]);
        public PreviewSession Session { get; } = new();
        public ListingHistory History { get; }
        public bool InSubdirectory { get; set; }
        public bool Temporary { get; set; }
        public TaskCompletionSource? Delay { get; set; }
        public List<ListingLocation> Restored { get; } = [];
        public List<string> Opened { get; } = [];
        public List<int> Steps { get; } = [];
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

        public Task OpenSelectedAsync(int direction)
        {
            Steps.Add(direction);
            return direction == 0 && !EntryFails ? Child("new-temporary.zip") : Task.CompletedTask;
        }
    }
}
