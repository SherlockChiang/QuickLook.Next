using Xunit;

namespace QuickLook.Next.App;

public sealed class SelectionSlideshowTests
{
    [Fact]
    public async Task Only_local_nonempty_images_are_shown_in_selection_order_across_snapshot_batches()
    {
        string[] files = ["a.png", "x.pdf", "video.mp4", "online.jpg", "empty.png",
            .. Enumerable.Range(0, 70).Select(i => $"{i}.JPG"), "z.gif"];
        Assert.True(SelectionSlideshow.CanOffer(files, "a.png"));
        Assert.False(SelectionSlideshow.CanOffer(files, "x.pdf"));
        Assert.False(SelectionSlideshow.CanOffer(["a.png", "video.mp4"], "a.png"));
        var slides = await SelectionSlideshow.LocalImagesAsync(files, default,
            path => new(path, 0, path == "empty.png" ? 0 : 1, path != "online.jpg"));
        Assert.Equal(72, slides.Count);
        Assert.Equal("a.png", slides[0]);
        Assert.Equal("69.JPG", slides[^2]);
        Assert.Equal("z.gif", slides[^1]);
    }

    [Fact]
    public void Cannot_start_on_a_replaced_selection_or_a_single_local_image()
    {
        var run = new Show();
        var saved = run.Session.Selection;
        Assert.False(run.Player.Start(saved, ["b.jpg"]));
        run.Session.SetSelection(["b.jpg", "c.gif"]);
        Assert.False(run.Player.Start(saved, ["b.jpg", "c.gif"]));
        Assert.Empty(run.Timers);
    }

    [Fact]
    public async Task Paused_steps_wrap_and_do_not_restart_the_clock()
    {
        var run = new Show();
        run.Start();
        Assert.Equal(2, run.Player.Number);
        Assert.Equal(5, run.Player.Seconds);
        run.Player.TogglePause();
        Assert.True(run.Timers[0].Token.IsCancellationRequested);
        await run.Player.StepAsync(1);
        await run.Player.StepAsync(1);
        await run.Player.StepAsync(-1);
        Assert.Equal(["c.gif", "a.png", "c.gif"], run.Opened);
        Assert.Single(run.Timers);
        Assert.True(run.Player.Paused);
        run.Player.TogglePause();
        Assert.Equal(2, run.Timers.Count);
        Assert.Equal(3, run.Player.Number);
        Assert.Equal(4, run.Session.Selection.Length);
    }

    [Fact]
    public void Changing_speed_and_stopping_invalidates_even_late_clock_callbacks()
    {
        var run = new Show();
        run.Start();
        run.Player.CycleInterval();
        Assert.Equal(10, run.Player.Seconds);
        run.Player.CycleInterval();
        Assert.Equal(3, run.Player.Seconds);
        Assert.True(run.Player.Stop());
        Assert.False(run.Player.Stop());
        run.Start();
        foreach (var timer in run.Timers.Take(3))
        {
            Assert.True(timer.Token.IsCancellationRequested);
            timer.Finish.SetResult();
        }
        Assert.Empty(run.Opened);
        Assert.True(run.Player.Active);
    }

    [Fact]
    public async Task No_overlapping_opens_and_no_late_timer_when_stopped_during_load()
    {
        var run = new Show { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        run.Start();
        Task moving = run.Player.StepAsync(1);
        Assert.True(run.Player.Moving);
        await run.Player.StepAsync(-1);
        Assert.Single(run.Opened);
        Assert.Single(run.Timers);
        run.Player.Stop();
        run.Hold.SetResult();
        await moving;
        Assert.False(run.Player.Active);
        Assert.Single(run.Timers);
    }

    [Fact]
    public async Task A_new_delay_starts_only_after_the_open_completes()
    {
        var run = new Show { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        run.Start();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Player.Changed += () =>
        {
            if (!run.Player.Moving)
                finished.TrySetResult();
        };
        run.Timers[0].Finish.SetResult();
        await run.FirstOpen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(run.Timers);
        run.Hold.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await run.SecondTimer.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, run.Timers.Count);
        Assert.Equal(["c.gif"], run.Opened);
    }

    [Fact]
    public async Task Invalid_entries_are_dropped_and_the_last_good_slide_is_restored_before_exit()
    {
        var run = new Show();
        run.Start();
        run.Broken.Add("c.gif");
        await run.Player.StepAsync(1);
        Assert.Equal(2, run.Player.Count);
        Assert.Equal("a.png", run.Session.CurrentPath);
        run.Broken.Add("b.jpg");
        await run.Player.StepAsync(-1);
        Assert.False(run.Player.Active);
        Assert.Equal(1, run.Exhausted);
        Assert.Equal(["c.gif", "a.png", "b.jpg", "a.png"], run.Opened);
    }

    [Fact]
    public async Task Explorer_or_a_drop_supersedes_the_show()
    {
        var run = new Show();
        run.Start();
        run.Session.SetSelection(["b.jpg", "z.jpg"]);
        await run.Player.StepAsync(1);
        Assert.Empty(run.Opened);
        Assert.False(run.Player.Active);
        run.Start();
        run.Session.Begin("z.jpg", PreviewNavigationSource.ExplorerSwitch);
        run.Player.OnLoading("z.jpg");
        Assert.False(run.Player.Active);
        Assert.True(run.Timers[^1].Token.IsCancellationRequested);
    }

    private sealed class Show
    {
        public PreviewSession Session { get; } = new();
        public List<string> Opened { get; } = [];
        public List<(CancellationToken Token, TaskCompletionSource Finish)> Timers { get; } = [];
        public HashSet<string> Broken { get; } = [];
        public TaskCompletionSource? Hold { get; init; }
        public TaskCompletionSource FirstOpen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondTimer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SelectionSlideshow Player { get; }
        public int Exhausted { get; private set; }

        public Show()
        {
            Session.SetSelection(["a.png", "info.pdf", "b.jpg", "c.gif"]);
            Session.CommitPath(Session.Begin("b.jpg", PreviewNavigationSource.ExplorerOpen).Path);
            Player = new SelectionSlideshow(Session, OpenAsync, () => !Broken.Contains(Session.ActivePath!), Delay);
            Player.Exhausted += () => Exhausted++;
        }

        public void Start()
            => Assert.True(Player.Start(Session.Selection, Session.Selection.Where(ShellNavigationController.IsImagePath).ToList()));

        private Task Delay(TimeSpan interval, CancellationToken token)
        {
            Assert.Equal(TimeSpan.FromSeconds(Player.Seconds), interval);
            var finish = new TaskCompletionSource();
            Timers.Add((token, finish));
            if (Timers.Count == 2)
                SecondTimer.TrySetResult();
            return finish.Task;
        }

        private async Task OpenAsync(string path)
        {
            Opened.Add(path);
            Session.Begin(path, PreviewNavigationSource.WindowNavigation);
            Player.OnLoading(path);
            FirstOpen.TrySetResult();
            if (Hold is not null)
                await Hold.Task;
            Session.CommitPath(path);
        }
    }
}
