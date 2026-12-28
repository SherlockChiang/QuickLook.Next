using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed record ListingPosition(string Directory, string Filter, string Sort, bool Ascending,
    bool Grid, string? Selected, double Scroll);

/// <param name="File">Null for an archive entry, which exists as a file only while it is shown.</param>
internal sealed record ListingEntry(string Row, string? File, bool IsImage);

/// <param name="Entries">Previewable files in the displayed order, without folders and encrypted rows.</param>
internal sealed record ListingLocation(ListingPosition Position, ListingPosition[] Parents, ListingEntry[] Entries)
{
    public ListingEntry? Neighbor(int direction, bool imagesOnly)
    {
        int index = Array.FindIndex(Entries, entry => entry.Row == Position.Selected);
        if (index < 0 || direction == 0)
            return null;
        for (int i = 1; i < Entries.Length; i++)
        {
            var next = Entries[(index + Math.Sign(direction) * i + Entries.Length) % Entries.Length];
            if (!imagesOnly || next.IsImage)
                return next;
        }
        return null;
    }

    public ListingLocation WithoutEntries() => this with { Entries = [] };
}

internal interface IListingView
{
    bool InSubdirectory { get; }
    void Up();
    void Restore(ListingLocation location);
    ListingLocation? Capture();
    Task OpenSelectedAsync();

    /// <summary>Show a listing that was only opened on the way to one of its files.</summary>
    void Reveal();
}

/// <summary>Only keep navigation state. A return always opens a fresh listing through the normal preview pipeline.</summary>
internal sealed class ListingHistory(PreviewSession session, IListingView view,
    Func<string, IDisposable?, Task> open, Func<bool> temporary)
{
    private sealed record Frame(string? Path, ListingLocation Location, string[] Selection, SelectionCoverage Coverage);

    // A directory inside an archive has no separate file. Restore it in-place.
    // Reopening a child file instead replays its logical row in the live listing.
    private sealed record ForwardStep(ListingLocation? Parent, ListingLocation? Destination);
    private readonly List<ForwardStep> _forward = [];
    private const int MaxDepth = 32;
    private readonly List<Frame> _parents = [];
    private int? _expectedGeneration;
    private int _epoch;
    private bool _returning;

    public event Action? Changed;
    public bool CanGoBack => view.InSubdirectory || _parents.Count != 0;
    public bool CanGoForward => !_returning && _forward.Count > 0;
    private bool CanStep => _parents.Count != 0 && _parents[^1].Location.Entries.Length != 0;

    /// <summary>The arrows move within the listing, also while it is opened again for the next file.</summary>
    public bool OwnsSteps => _returning || CanStep;

    /// <summary>The listing that opens now is not the destination and stays out of sight.</summary>
    public bool PassesThrough { get; private set; }

    public void Clear()
    {
        _epoch++;
        _expectedGeneration = null;
        _returning = PassesThrough = false;
        _parents.Clear();
        _forward.Clear();
        Changed?.Invoke();
    }

    public void OnLoading()
    {
        if (_expectedGeneration != session.Generation || session.Source != PreviewNavigationSource.WindowNavigation)
            Clear();
        _expectedGeneration = null;
    }

    public void Branch()
    {
        if (!_returning && _forward.Count != 0)
        {
            _forward.Clear();
            Changed?.Invoke();
        }
    }

    private void Remember(ForwardStep step)
    {
        if (_forward.Count == MaxDepth)
            _forward.RemoveAt(0);
        _forward.Add(step);
    }

    public void RememberDirectory(ListingLocation location)
        => Remember(new(null, location.WithoutEntries()));

    public async Task ForwardAsync()
    {
        if (!CanGoForward)
            return;

        int epoch = _epoch, generation = session.Generation;
        var step = _forward[^1];
        _forward.RemoveAt(_forward.Count - 1);
        _returning = true;
        try
        {
            if (step.Parent is { } parent)
            {
                view.Restore(parent);
                await view.OpenSelectedAsync();
                if (epoch != _epoch)
                    return;
                if (generation + 1 != session.Generation || session.ErrorContext is not null)
                {
                    _forward.Clear();
                    return;
                }
            }
            if (step.Destination is { } location)
                view.Restore(location);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"listing forward failed: {ex.HResult:X8}");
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

    public Task OpenChildAsync(ListingLocation location, string path, IDisposable? entry)
    {
        if (!session.TryBeginFileAction(out var snapshot))
        {
            entry?.Dispose();
            return Task.CompletedTask;
        }
        Branch();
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

    public ListingEntry? Neighbor(int direction, bool imagesOnly = false)
        => !_returning && CanStep ? _parents[^1].Location.Neighbor(direction, imagesOnly) : null;

    /// <summary>Another file of the same folder. The way back stays and leads to this file.</summary>
    public Task OpenSiblingAsync(string path)
    {
        if (_returning || !CanStep)
            return Task.CompletedTask;
        Branch();
        var frame = _parents[^1];
        // The filmstrip also offers images that the filter of the listing hides.
        if (frame.Location.Entries.FirstOrDefault(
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

    public Task ReturnAsync() => RestoreAsync(null);

    public Task StepArchiveAsync(ListingEntry next) => RestoreAsync(next);

    private async Task RestoreAsync(ListingEntry? next)
    {
        if (_returning || !CanGoBack)
            return;
        if (next is null && view.InSubdirectory)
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
            if (next is null)
                Remember(new(chain[^1].Location.WithoutEntries(), view.Capture()));
            else
            {
                _forward.Clear();
                var leaf = chain[^1].Location;
                chain[^1] = chain[^1] with { Location = leaf with { Position = leaf.Position with { Selected = next.Row } } };
            }
            var root = chain[0];
            session.SetSelection(root.Selection, root.Coverage);
            int expected = session.Generation + 1;
            PassesThrough = chain.Length > 1 || next is not null;
            await NavigateAsync(root.Path!, null);
            for (int index = 0; index < chain.Length; index++)
            {
                if (epoch != _epoch || expected != session.Generation || session.ErrorContext is not null
                    || !session.TryBeginFileAction(out _))
                    return;
                view.Restore(chain[index].Location);
                Changed?.Invoke();
                bool last = index == chain.Length - 1;
                if (last && next is null)
                    return;
                PassesThrough = !last && (index + 1 < chain.Length - 1 || next is not null);
                await view.OpenSelectedAsync();
                if (epoch == _epoch && expected == session.Generation)
                {
                    // The entry is gone or cannot be read, so this listing is as far as it goes.
                    _forward.Clear();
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
