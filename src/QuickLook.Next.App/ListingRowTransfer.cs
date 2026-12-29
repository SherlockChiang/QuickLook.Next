using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>The rows of a listing as files for other programs: with the mouse, the clipboard or a menu.</summary>
internal sealed class ListingRowTransfer
{
    private readonly PreviewSession _session;
    private readonly PreviewFileTransfer _transfer;
    private readonly ArchiveExtractCommand _extract;
    private readonly Func<PreviewListing?> _listing;
    private readonly Func<PreviewListing, ListingRow, CancellationToken, Task<ArchiveEntryExport>> _export;
    private readonly Action<string> _status;
    private readonly ListingRowMenu _menu = new();
    private (int Generation, string Row, Task<ArchiveEntryExport> Export)? _last;

    public ListingRowTransfer(PreviewSession session, PreviewFileTransfer transfer, ArchiveExtractCommand extract,
        Func<PreviewListing?> listing, Func<PreviewListing, ListingRow, CancellationToken, Task<ArchiveEntryExport>> export,
        Action<string> status, params ListViewBase[] views)
    {
        (_session, _transfer, _extract, _listing, _export, _status) = (session, transfer, extract, listing, export, status);
        _menu.CopyRequested += Copy;
        _menu.ExtractRequested += Extract;
        foreach (var view in views)
            view.ContextRequested += OnContextRequested;
    }

    public void Copy(ListingRow row) => _ = _transfer.CopyAsync(Capture(row));

    public void Extract(ListingRow row)
    {
        if (_listing() is { } listing && IsEntry(listing, row))
            _ = _extract.RunAsync(Capture(row));
    }

    /// <summary>Rows with a button for it.</summary>
    public static bool CanExtract(PreviewListing listing, ListingRow row)
        => IsEntry(listing, row) && row.Size <= NativeAbi.MaxArchiveEntryOutputBytes;

    public void OnDragStarting(UIElement sender, DragStartingEventArgs args)
        => _transfer.Start(args, sender is FrameworkElement { DataContext: ListingRow row } && Capture(row) is { } offer
            ? _transfer.Prepare(offer) : null);

    public void OnDropCompleted(DropCompletedEventArgs args) => _transfer.Ended(args.DropResult);

    /// <summary>The preview has gone on. A file that nobody took goes with it.</summary>
    public void Reset()
    {
        _last?.Export.ContinueWith(static export =>
        {
            if (export.IsCompletedSuccessfully)
                export.Result.Dispose();
            else
                _ = export.Exception;
        }, TaskScheduler.Default);
        _last = null;
        _menu.Hide();
    }

    private static bool IsEntry(PreviewListing listing, ListingRow row)
        => listing is { CanPreviewEntries: true, ListingKind: "archive" }
            && string.IsNullOrWhiteSpace(row.NativePath) && !row.IsFolder && !row.IsEncrypted;

    private FileTransferOffer? Capture(ListingRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.NativePath))
            return _transfer.Capture(row.NativePath, listed: true);
        if (_listing() is not { } listing || !IsEntry(listing, row))
            return null;
        if (row.Size > NativeAbi.MaxArchiveEntryOutputBytes)
        {
            _status(UiStrings.Get("EntryTooLarge"));
            return null;
        }
        return _transfer.CaptureEntry(row.Path, token => ExportAsync(listing, row, token));
    }

    // Whoever had to wait for a file and tries it again gets it at once.
    private async Task<ArchiveEntryExport> ExportAsync(PreviewListing listing, ListingRow row, CancellationToken token)
    {
        if (_last is not { } last || last.Generation != _session.Generation || last.Row != row.Path
            || last.Export.IsFaulted || last.Export.IsCanceled
            || (last.Export.IsCompletedSuccessfully && !System.IO.File.Exists(last.Export.Result.Path)))
        {
            Reset();
            _last = last = (_session.Generation, row.Path, _export(listing, row, _session.Token));
        }
        return await last.Export.WaitAsync(token);
    }

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not ListViewBase view || RowOf(e.OriginalSource as DependencyObject) is not { } row
            || _listing() is not { } listing)
            return;
        bool entry = IsEntry(listing, row);
        if (!entry && string.IsNullOrWhiteSpace(row.NativePath))
            return;
        e.Handled = true;
        view.SelectedItem = row;
        var target = view.ContainerFromItem(row) as FrameworkElement ?? view;
        var options = new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        if (e.TryGetPosition(target, out Windows.Foundation.Point position))
            options.Position = position;
        _menu.ShowFor(row, entry, target, options);
    }

    private static ListingRow? RowOf(DependencyObject? element)
    {
        while (element is not null and not SelectorItem)
            element = VisualTreeHelper.GetParent(element);
        return (element as SelectorItem)?.Content as ListingRow;
    }
}
