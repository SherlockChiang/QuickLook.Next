using Microsoft.UI.Xaml;
using QuickLook.Next.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace QuickLook.Next.App;

/// <summary>Offer original filesystem items, never a rendered thumbnail or an archive's temporary file.</summary>
internal sealed class PreviewFileTransfer(PreviewSession session, Func<bool> blocked, Action<string> status)
{
    public bool Dragging { get; private set; }

    public FileTransferOffer? Capture(string? item = null, bool group = false)
        => FileTransferOffer.Capture(session, blocked(), item, group);

    public void Attach(UIElement source)
    {
        source.DragStarting += (_, args) => Start(args, Capture());
        source.DropCompleted += (_, _) => Dragging = false;
    }

    public async void Start(DragStartingEventArgs args, FileTransferOffer? offer)
    {
        if (offer is null || Dragging)
        {
            args.Cancel = true;
            return;
        }
        var deferral = args.GetDeferral();
        Dragging = true;
        try
        {
            args.AllowedOperations = DataPackageOperation.Copy;
            args.Data.RequestedOperation = DataPackageOperation.Copy;
            var items = await PrepareAsync(offer);
            if (items is null)
                args.Cancel = true;
            else
                args.Data.SetStorageItems(items, readOnly: true);
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            Failed(offer, ex);
        }
        finally
        {
            if (args.Cancel)
                Dragging = false;
            deferral.Complete();
        }
    }

    public void FinishDrag() => Dragging = false;

    public async Task<IStorageItem[]?> PrepareAsync(FileTransferOffer offer)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(offer.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var items = await offer.ResolveAsync<IStorageItem>(ResolveAsync, timeout.Token);
        return !blocked() && offer.Current ? items : null;
    }

    private static async Task<IStorageItem> ResolveAsync(string path, CancellationToken token)
    {
        var attributes = await Task.Run(() =>
        {
            if (CloudFileStatus.MayRequireHydration(path))
                throw new InvalidOperationException();
            return File.GetAttributes(path);
        }, token).WaitAsync(token);
        return attributes.HasFlag(System.IO.FileAttributes.Directory)
            ? await StorageFolder.GetFolderFromPathAsync(path).AsTask(token)
            : await StorageFile.GetFileFromPathAsync(path).AsTask(token);
    }

    public void Failed(FileTransferOffer offer, Exception ex)
    {
        DiagLog.Write("App", $"file transfer unavailable: {ex.HResult:X8}");
        if (offer.Current)
            status(UiStrings.Get("FileTransferFailed"));
    }
}
