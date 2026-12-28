using System.Diagnostics;
using System.IO;
using Microsoft.VisualBasic.FileIO;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewFileActions(
    PreviewSession session, PreviewDialogs dialogs, ImageSidecarController sidecars,
    Func<string, Task> preview, Func<Task> close, Action<string> showStatus)
{
    public void OpenCurrent(bool revealInExplorer)
    {
        if (session.TryBeginFileAction(out var snapshot))
            Open(snapshot.Path, revealInExplorer);
    }

    public void Open(string? path, bool revealInExplorer)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            bool file = File.Exists(path);
            if (!file && !Directory.Exists(path))
                return;
            var start = new ProcessStartInfo { FileName = path, UseShellExecute = true };
            if (revealInExplorer && file)
            {
                start.FileName = "explorer.exe";
                start.Arguments = "/select,\"" + path + "\"";
            }
            using var process = Process.Start(start);
            if (session.TryBeginFileAction(out var snapshot) && session.IsCurrentPath(path))
                RefreshFilmstrip(snapshot);
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "open preview path failed: " + ex.Message);
        }
    }

    public Task CopyAsync()
        => PreviewFileActionWorkflow.CopyAsync(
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
                        !string.Equals(item, path, StringComparison.OrdinalIgnoreCase)).ToArray(), session.PartialSelection);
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
