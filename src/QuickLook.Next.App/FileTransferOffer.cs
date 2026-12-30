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
    public bool Current => _session.IsCurrentContent(_snapshot) && ReferenceEquals(_selection, _session.Selection);

    /// <param name="listed">The item belongs to the shown folder and not to the selection.</param>
    public static FileTransferOffer? Capture(
        PreviewSession session, bool temporary, string? item = null, bool group = false, bool listed = false)
    {
        if (temporary || !session.TryBeginFileAction(out var snapshot))
            return null;
        if (group)
            return session.Selection.Length is > 1 and <= 512 && session.Coverage == SelectionCoverage.Exact
                ? new(session, snapshot, session.Selection)
                : null;
        if (item is not null && !listed && session.BrowsingSelection && !session.Selection.Contains(item, StringComparer.OrdinalIgnoreCase))
            return null;
        return new(session, snapshot, [item ?? snapshot.Path]);
    }

    /// <param name="export">Whoever made the file also deletes it, unless it was handed over.</param>
    public static FileTransferOffer? CaptureEntry(
        PreviewSession session, bool blocked, string entryPath, Func<CancellationToken, Task<ArchiveEntryExport>> export)
        => blocked || !session.TryBeginFileAction(out var snapshot) ? null : new(session, snapshot, [entryPath], export);

    /// <summary>Somebody took the prepared file, so it needs another one.</summary>
    public bool Taken => _exported is { Taken: true };

    /// <summary>Another program has the file now and may still read it after the preview has closed.</summary>
    public void HandOver() => _exported?.HandOver();

    /// <summary>For a use of our own that may outlast the preview. The file is deleted at its end.</summary>
    public IDisposable? Claim() => _exported?.Claim();

    public async Task<T[]?> ResolveAsync<T>(Func<string, CancellationToken, Task<T>> resolve, CancellationToken token)
    {
        var result = new T[Paths.Count];
        for (int i = 0; i < Paths.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!Current)
                return null;
            if (_export is not null)
                _exported = await _export(token);
            result[i] = await resolve(_exported?.Path ?? Paths[i], token);
        }
        token.ThrowIfCancellationRequested();
        return Current ? result : null;
    }
}
