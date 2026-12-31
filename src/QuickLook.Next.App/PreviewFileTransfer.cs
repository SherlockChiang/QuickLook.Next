using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace QuickLook.Next.App;

/// <summary>
/// Offer original filesystem items, never a rendered thumbnail. A file from an archive has no original. It is
/// offered as a copy under its own name, never as the temporary file behind its preview.
/// </summary>
/// <param name="shownEntry">What owns the shown file if it came out of an archive.</param>
internal sealed class PreviewFileTransfer(
    PreviewSession session, Func<bool> blocked, Func<ArchiveEntryHandoff?> shownEntry, ArchiveEntryExports exports, Action<string> status)
{
    // Whoever drags a file sees nothing of it until it has left the archive.
    private static readonly TimeSpan SlowExport = TimeSpan.FromMilliseconds(400);

    public bool Dragging { get; private set; }

    /// <summary>A drag that carries the shown image, or null while no image is shown.</summary>
    public Func<FileTransferOffer, PreparedFileDrag?>? ImageDrag { private get; set; }
    public FileDragLift? Lift { private get; set; }
    public DragShareTray? ShareTray { private get; set; }
    public Action<FileTransferOffer>? ShareRequested { private get; set; }

    /// <summary>Letting go of the dragged file now shares it.</summary>
    public bool OverShare => ShareTray?.Armed == true;

    private FileTransferOffer? _dragged;

    public FileTransferOffer? Capture(string? item = null, bool group = false)
        => shownEntry() is { } entry
            ? item is null && !group ? CaptureEntry(entry.EntryPath, token => entry.ExportAsync(exports, token)) : null
            : FileTransferOffer.Capture(session, blocked(), item, group);

    public FileTransferOffer? CaptureEntry(string entryPath, Func<CancellationToken, Task<ArchiveEntryExport>> export)
        => CaptureEntries([entryPath], export);

    public FileTransferOffer? CaptureEntries(string[] entryPaths, Func<CancellationToken, Task<ArchiveEntryExport>> export)
        => FileTransferOffer.CaptureEntries(session, blocked(), entryPaths, export);

    /// <summary>Items of the shown folder.</summary>
    public FileTransferOffer? CaptureListed(string[] paths)
        => shownEntry() is null ? FileTransferOffer.CaptureListed(session, blocked(), paths) : null;

    /// <summary>Lets an element that is no image itself hand out the shown file.</summary>
    public void Attach(UIElement source)
    {
        PreparedFileDrag? pressed = null;
        source.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => pressed = PrepareShown()), true);
        source.DragStarting += (_, args) => Start(args, pressed is { Offer.Current: true } ? pressed : PrepareShown());
        source.DropCompleted += (_, args) => Ended(args.DropResult);
    }

    private PreparedFileDrag? PrepareShown()
        => Capture() is { } offer ? ImageDrag?.Invoke(offer) ?? Prepare(offer) : null;

    /// <param name="read">Reads the pixels to show at the mouse. An element shows itself without it.</param>
    /// <param name="place">Where the picture belongs in the window, if the way to the mouse shall be seen.</param>
    public PreparedFileDrag Prepare(
        FileTransferOffer offer, Func<WindowPicture?>? read = null, double scale = 1,
        double fractionX = 0.5, double fractionY = 0.5, Func<Windows.Foundation.Rect>? place = null)
        => Prepare(offer, read is null ? Task.FromResult<DragLook?>(null) : Task.Run(() => Look(read, scale)), fractionX, fractionY, place);

    /// <param name="look">Stands for several files at the mouse.</param>
    public PreparedFileDrag Prepare(FileTransferOffer offer, Task<DragLook?> look)
        => Prepare(offer, look, fractionX: 0.5, fractionY: 0.8, place: null);

    private PreparedFileDrag Prepare(
        FileTransferOffer offer, Task<DragLook?> look, double fractionX, double fractionY, Func<Windows.Foundation.Rect>? place)
    {
        var items = PrepareAsync(offer);
        // Most presses are clicks, whose result nobody asks for.
        _ = items.ContinueWith(static task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return new PreparedFileDrag(offer, items, look, fractionX, fractionY, place);
    }

    public static DragLook? Look(Func<WindowPicture?> read, double scale)
    {
        try
        {
            long start = Environment.TickCount64;
            DragLook? look = read() is { } shown
                && DragPicture.Create(shown.Bgra, shown.Width, shown.Height, scale) is { } small ? new(shown, small) : null;
            DiagLog.Write("App", $"file drag picture; size={look?.Small.Width ?? 0}x{look?.Small.Height ?? 0}; {Environment.TickCount64 - start}ms");
            return look;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"file drag picture failed: {ex.HResult:X8}");
            return null;
        }
    }

    public async void Start(DragStartingEventArgs args, PreparedFileDrag? drag)
    {
        DiagLog.Write("App", $"file drag begin; items={drag?.Offer.Paths.Count ?? 0}; ready={drag?.Ready}; busy={Dragging}");
        if (drag is null || Dragging)
        {
            args.Cancel = true;
            return;
        }
        var deferral = drag.Ready ? null : args.GetDeferral();
        bool held = (drag.Offer.FromArchive || drag.Offer.Many) && MouseMotion.IsButtonHeld();
        Dragging = true;
        try
        {
            args.AllowedOperations = DataPackageOperation.Copy;
            args.Data.RequestedOperation = DataPackageOperation.Copy;
            // Before anything has to wait: nothing else tells that more than one file is on its way.
            if (drag.Offer.Many)
                ShowPicture(args, drag);
            if (held)
                await TellIfSlowAsync(drag.Offer, drag.Items);
            var items = await drag.Items;
            if (drag.Offer.Taken)
                items = await PrepareAsync(drag.Offer);
            if (items is null || blocked() || !drag.Offer.Current)
                args.Cancel = true;
            else if (held && !MouseMotion.IsButtonHeld())
            {
                // A drag without a held button would drop the file wherever the mouse is now.
                args.Cancel = true;
                status(UiStrings.Get("ExtractedDragAgain"));
            }
            else
            {
                args.Data.SetStorageItems(items, readOnly: true);
                if (ShowPicture(args, drag))
                    Lift?.Lift(drag);
            }
            DiagLog.Write("App", $"file drag data; ready={!args.Cancel}");
            if (!args.Cancel)
            {
                drag.Offer.HandOver();
                if (drag.Offer.Missing > 0)
                    status(UiStrings.Format(UiStrings.Get("EntriesLeftOut"), drag.Offer.Missing));
                _dragged = drag.Offer;
                ShareTray?.Begin();
            }
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            Failed(drag.Offer, ex);
        }
        finally
        {
            if (args.Cancel)
                Dragging = false;
            deferral?.Complete();
        }
    }

    private static bool ShowPicture(DragStartingEventArgs args, PreparedFileDrag drag)
    {
        if (drag.Look?.Small is not { } picture)
            return false;
        var (x, y) = picture.Anchor(drag.Fraction.X, drag.Fraction.Y);
        // Not SetContentFromDataPackage: WinUI refuses it once a waiting drag has begun.
        args.DragUI.SetContentFromSoftwareBitmap(
            SoftwareBitmap.CreateCopyFromBuffer(
                picture.Bgra.AsBuffer(), BitmapPixelFormat.Bgra8, picture.Width, picture.Height, BitmapAlphaMode.Premultiplied),
            new Windows.Foundation.Point(x, y));
        return true;
    }

    private async Task TellIfSlowAsync(FileTransferOffer offer, Task work)
    {
        if (offer.FromArchive && await Task.WhenAny(work, Task.Delay(SlowExport, offer.Token)) != work && offer.Current)
            status(UiStrings.Get("ExtractingEntry"));
    }

    /// <summary>For a drag that begins with a gesture of its own. Call it with the mouse still down.</summary>
    public async Task RunAsync(UIElement source, Microsoft.UI.Input.PointerPoint point, PreparedFileDrag drag)
    {
        try { Ended(await source.StartDragAsync(point)); }
        catch (OperationCanceledException) { Ended(DataPackageOperation.None); }
        catch (Exception ex)
        {
            Ended(DataPackageOperation.None);
            Failed(drag.Offer, ex);
        }
    }

    /// <summary>WinUI can report the end twice, by the event and by the result.</summary>
    public void Ended(DataPackageOperation result)
    {
        if (!Dragging)
            return;
        Dragging = false;
        bool share = ShareTray?.End() == true;
        var dragged = _dragged;
        _dragged = null;
        DiagLog.Write("App", $"file drag end; result={result}; share={share}");
        if (share && dragged is not null)
        {
            Lift?.Clear();
            ShareRequested?.Invoke(dragged);
        }
        else if (result == DataPackageOperation.None)
            Lift?.Return();
        else
            Lift?.Clear();
    }

    public async Task<IStorageItem[]?> PrepareAsync(FileTransferOffer offer)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(offer.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds((offer.FromArchive, offer.Many) switch
        {
            (true, true) => 120,
            (true, false) or (false, true) => 20,
            _ => 8,
        }));
        IStorageItem[]? items;
        do
            items = await offer.ResolveAsync<IStorageItem>(ResolveAsync, timeout.Token);
        while (items is not null && offer.Taken);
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
        if (offer.Current && ex is not ArchiveExportReplacedException)
            status(UiStrings.Get(!offer.FromArchive ? "FileTransferFailed" : offer.Many ? "ExtractSelectionFailed" : "ExtractFailed"));
    }

    /// <summary>Puts the files on the clipboard.</summary>
    public async Task CopyAsync(FileTransferOffer? offer)
    {
        if (offer is null)
            return;
        try
        {
            var work = PrepareAsync(offer);
            await TellIfSlowAsync(offer, work);
            if (await work is not { } items)
                return;
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetStorageItems(items);
            Clipboard.SetContent(package);
            offer.HandOver();
            string text = items.Length == 1 ? UiStrings.FileCopied : UiStrings.Format(UiStrings.Get("ItemsCopied"), items.Length);
            status(offer.Missing == 0 ? text : text + " " + UiStrings.Format(UiStrings.Get("EntriesLeftOut"), offer.Missing));
        }
        catch (OperationCanceledException) when (offer.Token.IsCancellationRequested) { }
        catch (Exception ex) { Failed(offer, ex); }
    }
}
