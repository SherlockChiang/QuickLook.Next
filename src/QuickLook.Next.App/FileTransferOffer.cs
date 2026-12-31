using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Freeze the user's choice across asynchronous Shell lookups. A changed group can keep the same preview.</summary>
internal sealed class FileTransferOffer
{
    private readonly PreviewSession _session;
    private readonly PreviewSessionSnapshot _snapshot;
    private readonly string[] _selection;
    private readonly Func<CancellationToken, Task<ArchiveEntryExport>>? _export;
    private ArchiveEntryExport? _exported;

    private FileTransferOffer(PreviewSession session, PreviewSessionSnapshot snapshot, string[] paths,
        Func<CancellationToken, Task<ArchiveEntryExport>>? export = null)
    {
        _export = export;
        _session = session;
        _snapshot = snapshot;
        _selection = session.Selection;
        Paths = paths;
    }

    public IReadOnlyList<string> Paths { get; }
    public CancellationToken Token => _snapshot.Token;

    /// <summary>The path is only a name in an archive. The file is made when it is needed.</summary>
    public bool FromArchive => _export is not null;

    /// <summary>More than one file, or a folder of an archive, which is made file by file.</summary>
    public bool Many => Paths.Count > 1 || FromArchive && Paths[0].EndsWith('/');
    public bool Current => _session.IsCurrentContent(_snapshot) && ReferenceEquals(_selection, _session.Selection);

    public static FileTransferOffer? Capture(PreviewSession session, bool temporary, string? item = null, bool group = false)
    {
        if (temporary || !session.TryBeginFileAction(out var snapshot))
            return null;
        if (group)
            return session.Selection.Length is > 1 and <= 512 && session.Coverage == SelectionCoverage.Exact
                ? new(session, snapshot, session.Selection)
                : null;
        if (item is not null && session.BrowsingSelection && !session.Selection.Contains(item, StringComparer.OrdinalIgnoreCase))
            return null;
        return new(session, snapshot, [item ?? snapshot.Path]);
    }

    /// <param name="export">Whoever made the files also deletes them, unless they were handed over.</param>
    public static FileTransferOffer? CaptureEntries(
        PreviewSession session, bool blocked, string[] entryPaths, Func<CancellationToken, Task<ArchiveEntryExport>> export)
        => blocked || !session.TryBeginFileAction(out var snapshot) ? null : new(session, snapshot, entryPaths, export);

    public static FileTransferOffer? CaptureEntry(
        PreviewSession session, bool blocked, string entryPath, Func<CancellationToken, Task<ArchiveEntryExport>> export)
        => CaptureEntries(session, blocked, [entryPath], export);

    /// <summary>Items of the shown folder. They need no place in the selection.</summary>
    public static FileTransferOffer? CaptureListed(PreviewSession session, bool temporary, string[] paths)
        => temporary || paths.Length == 0 || !session.TryBeginFileAction(out var snapshot) ? null : new(session, snapshot, paths);

    /// <summary>Files that were chosen as well but could not be read.</summary>
    public int Missing => _exported?.Missing ?? 0;

    /// <summary>Somebody took the prepared file, so it needs another one.</summary>
    public bool Taken => _exported is { Taken: true };

    /// <summary>Another program has the file now and may still read it after the preview has closed.</summary>
    public void HandOver() => _exported?.HandOver();

    /// <summary>For a use of our own that may outlast the preview. The file is deleted at its end.</summary>
    public IDisposable? Claim() => _exported?.Claim();

    public async Task<T[]?> ResolveAsync<T>(Func<string, CancellationToken, Task<T>> resolve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Current)
            return null;
        if (_export is not null)
            _exported = await _export(token);
        var paths = _exported?.Items ?? Paths;
        var result = new T[paths.Count];
        for (int i = 0; i < result.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!Current)
                return null;
            result[i] = await resolve(paths[i], token);
        }
        token.ThrowIfCancellationRequested();
        return Current ? result : null;
    }
}
