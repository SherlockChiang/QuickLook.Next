using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed record ListingPosition(string Directory, string Filter, string Sort, bool Ascending,
    bool Grid, string? Selected, double Scroll);

/// <param name="File">Null for an archive entry, which exists as a file only while it is shown.</param>
internal sealed record ListingImage(string Row, string? File);

/// <param name="Images">The images of that directory in the order shown, or none if no other image is there.</param>
internal sealed record ListingLocation(ListingPosition Position, ListingPosition[] Parents, ListingImage[] Images);

internal interface IListingView
{
    bool InSubdirectory { get; }
    void Up();
    void Restore(ListingLocation location);
    Task OpenSelectedAsync(int direction);

    /// <summary>Show a listing that was only opened on the way to one of its files.</summary>
    void Reveal();
}

/// <summary>Only keep navigation state. A return always opens a fresh listing through the normal preview pipeline.</summary>
internal sealed class ListingHistory(PreviewSession session, IListingView view,
    Func<string, IDisposable?, Task> open, Func<bool> temporary)
{
    private sealed record Frame(string? Path, ListingLocation Location, string[] Selection, SelectionCoverage Coverage);

    private const int MaxDepth = 32;
    private readonly List<Frame> _parents = [];
    private int? _expectedGeneration;
    private int _epoch;
    private bool _returning;

    public event Action? Changed;
    public bool CanGoBack => view.InSubdirectory || _parents.Count != 0;
    private bool CanStep => _parents.Count != 0 && _parents[^1].Location.Images.Length > 1;

    /// <summary>The arrows move within the listing, also while it is opened again for the next image.</summary>
    public bool OwnsSteps => _returning || CanStep;

    /// <summary>The listing that opens now is not the destination and stays out of sight.</summary>
    public bool PassesThrough { get; private set; }

    public void Clear()
    {
        _epoch++;
        _expectedGeneration = null;
        _returning = PassesThrough = false;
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
        var frame = new Frame(temporary() ? null : snapshot.Path, location, session.Selection, session.Coverage);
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

    /// <summary>The file an arrow key opens next, or null if it first has to come out of an archive.</summary>
    public string? Peek(int direction)
    {
        if (_returning || !CanStep || direction == 0)
            return null;
        var (position, _, images) = _parents[^1].Location;
        int index = Array.FindIndex(images, image => image.Row == position.Selected);
        return index < 0 ? null : images[(index + Math.Sign(direction) + images.Length) % images.Length].File;
    }

    /// <summary>Another file of the same folder. The way back stays and leads to this file.</summary>
    public Task OpenSiblingAsync(string path)
    {
        if (_returning || !CanStep)
            return Task.CompletedTask;
        var frame = _parents[^1];
        // The filmstrip also offers images that the filter of the listing hides.
        if (frame.Location.Images.FirstOrDefault(
                image => string.Equals(image.File, path, StringComparison.OrdinalIgnoreCase)) is { } shown)
        {
            _parents[^1] = frame with
            {
                Location = frame.Location with { Position = frame.Location.Position with { Selected = shown.Row } },
            };
        }
        return NavigateAsync(path, null);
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
            session.SetSelection(root.Selection, root.Coverage);
            int expected = session.Generation + 1;
            PassesThrough = chain.Length > 1 || direction != 0;
            await NavigateAsync(root.Path!, null);
            for (int index = 0; index < chain.Length; index++)
            {
                if (epoch != _epoch || expected != session.Generation || session.ErrorContext is not null
                    || !session.TryBeginFileAction(out _))
                    return;
                view.Restore(chain[index].Location);
                Changed?.Invoke();
                bool last = index == chain.Length - 1;
                if (last && direction == 0)
                    return;
                PassesThrough = !last && (index + 1 < chain.Length - 1 || direction != 0);
                await view.OpenSelectedAsync(last ? direction : 0);
                if (epoch == _epoch && expected == session.Generation)
                {
                    // The entry is gone or cannot be read, so this listing is as far as it goes.
                    PassesThrough = false;
                    view.Reveal();
                    return;
                }
                expected++;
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
                _returning = PassesThrough = false;
                Changed?.Invoke();
            }
        }
    }
}
