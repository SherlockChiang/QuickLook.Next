using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal enum PreviewNavigationSource
{
    ExplorerOpen,
    ExplorerSwitch,
    WindowNavigation,
}

internal readonly record struct PreviewSessionSnapshot(int Generation, CancellationToken Token, string Path, PreviewNavigationSource Source);
internal readonly record struct PreviewErrorContext(
    PreviewSessionSnapshot Snapshot,
    bool CanRetry,
    PreviewFailureDiagnostic Diagnostics)
{
    public string Path => Snapshot.Path;
}

internal sealed class PreviewSession
{
    private CancellationTokenSource? _operationCts;
    private PreviewErrorContext? _errorContext;

    public string[] Selection { get; private set; } = [];
    public SelectionCoverage Coverage { get; private set; }
    public bool BrowsingSelection => Selection.Length > 0;

    /// <summary>The arrows stay among selected files. They leave the files that one selected item may be.</summary>
    public bool StaysInSelection => BrowsingSelection && Coverage != SelectionCoverage.OneOf;

    public void SetSelection(IReadOnlyList<string> paths, SelectionCoverage coverage = SelectionCoverage.Exact)
    {
        Selection = paths.Count > 1 || coverage == SelectionCoverage.Partial
            ? paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        Coverage = BrowsingSelection ? coverage : SelectionCoverage.Exact;
    }

    /// <summary>Explorer may report the same files again, for example in another sort order.</summary>
    public bool IsSelection(IReadOnlyList<string> paths, SelectionCoverage coverage)
        => BrowsingSelection && coverage == Coverage
            && new HashSet<string>(Selection, StringComparer.OrdinalIgnoreCase).SetEquals(paths);

    public string? SelectionNeighbor(string path, int delta)
    {
        int index = Array.FindIndex(Selection, item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
        return index < 0 || Selection.Length < 2 ? null
            : Selection[(index + delta % Selection.Length + Selection.Length) % Selection.Length];
    }

    public int Generation { get; private set; }
    public string? CurrentPath { get; private set; }
    public string? PendingPath { get; private set; }
    public string? CurrentRequestId { get; private set; }
    public string? ExplorerAnchorPath { get; private set; }
    public PreviewNavigationSource Source { get; private set; } = PreviewNavigationSource.ExplorerOpen;
    public string? ActivePath => PendingPath ?? CurrentPath;
    public PreviewErrorContext? ErrorContext => _errorContext;
    public string? ErrorActionPath
        => _errorContext is PreviewErrorContext context && IsCurrentError(context)
            ? context.Path
            : null;

    public CancellationToken Token => _operationCts?.Token ?? CancellationToken.None;

    public PreviewSessionSnapshot Begin(string path, PreviewNavigationSource source)
    {
        CancelOperation();
        _operationCts = new CancellationTokenSource();
        Generation++;
        if (BrowsingSelection && !Selection.Contains(path, StringComparer.OrdinalIgnoreCase))
            SetSelection([]);
        PendingPath = path;
        _errorContext = null;
        Source = source;
        if (source is PreviewNavigationSource.ExplorerOpen or PreviewNavigationSource.ExplorerSwitch)
            ExplorerAnchorPath = path;

        return new PreviewSessionSnapshot(Generation, Token, path, source);
    }

    public PreviewSessionSnapshot BeginClose()
    {
        CancelOperation();
        _operationCts = new CancellationTokenSource();
        Generation++;
        PendingPath = null;
        _errorContext = null;
        return new PreviewSessionSnapshot(Generation, Token, CurrentPath ?? "", Source);
    }

    /// <summary>
    /// Record that Explorer's selection followed an in-window navigation. Without this, the file
    /// that was selected when the preview opened would still look like a stale selection event.
    /// </summary>
    public void MoveExplorerAnchor(string path) => ExplorerAnchorPath = path;

    public void ClearExplorerAnchor() => ExplorerAnchorPath = null;

    public void CommitPath(string path)
    {
        CurrentPath = path;
        PendingPath = null;
    }

    public void Clear()
    {
        CurrentPath = null;
        PendingPath = null;
        CurrentRequestId = null;
        ExplorerAnchorPath = null;
        SetSelection([]);
        _errorContext = null;
    }

    public void SetRequestId(string? requestId)
        => CurrentRequestId = requestId;

    public bool IsCurrent(int generation, CancellationToken token)
        => generation == Generation && !token.IsCancellationRequested;

    public bool IsCurrentContent(string path, int generation, CancellationToken token)
        => PendingPath is null && IsCurrent(generation, token) && IsCurrentPath(path);

    public bool IsCurrent(PreviewSessionSnapshot snapshot)
        => IsCurrent(snapshot.Generation, snapshot.Token);

    public bool TryGetActiveSnapshot(string path, out PreviewSessionSnapshot snapshot)
    {
        snapshot = default;
        if (Token.IsCancellationRequested
            || string.IsNullOrWhiteSpace(path)
            || string.IsNullOrWhiteSpace(ActivePath)
            || !string.Equals(ActivePath, path, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        snapshot = new PreviewSessionSnapshot(Generation, Token, path, Source);
        return true;
    }

    // A new preview can be pending while CurrentPath still points at its predecessor.
    // File commands must bind to committed content, even when reopening the same path.
    public bool TryBeginFileAction(out PreviewSessionSnapshot snapshot)
    {
        snapshot = default;
        return PendingPath is null
            && CurrentPath is { } path
            && TryGetActiveSnapshot(path, out snapshot);
    }

    public bool IsCurrentContent(PreviewSessionSnapshot snapshot)
        => IsCurrentContent(snapshot.Path, snapshot.Generation, snapshot.Token);

    public bool TryBindError(
        PreviewSessionSnapshot snapshot,
        bool canRetry,
        PreviewFailureDiagnostic diagnostics,
        out PreviewErrorContext context)
    {
        context = default;
        if (!IsCurrent(snapshot)
            || string.IsNullOrWhiteSpace(ActivePath)
            || !string.Equals(ActivePath, snapshot.Path, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        context = new PreviewErrorContext(snapshot, canRetry, diagnostics);
        _errorContext = context;
        return true;
    }

    public bool IsCurrentError(PreviewErrorContext context)
        => _errorContext is PreviewErrorContext current
            && current == context
            && IsCurrent(context.Snapshot)
            && string.Equals(ActivePath, context.Path, StringComparison.OrdinalIgnoreCase);

    public bool IsCurrentRequest(string requestId)
        => string.Equals(CurrentRequestId, requestId, StringComparison.Ordinal);

    public bool IsCurrentPath(string? path)
        => !string.IsNullOrWhiteSpace(path)
            && !string.IsNullOrWhiteSpace(CurrentPath)
            && string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase);

    public bool ShouldAcceptExplorerSwitch(string path, bool previewVisible)
    {
        if (!previewVisible)
            return false;
        // While B is opening, CurrentPath may still be A. Selecting A again must supersede B.
        if (string.Equals(ActivePath, path, StringComparison.OrdinalIgnoreCase))
            return false;

        return Source != PreviewNavigationSource.WindowNavigation
            || string.IsNullOrWhiteSpace(ExplorerAnchorPath)
            || !string.Equals(path, ExplorerAnchorPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the preview window may activate (take window-level keyboard focus). The initial
    /// Explorer-open session is activated so Space gives the preview immediate keyboard ownership;
    /// later Explorer switches remain non-activating so the shell can continue selection follow-up.
    /// </summary>
    public bool ShouldActivateWindow(bool contentNeedsFocus)
        => Source == PreviewNavigationSource.ExplorerOpen
            || contentNeedsFocus && Source == PreviewNavigationSource.WindowNavigation;

    /// <summary>
    /// Whether preview content may move element-level keyboard focus (error buttons, text content).
    /// Initial Explorer-open and in-window navigation sessions may move element-level focus. Explorer
    /// switches keep the shell focused so the next selection event can be consumed by the hook.
    /// </summary>
    public bool ShouldFocusContent()
        => Source is PreviewNavigationSource.ExplorerOpen or PreviewNavigationSource.WindowNavigation;

    public void CancelOperation()
    {
        if (_operationCts is null)
            return;

        try { _operationCts.Cancel(); }
        catch { }
        _operationCts.Dispose();
        _operationCts = null;
    }
}
