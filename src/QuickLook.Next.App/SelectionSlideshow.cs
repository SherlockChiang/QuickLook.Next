using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>A snapshot of the local images in one Explorer selection. All transitions run on the UI thread.</summary>
internal sealed class SelectionSlideshow(
    PreviewSession session,
    Func<string, Task> open,
    Func<bool> imageReady,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private string[]? _selection;
    private List<string> _slides = [];
    private string? _expected;
    private CancellationTokenSource? _timer;
    private int _run;
    private int _index;

    public event Action? Changed;
    public event Action? Exhausted;
    public bool Active => _selection is not null;
    public bool Paused { get; private set; }
    public bool Moving { get; private set; }
    public int Seconds { get; private set; } = 5;
    public int Number => _index + 1;
    public int Count => _slides.Count;

    public static bool CanOffer(string[] selection, string? current)
        => ShellNavigationController.IsImagePath(current)
            && selection.Count(ShellNavigationController.IsImagePath) >= 2;

    public static async Task<List<string>> LocalImagesAsync(
        string[] selection, CancellationToken token, Func<string, ThumbnailFileSnapshot>? read = null)
    {
        var images = new List<string>();
        foreach (string[] batch in selection.Where(ShellNavigationController.IsImagePath).Chunk(ThumbnailFileSnapshots.MaxBatchSize))
        {
            var snapshots = await ThumbnailFileSnapshots.ReadAsync(batch, token, read).ConfigureAwait(false);
            foreach (string path in batch)
                if (snapshots.TryGetValue(path, out var file) && file.IsLocal && file.Length > 0)
                    images.Add(path);
        }
        return images;
    }

    public bool Start(string[] selection, List<string> images)
    {
        if (Active || !ReferenceEquals(selection, session.Selection) || images.Count < 2
            || !session.TryBeginFileAction(out var snapshot) || !imageReady())
            return false;
        int index = images.FindIndex(path => Same(path, snapshot.Path));
        if (index < 0)
            return false;
        _run++;
        _selection = selection;
        _slides = [.. images];
        _index = index;
        Paused = Moving = false;
        Update();
        return true;
    }

    public bool Stop()
    {
        if (!Active)
            return false;
        _run++;
        _selection = null;
        _expected = null;
        _slides = [];
        Paused = Moving = false;
        Update();
        return true;
    }

    // Only an open initiated by this player belongs to the show. Reload, drop and Explorer take over.
    public void OnLoading(string path)
    {
        if (Active && (!ReferenceEquals(_selection, session.Selection) || !Same(path, _expected)
            || session.Source != PreviewNavigationSource.WindowNavigation))
            Stop();
        _expected = null;
    }

    public void TogglePause()
    {
        if (!Active)
            return;
        Paused = !Paused;
        Update();
    }

    public void CycleInterval()
    {
        Seconds = Seconds switch { 3 => 5, 5 => 10, _ => 3 };
        Update();
    }

    public async Task StepAsync(int direction)
    {
        if (!Active || Moving || direction == 0)
            return;
        int run = _run;
        Moving = true;
        Update();
        try
        {
            // Remove failed entries for this run. If only the original is left, restore it before exiting.
            int next = (_index + Math.Sign(direction) + Count) % Count;
            while (Count > 0)
            {
                if (!ReferenceEquals(_selection, session.Selection))
                {
                    Stop();
                    return;
                }
                string path = _slides[next];
                _expected = path;
                await open(path);
                if (run != _run)
                    return;
                _expected = null;
                if (!ReferenceEquals(_selection, session.Selection) || !Same(session.ActivePath, path))
                {
                    Stop();
                    return;
                }
                if (session.TryBeginFileAction(out _) && session.ErrorContext is null && imageReady())
                {
                    _index = next;
                    break;
                }
                _slides.RemoveAt(next);
                if (Count > 0)
                    next = (next + (direction < 0 ? -1 : 0) + Count) % Count;
            }
            if (Count < 2)
            {
                Stop();
                Exhausted?.Invoke();
            }
        }
        catch (Exception ex)
        {
            if (run == _run)
            {
                Stop();
                DiagLog.Write("App", "slideshow navigation failed: " + ex.GetType().Name);
            }
        }
        finally
        {
            if (run == _run)
            {
                Moving = false;
                Update();
            }
        }
    }

    private void Update()
    {
        var previous = _timer;
        _timer = null;
        previous?.Cancel();
        Changed?.Invoke();
        if (Active && !Paused && !Moving && _timer is null)
        {
            _timer = new CancellationTokenSource();
            _ = AdvanceAfterDelayAsync(_timer);
        }
    }

    private async Task AdvanceAfterDelayAsync(CancellationTokenSource timer)
    {
        using (timer)
        {
            try
            {
                await (delay ?? Task.Delay)(TimeSpan.FromSeconds(Seconds), timer.Token);
                if (!ReferenceEquals(timer, _timer) || timer.IsCancellationRequested)
                    return;
                _timer = null;
                await StepAsync(1);
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested) { }
        }
    }

    private static bool Same(string? left, string? right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
