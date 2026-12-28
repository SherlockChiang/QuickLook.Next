using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Indices of the items on screen, and of all items the list keeps ready around them.</summary>
internal readonly record struct FilmstripRange(int First, int Last, int ReadyFirst, int ReadyLast)
{
    public static FilmstripRange None { get; } = new(-1, -1, -1, -1);
}

internal interface IFilmstripThumbnails
{
    FilmstripRange Range { get; }

    /// <summary>Whether the picture on screen already gave the item a thumbnail.</summary>
    bool HasPreviewThumbnail(string path);

    /// <summary>Shows a thumbnail that is in memory or kept by Windows. False if there is none.</summary>
    Task<bool> TryShowStoredAsync(ThumbnailFileSnapshot file, CancellationToken token);

    /// <summary>Decodes the image, which takes time. False if it has no thumbnail.</summary>
    Task<bool> TryMakeAsync(ThumbnailFileSnapshot file, CancellationToken token);
}

/// <summary>
/// UI dispatcher only. Fills the filmstrip where it is on screen, then around the preview and where it
/// can scroll next, one image at a time. All stored thumbnails come before the first one that is made.
/// </summary>
internal sealed class FilmstripThumbnailLoader(
    IFilmstripThumbnails strip, Func<string, ThumbnailFileSnapshot>? read = null)
{
    public const int NearbyRadius = 20;
    private const int BatchSize = 12;

    private enum State { Unknown, NotStored, Done }

    private sealed class Entry(string path)
    {
        public string Path { get; } = path;
        public State State { get; set; }
        public ThumbnailFileSnapshot File { get; set; }
    }

    private sealed class Load(List<Entry> entries, string preview, Func<bool> isCurrent, CancellationToken token)
    {
        public List<Entry> Entries { get; } = entries;
        public string Preview { get; } = preview;
        public CancellationToken Token { get; } = token;
        public bool Running { get; set; }
        public bool IsCurrent => !Token.IsCancellationRequested && isCurrent();
    }

    private Load? _load;

    /// <summary>Ends with the work that began last.</summary>
    internal Task Idle { get; private set; } = Task.CompletedTask;

    public void Start(IEnumerable<string> paths, string preview, Func<bool> isCurrent, CancellationToken token)
    {
        _load = new Load(paths.Select(path => new Entry(path)).ToList(), preview, isCurrent, token);
        Continue();
    }

    public void Clear() => _load = null;

    public void Remove(string path) => _load?.Entries.RemoveAll(entry => Same(entry.Path, path));

    /// <summary>The strip has scrolled. Work in progress notices that by itself.</summary>
    public void Continue()
    {
        if (_load is { Running: false } load)
            Idle = RunAsync(load);
    }

    private async Task RunAsync(Load load)
    {
        load.Running = true;
        try
        {
            while (ReferenceEquals(load, _load) && load.IsCurrent)
            {
                if (Next(load, State.Unknown, BatchSize) is { Length: > 0 } batch)
                    await ShowStoredAsync(load, batch);
                else if (Next(load, State.NotStored, 1) is [var entry])
                {
                    entry.State = State.Done;
                    await strip.TryMakeAsync(entry.File, load.Token);
                }
                else
                    break;
            }
        }
        catch (OperationCanceledException) when (load.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "filmstrip thumbnails failed: " + ex.Message);
        }
        finally
        {
            load.Running = false;
        }
    }

    private async Task ShowStoredAsync(Load load, Entry[] batch)
    {
        // An image that fails is not tried again until the strip loads the next time.
        foreach (Entry entry in batch)
            entry.State = State.Done;
        var files = await ThumbnailFileSnapshots.ReadAsync(batch.Select(entry => entry.Path), load.Token, read);
        foreach (Entry entry in batch)
        {
            if (!ReferenceEquals(load, _load) || !load.IsCurrent)
                return;
            if (!files.TryGetValue(entry.Path, out ThumbnailFileSnapshot file) || !file.IsLocal
                || await strip.TryShowStoredAsync(file, load.Token))
                continue;
            entry.File = file;
            entry.State = State.NotStored;
        }
    }

    private Entry[] Next(Load load, State state, int count)
    {
        List<Entry> entries = load.Entries;
        int preview = Math.Max(0, entries.FindIndex(entry => Same(entry.Path, load.Preview)));
        // A hidden strip, or one that has not been laid out yet, has nothing on screen.
        FilmstripRange range = strip.Range;
        if (range.First < 0 || range.Last < range.First || range.Last >= entries.Count)
            range = new(preview, preview, preview, preview);
        int start = Math.Clamp(preview, range.First, range.Last);
        return entries
            .Select((entry, index) => (Entry: entry, Index: index))
            .Where(item => item.Entry.State == state
                && (Math.Abs(item.Index - preview) <= NearbyRadius
                    || (item.Index >= range.ReadyFirst && item.Index <= range.ReadyLast)))
            .OrderBy(item => state == State.NotStored && strip.HasPreviewThumbnail(item.Entry.Path))
            .ThenBy(item => Math.Max(0, Math.Max(range.First - item.Index, item.Index - range.Last)))
            .ThenBy(item => Math.Abs(item.Index - start))
            .Take(count)
            .Select(item => item.Entry)
            .ToArray();
    }

    private static bool Same(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
