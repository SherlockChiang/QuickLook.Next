using System.IO;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal interface IShellNavigation
{
    ShellNeighborResult FindShellNeighbor(
        nint frame, nint view, nint preview, string path, int delta, string extensionFilter);
    ShellNeighborResult PeekShellNeighbor(
        nint frame, nint view, string path, int delta, string extensionFilter);
    void SyncShellSelection(nint frame, nint view, nint preview, string path);
}

internal interface IFilmstripNavigation
{
    string? GetRelativePath(string currentPath, int delta);
    void SelectCurrent(string path);
}

internal sealed class ShellNavigationController(
    PreviewCoordinator coordinator,
    IShellNavigation native,
    Func<string, PreviewListing?> getListing,
    IFilmstripNavigation filmstrip,
    Func<nint> getWindowHandle,
    Func<string, Task> previewPath)
{
    private readonly PreviewSession _session = coordinator.Session;
    private int? _lookupGeneration;
    private nint _frame;
    private nint _view;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jpe", ".gif", ".bmp", ".dib", ".tif", ".tiff", ".webp", ".ico",
        ".heic", ".heif", ".avif", ".jxl", ".svg",
        ".arw", ".cr2", ".cr3", ".dng", ".nef", ".orf", ".pef", ".raf", ".rw2",
    };
    private static readonly string ImageExtensionFilter = string.Join(';', ImageExtensions);

    public static bool IsImagePath(string? path)
        => !string.IsNullOrWhiteSpace(path) && ImageExtensions.Contains(Path.GetExtension(path));

    /// <summary>Set once the listing exists. A file opened from it moves within it, not within Explorer.</summary>
    public ListingHistory? Listing { get; set; }

    public bool CanBrowse => Listing?.OwnsSteps == true || CanNavigate;

    public bool CanNavigate => !string.IsNullOrWhiteSpace(_session.ActivePath) && !coordinator.HasArchiveEntry;

    public bool BrowsingSelection => _session.BrowsingSelection && CanNavigate;

    public bool IsShown(string path) => _session.IsCurrentPath(path);

    public Task SelectFileAsync(string path)
        => BrowsingSelection && _session.Selection.Contains(path, StringComparer.OrdinalIgnoreCase)
            ? PreviewSiblingPathAsync(path, imagesOnly: false)
            : Task.CompletedTask;

    public void SetSource(nint frame, nint view) => (_frame, _view) = (frame, view);

    public nint TakeSourceFrame()
    {
        nint frame = _frame;
        SetSource(0, 0);
        return frame;
    }

    public async Task NavigateAsync(int delta, bool imagesOnly)
    {
        if (Listing is { OwnsSteps: true } listing)
        {
            if (listing.Neighbor(delta, imagesOnly) is { } next)
                await (next.File is { } file ? SelectListedAsync(listing, file) : listing.StepArchiveAsync(delta, imagesOnly));
            return;
        }
        if (!CanNavigate || _session.ActivePath is not { } currentPath)
            return;

        if (_session.StaysInSelection)
        {
            if (_session.SelectionNeighbor(currentPath, delta) is { } next)
                await SelectFileAsync(next);
            return;
        }

        int generation = _session.Generation;
        if (_lookupGeneration == generation)
            return;
        _lookupGeneration = generation;
        CancellationToken token = _session.Token;
        nint shellFrame = _frame;
        nint shellView = _view;
        try
        {
            // A preview opened from Explorer or the desktop follows that view's sort and grouping,
            // so preview arrows and Explorer arrows agree. The native lookup also selects the item.
            if (shellFrame != 0 && shellView != 0)
            {
                nint previewWindow = getWindowHandle();
                ShellNeighborResult shell = await Task.Run(() => native.FindShellNeighbor(
                    shellFrame, shellView, previewWindow, currentPath, delta,
                    imagesOnly ? ImageExtensionFilter : ""), token);
                if (!IsSiblingNavigationCurrent(generation, token, currentPath)
                    || shell.Status == ShellNeighborStatus.None)
                {
                    return;
                }
                if (shell is { Status: ShellNeighborStatus.Found, Path: { } shellPath })
                {
                    _session.SetSelection(shell.Alternatives ?? [],
                        shell.Alternatives is null ? SelectionCoverage.Exact : SelectionCoverage.OneOf);
                    await PreviewSiblingPathAsync(shellPath, imagesOnly, syncShellSelection: false);
                    return;
                }
            }

            // Without a Shell view, fall back to the filmstrip or the name-sorted folder listing.
            string? nextPath = await FindFolderNeighborAsync(currentPath, delta, imagesOnly, token);
            if (nextPath is not null && IsSiblingNavigationCurrent(generation, token, currentPath))
                await PreviewSiblingPathAsync(nextPath, imagesOnly);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "preview sibling navigation failed: " + ex.Message);
        }
        finally
        {
            if (_lookupGeneration == generation)
                _lookupGeneration = null;
        }
    }

    /// <summary>The image an arrow key would open next. Explorer's selection does not move.</summary>
    public async Task<string?> PeekImageAsync(int delta, CancellationToken token)
    {
        if (Listing is { OwnsSteps: true } listing)
            return listing.Neighbor(delta, imagesOnly: true)?.File;
        if (!CanNavigate || _session.ActivePath is not { } currentPath)
            return null;

        if (_session.StaysInSelection)
        {
            var next = _session.SelectionNeighbor(currentPath, delta);
            return IsImagePath(next) ? next : null;
        }
        return await PeekImageAsync(currentPath, delta, token);
    }

    /// <summary>Keep the right image if still selected, otherwise pick the next one after the left.</summary>
    public string? ComparisonAfterSelectionChange(string? right)
    {
        if (!CanNavigate || !_session.StaysInSelection || _session.ActivePath is not { } left)
            return null;
        string[] paths = _session.Selection;
        if (IsImagePath(right) && !IsSamePath(right, left) && paths.Contains(right, StringComparer.OrdinalIgnoreCase))
            return right;
        return FindSelectedImage(left, left, 1);
    }

    private string? FindSelectedImage(string shown, string from, int delta)
    {
        string[] paths = _session.Selection;
        int index = Array.FindIndex(paths, path => IsSamePath(path, from));
        if (index < 0)
        {
            index = Array.FindIndex(paths, path => IsSamePath(path, shown));
        }
        if (index < 0 || delta == 0)
            return null;
        for (int i = 1; i < paths.Length; i++)
        {
            index = (index + Math.Sign(delta) + paths.Length) % paths.Length;
            string candidate = paths[index];
            if (!IsSamePath(candidate, shown) && IsImagePath(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>The next image in that direction, from any image of the folder or selection, but not the shown one.</summary>
    public async Task<string?> FindOtherImageAsync(string from, int delta, CancellationToken token)
    {
        if (!CanNavigate || _session.ActivePath is not { } shown)
            return null;

        bool IsOther(string? path) => IsImagePath(path) && !IsSamePath(path, shown) && !IsSamePath(path, from);
        if (_session.StaysInSelection)
            return FindSelectedImage(shown, from, delta);

        string? next = await PeekImageAsync(from, delta, token);
        if (IsSamePath(next, shown) && !IsSamePath(from, shown))
            next = await PeekImageAsync(shown, delta, token);
        return IsOther(next) ? next : null;
    }

    private static bool IsSamePath(string? left, string? right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private async Task<string?> PeekImageAsync(string currentPath, int delta, CancellationToken token)
    {
        (nint frame, nint view) = (_frame, _view);
        if (frame != 0 && view != 0)
        {
            ShellNeighborResult shell = await Task.Run(
                () => native.PeekShellNeighbor(frame, view, currentPath, delta, ImageExtensionFilter), token);
            if (shell.Status != ShellNeighborStatus.Unavailable)
                return shell.Path;
        }
        return await FindFolderNeighborAsync(currentPath, delta, imagesOnly: true, token);
    }

    private async Task<string?> FindFolderNeighborAsync(
        string currentPath, int delta, bool imagesOnly, CancellationToken token)
    {
        string? nextPath = imagesOnly ? filmstrip.GetRelativePath(currentPath, delta) : null;
        string? folder = Path.GetDirectoryName(currentPath);
        if (nextPath is not null || string.IsNullOrEmpty(folder))
            return nextPath;

        return await Task.Run(() =>
        {
            var listing = getListing(folder);
            if (listing is null)
                return null;
            string[] siblings = ImageFilmstripPlanner.BuildSiblingPaths(
                listing, imagesOnly ? IsImagePath : static _ => true, listing.Items.Length);
            return ImageFilmstripPlanner.GetRelativePath(siblings, currentPath, delta);
        }, token);
    }

    private bool IsSiblingNavigationCurrent(int generation, CancellationToken token, string originPath)
        => _session.IsCurrent(generation, token)
            && string.Equals(_session.ActivePath, originPath, StringComparison.OrdinalIgnoreCase);

    private Task SelectListedAsync(ListingHistory listing, string path)
    {
        if (IsSamePath(_session.ActivePath, path))
            return Task.CompletedTask;
        filmstrip.SelectCurrent(path);
        return listing.OpenSiblingAsync(path);
    }

    public Task SelectImageAsync(string path)
        => Listing is { OwnsSteps: true } listing ? SelectListedAsync(listing, path)
            : CanNavigate ? PreviewSiblingPathAsync(path, imagesOnly: true) : Task.CompletedTask;

    private async Task PreviewSiblingPathAsync(string path, bool imagesOnly, bool syncShellSelection = true)
    {
        if (string.IsNullOrWhiteSpace(path)
            || string.Equals(_session.ActivePath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_session.StaysInSelection)
        {
            if (_session.Selection.Contains(path, StringComparer.OrdinalIgnoreCase))
                await previewPath(path);
            return;
        }
        if (imagesOnly)
            filmstrip.SelectCurrent(path);
        if (syncShellSelection)
        {
            native.SyncShellSelection(_frame, _view,
                getWindowHandle(), path);
        }
        if (_frame != 0 && _view != 0)
            _session.MoveExplorerAnchor(path);
        await previewPath(path);
    }
}
