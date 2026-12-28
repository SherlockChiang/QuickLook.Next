using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class FilmstripThumbnailLoaderTests
{
    private static readonly string[] Hundred = [.. Enumerable.Range(0, 100).Select(i => $"{i}.png")];

    [Fact]
    public async Task ImagesFarFromThePreviewGetThumbnailsOnceTheyScrollIn()
    {
        var strip = new Strip(Hundred) { Range = new(0, 7, 0, 15) };
        await strip.StartAsync("0.png");
        // The ones around the preview are there before the strip scrolls. Nothing else is read.
        Assert.Equal(Names(0..21), strip.Shown.Order(ByNumber));
        Assert.Equal(21, strip.Read.Count);

        strip.Range = new(60, 67, 52, 75);
        await strip.ContinueAsync();
        Assert.Equal(Names(60..68), strip.Shown.Skip(21).Take(8));
        Assert.Equal(Names(52..76), strip.Shown.Skip(21).Order(ByNumber));

        await strip.ContinueAsync();
        Assert.Equal(21 + 24, strip.Read.Count);
    }

    [Fact]
    public async Task EveryStoredThumbnailComesBeforeTheFirstDecodedOne()
    {
        var strip = new Strip(Hundred) { Range = new(3, 10, 0, 20), IsStored = path => path != "4.png" && path != "9.png" };
        strip.FromPreview.Add("5.png");
        strip.NotStored.Add("5.png");
        await strip.StartAsync("5.png");
        Assert.Equal(["4.png", "9.png", "5.png"], strip.Made);
        Assert.Equal(strip.Made, strip.Shown.TakeLast(3));
        Assert.Equal(26, strip.Shown.Count);
    }

    [Fact]
    public async Task ScrollingDuringADecodeMovesTheNextOneToTheScreen()
    {
        var strip = new Strip(Hundred) { Range = new(0, 7, 0, 15), IsStored = _ => false, Hold = new() };
        Task running = strip.StartAsync("0.png");
        await strip.Making.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["0.png"], strip.Made);
        strip.Range = new(80, 87, 72, 95);
        strip.Loader.Continue();
        Assert.Equal(["0.png"], strip.Made);
        strip.Hold.SetResult();
        await running;
        Assert.Equal(Names(80..88), strip.Made.Skip(1).Take(8));
        // What the user scrolled past was not decoded in between, but still belongs to the preview.
        Assert.Equal(1 + 24 + 20, strip.Made.Count);
    }

    [Fact]
    public async Task ReloadingOrLeavingTheStripEndsTheEarlierWork()
    {
        var strip = new Strip(Hundred) { IsStored = _ => false, Hold = new() };
        Task first = strip.StartAsync("0.png");
        await strip.Making.Task.WaitAsync(TimeSpan.FromSeconds(10));
        strip.Loader.Clear();
        strip.Hold.SetResult();
        await first;
        Assert.Single(strip.Made);

        await strip.StartAsync("50.png");
        Assert.Equal(1 + 41, strip.Made.Count);
        strip.Current = false;
        strip.Range = new(0, 7, 0, 15);
        await strip.ContinueAsync();
        Assert.Equal(1 + 41, strip.Made.Count);
    }

    [Fact]
    public async Task CancellationStopsTheRestQuietly()
    {
        using var left = new CancellationTokenSource();
        var strip = new Strip(Hundred) { IsStored = _ => false, Hold = new() };
        Task running = strip.StartAsync("0.png", left.Token);
        await strip.Making.Task.WaitAsync(TimeSpan.FromSeconds(10));
        left.Cancel();
        await running;
        await strip.ContinueAsync();
        Assert.Single(strip.Made);
        Assert.Empty(strip.Shown);
    }

    [Fact]
    public async Task AFailureIsNotRepeatedAndDoesNotKeepOthersFromLoading()
    {
        var strip = new Strip(Hundred) { IsStored = _ => false };
        strip.Broken.Add("0.png");
        await strip.StartAsync("0.png");
        Assert.Equal(["0.png"], strip.Made);
        await strip.ContinueAsync();
        Assert.Equal(Names(0..21), strip.Made);
        Assert.Equal(Names(1..21), strip.Shown);
    }

    [Fact]
    public async Task CloudFilesStayPlaceholdersAndRemovedOnesShiftTheRest()
    {
        var strip = new Strip(Hundred) { Range = new(0, 7, 0, 15) };
        strip.Cloud.Add("2.png");
        await strip.StartAsync("0.png");
        Assert.DoesNotContain("2.png", strip.Shown);
        Assert.Equal(20, strip.Shown.Count);

        strip.Loader.Remove("0.png");
        strip.Range = new(98, 98, 98, 98);
        await strip.ContinueAsync();
        // Another one is near the preview now, but the one on screen comes first.
        Assert.Equal(["99.png", "21.png"], strip.Shown.TakeLast(2));
        // The last index is gone with the removed file, so there is nothing on screen to load.
        strip.Range = new(99, 99, 99, 99);
        int shown = strip.Shown.Count;
        await strip.ContinueAsync();
        Assert.Equal(shown, strip.Shown.Count);
    }

    private static IEnumerable<string> Names(Range range) => Hundred[range];
    private static IComparer<string> ByNumber { get; } =
        Comparer<string>.Create((left, right) => Array.IndexOf(Hundred, left) - Array.IndexOf(Hundred, right));

    private sealed class Strip : IFilmstripThumbnails
    {
        private readonly string[] _paths;

        public Strip(string[] paths)
        {
            _paths = paths;
            Loader = new FilmstripThumbnailLoader(this, path =>
            {
                Read.Add(path);
                return new(path, 0, 1, !Cloud.Contains(path));
            });
        }

        public FilmstripThumbnailLoader Loader { get; }
        public FilmstripRange Range { get; set; } = FilmstripRange.None;
        public Func<string, bool> IsStored { get; init; } = _ => true;
        public bool Current { get; set; } = true;
        public HashSet<string> NotStored { get; } = [];
        public HashSet<string> FromPreview { get; } = [];
        public HashSet<string> Broken { get; } = [];
        public HashSet<string> Cloud { get; } = [];
        public List<string> Read { get; } = [];
        public List<string> Shown { get; } = [];
        public List<string> Made { get; } = [];
        public TaskCompletionSource? Hold { get; init; }
        public TaskCompletionSource Making { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(string preview, CancellationToken token = default)
        {
            Loader.Start(_paths, preview, () => Current, token);
            return Loader.Idle.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public Task ContinueAsync()
        {
            Loader.Continue();
            return Loader.Idle.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public bool HasPreviewThumbnail(string path) => FromPreview.Contains(path);

        public Task<bool> TryShowStoredAsync(ThumbnailFileSnapshot file, CancellationToken token)
        {
            bool stored = IsStored(file.Path) && !NotStored.Contains(file.Path);
            if (stored)
                Shown.Add(file.Path);
            return Task.FromResult(stored);
        }

        public async Task<bool> TryMakeAsync(ThumbnailFileSnapshot file, CancellationToken token)
        {
            Made.Add(file.Path);
            Making.TrySetResult();
            if (Broken.Contains(file.Path))
                throw new IOException("in use");
            if (Hold is not null)
                await Hold.Task.WaitAsync(token);
            Shown.Add(file.Path);
            return true;
        }
    }
}
