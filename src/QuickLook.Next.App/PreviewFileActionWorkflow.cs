namespace QuickLook.Next.App;

internal static class PreviewFileActionWorkflow
{
    /// <summary>
    /// Hands the file over to another program. That needs the file the title names, but no finished preview:
    /// it also works while the file loads, and for one that cannot be shown.
    /// </summary>
    /// <param name="open">Returns false when someone declined.</param>
    /// <param name="leave">Closes the preview once the other program has the file.</param>
    public static async Task<bool> OpenAsync(
        PreviewSession session,
        string? path,
        Func<string, Task<bool>> open,
        Func<Task>? leave,
        Action<string> showStatus,
        string failedStatus,
        Action<Exception> onError)
    {
        if (path is null || !session.TryGetActiveSnapshot(path, out var snapshot))
            return false;
        try
        {
            if (!await open(snapshot.Path))
                return false;
            // Whoever went on to another file in the meantime wants to see that one.
            if (leave is not null && session.IsCurrent(snapshot))
                await leave();
            return true;
        }
        catch (Exception ex)
        {
            onError(ex);
            if (session.IsCurrent(snapshot))
                showStatus(failedStatus);
            return false;
        }
    }

    public static async Task<bool> CopyAsync<TPayload>(
        PreviewSession session,
        Func<string, bool> fileExists,
        Func<string, CancellationToken, Task<TPayload>> prepareFile,
        Func<string, TPayload> prepareText,
        Action<TPayload> setClipboard,
        Action<string> showStatus,
        Action<PreviewSessionSnapshot> refreshFilmstrip,
        string fileCopiedStatus,
        string pathCopiedStatus,
        Action<Exception> onError)
    {
        if (!session.TryBeginFileAction(out var snapshot))
            return false;
        try
        {
            bool file = fileExists(snapshot.Path);
            TPayload payload = file
                ? await prepareFile(snapshot.Path, snapshot.Token)
                : prepareText(snapshot.Path);
            if (!session.IsCurrentContent(snapshot))
                return false;
            setClipboard(payload);
            showStatus(file ? fileCopiedStatus : pathCopiedStatus);
            refreshFilmstrip(snapshot);
            return true;
        }
        catch (OperationCanceledException) when (snapshot.Token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            onError(ex);
            return false;
        }
    }

    public static async Task<bool> DeleteAsync(
        PreviewSession session,
        Func<string, bool> fileExists,
        Func<string, CancellationToken, Task<bool>> confirmDelete,
        Func<string, string?> nextPathAfterDelete,
        Action<string> deleteFile,
        Action<string> removePath,
        Action<string> showStatus,
        Func<string, Task> preview,
        Func<Task> close,
        string deletedStatus,
        string failedStatus,
        Action<Exception> onError)
    {
        if (!session.TryBeginFileAction(out var snapshot) || !fileExists(snapshot.Path))
            return false;
        try
        {
            if (!await confirmDelete(snapshot.Path, snapshot.Token)
                || !session.IsCurrentContent(snapshot))
                return false;

            string? next = nextPathAfterDelete(snapshot.Path);
            deleteFile(snapshot.Path);
            if (!session.IsCurrentContent(snapshot))
                return false;
            removePath(snapshot.Path);
            showStatus(deletedStatus);
            if (!string.IsNullOrWhiteSpace(next) && fileExists(next))
                await preview(next);
            else
                await close();
            return true;
        }
        catch (OperationCanceledException) when (snapshot.Token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            onError(ex);
            if (session.IsCurrentContent(snapshot))
                showStatus(failedStatus);
            return false;
        }
    }
}
