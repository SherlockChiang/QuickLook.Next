using Xunit;

namespace QuickLook.Next.App;

public sealed class ListingHistoryTests
{
    [Fact]
    public async Task Back_restores_filter_sort_mode_scroll_and_group_without_retaining_a_child_file()
    {
        var run = new Browser();
        run.Session.SetSelection(["root.zip", "other.zip"], partial: true);
        await run.Child("a.jpg");
        Assert.True(run.History.CanGoBack);
        Assert.True(run.History.CanStep);
        Assert.Empty(run.Session.Selection);
        await run.History.ReturnAsync();
        Assert.Equal("root.zip", run.Session.CurrentPath);
        Assert.Equal(Browser.Location, Assert.Single(run.Restored));
        Assert.True(run.Session.PartialSelection);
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
        public static readonly ListingLocation Location = new(new("photos/", "jpg", "size", false, true, "a.jpg", 717), [], true);
        public PreviewSession Session { get; } = new();
        public ListingHistory History { get; }
        public bool InSubdirectory { get; set; }
        public bool Temporary { get; set; }
        public TaskCompletionSource? Delay { get; set; }
        public List<ListingLocation> Restored { get; } = [];
        public List<string> Opened { get; } = [];
        public List<int> Steps { get; } = [];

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
            if (Session.IsCurrent(snapshot))
                Session.CommitPath(path);
        }

        public void Up() => InSubdirectory = false;
        public void Restore(ListingLocation location) => Restored.Add(location);

        public Task OpenSelectedAsync(int direction)
        {
            Steps.Add(direction);
            return direction == 0 ? Child("new-temporary.zip") : Task.CompletedTask;
        }
    }
}
