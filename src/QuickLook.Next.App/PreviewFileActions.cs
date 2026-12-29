using System.IO;
using Microsoft.VisualBasic.FileIO;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewFileActions(
    PreviewSession session, PreviewDialogs dialogs, ImageSidecarController sidecars,
    Func<string, Task> preview, Func<Task> close, Action<string> showStatus,
    Func<nint> getWindow, Func<bool> isArchiveEntry, PreviewFileTransfer transfer)
{
    private string? _opening;
    private int _questions;

    /// <summary>Windows asks which program to use. The preview must not close behind that question.</summary>
    public bool IsChoosingApp => _questions > 0;

    /// <summary>Whether the shown preview belongs to the file that the title names.</summary>
    public bool IsReady => session.TryBeginFileAction(out _);

    /// <summary>A file from an archive is a copy that goes away by itself.</summary>
    public bool CanDelete => IsReady && !isArchiveEntry();

    /// <summary>Opens the file in its program, or in one of choice, and makes room for it.</summary>
    public async Task OpenAsync(string? path, bool chooseApp = false)
    {
        // A program can take a moment to appear, and nobody wants the file twice.
        if (path is null || path == _opening)
            return;
        _opening = path;
        _questions += chooseApp ? 1 : 0;
        try
        {
            await PreviewFileActionWorkflow.OpenAsync(
                session,
                path,
                file => chooseApp
                    ? ShellFileLauncher.ChooseAppAsync(file, getWindow())
                    : ShellFileLauncher.OpenAsync(file, getWindow()),
                // The copy of a file from an archive would be gone before its program could read it.
                isArchiveEntry() ? null : close,
                showStatus,
                UiStrings.Get("OpenFileFailed"),
                OnOpenError);
        }
        finally
        {
            _questions -= chooseApp ? 1 : 0;
            if (_opening == path)
                _opening = null;
        }
    }

    public async Task RevealAsync(string? path)
    {
        if (await PreviewFileActionWorkflow.OpenAsync(
                session, path, ShellFileLauncher.RevealAsync, leave: null, showStatus, UiStrings.Get("OpenFileFailed"), OnOpenError))
            RefreshFilmstrip();
    }

    private static void OnOpenError(Exception ex)
        => DiagLog.Write("App", $"open preview file failed: {ex.GetType().Name} 0x{ex.HResult:X8}");

    public Task CopyAsync()
        => isArchiveEntry() ? transfer.CopyAsync(transfer.Capture()) : PreviewFileActionWorkflow.CopyAsync(
            session,
            File.Exists,
            static async (path, token) =>
            {
                var item = await StorageFile.GetFileFromPathAsync(path).AsTask(token);
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetStorageItems([item]);
                return package;
            },
            static path =>
            {
                var package = new DataPackage();
                package.SetText(path);
                return package;
            },
            Clipboard.SetContent,
            showStatus,
            RefreshFilmstrip,
            UiStrings.FileCopied,
            UiStrings.PathCopied,
            static ex => DiagLog.Write("App", "copy preview file failed: " + ex.Message));

    public void CopyPath()
    {
        if (!session.TryBeginFileAction(out var snapshot))
            return;
        try
        {
            var package = new DataPackage();
            package.SetText(snapshot.Path);
            Clipboard.SetContent(package);
            showStatus(UiStrings.PathCopied);
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "copy preview path failed: " + ex.GetType().Name);
        }
    }

    public Task DeleteAsync()
        => PreviewFileActionWorkflow.DeleteAsync(
            session,
            File.Exists,
            dialogs.ConfirmDeleteAsync,
            path => session.BrowsingSelection
                ? session.SelectionNeighbor(path, 1)
                : sidecars.NextPathAfterDelete(path),
            static path => FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin),
            path =>
            {
                sidecars.RemovePath(path);
                if (session.BrowsingSelection)
                    session.SetSelection(session.Selection.Where(item =>
                        !string.Equals(item, path, StringComparison.OrdinalIgnoreCase)).ToArray(), session.Coverage);
            },
            showStatus,
            preview,
            close,
            UiStrings.MovedToRecycleBin,
            UiStrings.Get("DeleteFileFailed"),
            static ex => DiagLog.Write("App", "delete preview file failed: " + ex.Message));

    public void RefreshFilmstrip()
    {
        if (session.TryBeginFileAction(out var snapshot))
            RefreshFilmstrip(snapshot);
    }

    private void RefreshFilmstrip(PreviewSessionSnapshot snapshot)
    {
        if (ShellNavigationController.IsImagePath(snapshot.Path) && File.Exists(snapshot.Path))
            _ = sidecars.LoadFilmstripAsync(snapshot.Path, snapshot.Generation, snapshot.Token);
    }
}
