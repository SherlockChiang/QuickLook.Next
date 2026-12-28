using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed record ListingPosition(string Directory, string Filter, string Sort, bool Ascending,
    bool Grid, string? Selected, double Scroll);

internal sealed record ListingLocation(ListingPosition Position, ListingPosition[] Parents, bool ImageNeighbors);

internal interface IListingView
{
    bool InSubdirectory { get; }
    void Up();
    void Restore(ListingLocation location);
    Task OpenSelectedAsync(int direction);
}

/// <summary>Only keep navigation state. A return always opens a fresh listing through the normal preview pipeline.</summary>
internal sealed class ListingHistory(PreviewSession session, IListingView view,
    Func<string, IDisposable?, Task> open, Func<bool> temporary)
{
    private sealed record Frame(string? Path, ListingLocation Location, string[] Selection, bool Partial);

    private const int MaxDepth = 32;
    private readonly List<Frame> _parents = [];
    private int? _expectedGeneration;
    private int _epoch;
    private bool _returning;

    public event Action? Changed;
    public bool CanGoBack => view.InSubdirectory || _parents.Count != 0;
    public bool CanStep => _parents.Count != 0 && _parents[^1].Location.ImageNeighbors;

    public void Clear()
    {
        _epoch++;
        _expectedGeneration = null;
        _returning = false;
        _parents.Clear();
        Changed?.Invoke();
    }

    public void OnLoading()
    {
        if (_expectedGeneration != session.Generation || session.Source != PreviewNavigationSource.WindowNavigation)
            Clear();
        _expectedGeneration = null;
    }

    public Task OpenChildAsync(ListingLocation location, string path, IDisposable? entry)
    {
        if (!session.TryBeginFileAction(out var snapshot))
        {
            entry?.Dispose();
            return Task.CompletedTask;
        }
        // A temporary archive vanishes on close. Replay its logical row in the parent, never its temp path.
        var frame = new Frame(temporary() ? null : snapshot.Path, location, session.Selection, session.PartialSelection);
        if (_parents.Count == MaxDepth)
        {
            _parents.RemoveAt(0);
            while (_parents.Count > 0 && _parents[0].Path is null)
                _parents.RemoveAt(0);
        }
        if (frame.Path is not null || _parents.Count > 0)
            _parents.Add(frame);
        session.SetSelection([]);
        return NavigateAsync(path, entry);
    }

    private Task NavigateAsync(string path, IDisposable? entry)
    {
        _expectedGeneration = session.Generation + 1;
        var result = open(path, entry);
        _expectedGeneration = null;
        Changed?.Invoke();
        return result;
    }

    public async Task ReturnAsync(int direction = 0)
    {
        if (_returning || !CanGoBack)
            return;
        if (view.InSubdirectory)
        {
            view.Up();
            return;
        }
        int epoch = _epoch;
        _returning = true;
        try
        {
            int start = _parents.FindLastIndex(f => f.Path is not null);
            if (start < 0)
                return;
            Frame[] chain = _parents.Skip(start).ToArray();
            _parents.RemoveRange(start, chain.Length);
            var root = chain[0];
            session.SetSelection(root.Selection, root.Partial);
            int expected = session.Generation + 1;
            await NavigateAsync(root.Path!, null);
            for (int index = 0; index < chain.Length; index++)
            {
                if (epoch != _epoch || expected != session.Generation || session.ErrorContext is not null
                    || !session.TryBeginFileAction(out _))
                    return;
                view.Restore(chain[index].Location);
                Changed?.Invoke();
                if (index == chain.Length - 1 && direction == 0)
                    return;
                expected++;
                await view.OpenSelectedAsync(index == chain.Length - 1 ? direction : 0);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"listing return failed: {ex.HResult:X8}");
        }
        finally
        {
            if (epoch == _epoch)
            {
                _returning = false;
                Changed?.Invoke();
            }
        }
    }
}
