using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Freeze the user's choice across asynchronous Shell lookups. A changed group can keep the same preview.</summary>
internal sealed class FileTransferOffer
{
    private readonly PreviewSession _session;
    private readonly PreviewSessionSnapshot _snapshot;
    private readonly string[] _selection;

    private FileTransferOffer(PreviewSession session, PreviewSessionSnapshot snapshot, string[] paths)
    {
        _session = session;
        _snapshot = snapshot;
        _selection = session.Selection;
        Paths = paths;
    }

    public IReadOnlyList<string> Paths { get; }
    public CancellationToken Token => _snapshot.Token;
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

    public async Task<T[]?> ResolveAsync<T>(Func<string, CancellationToken, Task<T>> resolve, CancellationToken token)
    {
        var result = new T[Paths.Count];
        for (int i = 0; i < Paths.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!Current)
                return null;
            result[i] = await resolve(Paths[i], token);
        }
        token.ThrowIfCancellationRequested();
        return Current ? result : null;
    }
}
