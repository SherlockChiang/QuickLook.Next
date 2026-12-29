using Microsoft.UI.Xaml;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using System.IO;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace QuickLook.Next.App;

/// <summary>Export only a visible row of the current retained archive. A drag owns its own
/// named copy until the target has consumed it, independently of the preview lifetime.</summary>
internal sealed class ArchiveEntryExporter(PreviewCoordinator coordinator, Func<ParserHostSupervisor?> parser,
    Func<nint> window, Action<string> status)
{
    private PreviewSession Session => coordinator.Session;
    private bool _preparing;
    private string? _dragFile;
    public bool Busy => _preparing || _dragFile is not null;

    private string? Parent(PreviewListing listing) => PreviewChildResourceWorkflow.ResolveArchiveParentRequestId(
        listing, coordinator.CurrentProbe?.Kind, coordinator.MayRequireHydration, coordinator.ParserRequestId);

    public bool CanExport(PreviewListing listing, ListingRow row)
        => listing is { ListingKind: "archive", CanPreviewEntries: true }
            && !row.IsFolder && !row.IsEncrypted && string.IsNullOrEmpty(row.NativePath)
            && row.Size is >= 0 and <= NativeAbi.MaxArchiveEntryOutputBytes
            && ArchiveExportFile.IsSafeName(row.Name) && Parent(listing) is not null;

    public async Task SaveAsync(PreviewListing listing, ListingRow row, Func<bool> visible)
    {
        if (Busy || !CanExport(listing, row) || !visible() || !Session.TryBeginFileAction(out var snapshot))
            return;
        _preparing = true;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, window());
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || !Session.IsCurrentContent(snapshot) || !visible())
                return;
            string saved = await ExportAsync(listing, row, folder.Path, snapshot, visible);
            if (Session.IsCurrentContent(snapshot))
                status(UiStrings.Format(UiStrings.Get("EntryExported"), Path.GetFileName(saved)));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (Session.IsCurrentContent(snapshot))
                Report(ex);
        }
        finally { _preparing = false; }
    }

    public async Task<string> ExportAsync(PreviewListing listing, ListingRow row, string folder,
        PreviewSessionSnapshot snapshot, Func<bool> visible)
    {
        if (!Session.IsCurrentContent(snapshot) || !visible() || !CanExport(listing, row)
            || Parent(listing) is not { } parent || parser() is not { } host)
            throw new OperationCanceledException();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(snapshot.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var entry = await host.ExtractArchiveEntryAsync(listing.RootPath, row.Path, parent, timeout.Token)
                ?? throw new InvalidDataException("Entry unavailable.");
            if (!Session.IsCurrentContent(snapshot) || parent != Parent(listing) || !visible())
                throw new OperationCanceledException();
            return await Task.Run(() => ArchiveExportFile.Copy(entry.OutputHandle, folder, row.Name, timeout.Token), timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !snapshot.Token.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    public async void Start(DragStartingEventArgs args, PreviewListing listing, ListingRow row, Func<bool> visible)
    {
        if (Busy || !visible() || !CanExport(listing, row) || !Session.TryBeginFileAction(out var snapshot))
        {
            args.Cancel = true;
            return;
        }
        var deferral = args.GetDeferral();
        _preparing = true;
        string? folder = null;
        try
        {
            folder = TemporaryEntryCleanup.NewExportDirectory();
            string file = await ExportAsync(listing, row, folder, snapshot, visible);
            StorageFile item = await StorageFile.GetFileFromPathAsync(file);
            if (!Session.IsCurrentContent(snapshot) || !visible())
                throw new OperationCanceledException();
            args.AllowedOperations = DataPackageOperation.Copy;
            args.Data.RequestedOperation = DataPackageOperation.Copy;
            args.Data.SetStorageItems([item], readOnly: true);
            _dragFile = file;
        }
        catch (OperationCanceledException) { args.Cancel = true; }
        catch (Exception ex)
        {
            args.Cancel = true;
            if (Session.IsCurrentContent(snapshot))
                Report(ex);
        }
        finally
        {
            if (_dragFile is null && folder is not null)
                _ = TemporaryEntryCleanup.DeleteAsync(Path.Combine(folder, row.Name));
            _preparing = false;
            deferral.Complete();
        }
    }

    public void End(DataPackageOperation result)
    {
        if (_dragFile is not { } file)
            return;
        _dragFile = null;
        _ = TemporaryEntryCleanup.FinishExportAsync(file, result != DataPackageOperation.None);
    }

    private void Report(Exception ex)
    {
        DiagLog.Write("App", $"archive export failed: {ex.HResult:X8}");
        status(UiStrings.Get(ex is IOException && (ex.HResult & 0xffff) is 80 or 183
            ? "EntryExportExists" : "EntryExportFailed"));
    }
}
