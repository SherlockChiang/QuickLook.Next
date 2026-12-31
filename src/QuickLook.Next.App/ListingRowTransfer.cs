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
    // As many as of a selection in Explorer.
    private const int MaxListed = 512;
    // Whoever waits for them has the mouse button down.
    private const int MaxHandedOut = 1000;

    private readonly PreviewSession _session;
    private readonly PreviewFileTransfer _transfer;
    private readonly ArchiveExtractCommand _extract;
    private readonly ArchiveEntryExports _exports;
    private readonly ListingPreviewPresenter _rows;
    private readonly Func<PreviewListing, CancellationToken, Task<ArchiveReader>> _open;
    private readonly DragCountCard _card;
    private readonly Action<string> _status;
    private readonly ListingRowMenu _menu = new();
    private (int Generation, string Rows, SharedArchiveExport Export, CancellationTokenSource Stop)? _last;
    private (int Count, ElementTheme Theme, Task<DragLook?> Look)? _looks;

    /// <param name="card">Stands for several rows at the mouse.</param>
    public ListingRowTransfer(PreviewSession session, PreviewFileTransfer transfer, ArchiveExtractCommand extract,
        ArchiveEntryExports exports, ListingPreviewPresenter rows, Func<PreviewListing, CancellationToken, Task<ArchiveReader>> open,
        DragCountCard card, Action<string> status, params ListViewBase[] views)
    {
        (_session, _transfer, _extract, _exports, _rows, _open, _card, _status)
            = (session, transfer, extract, exports, rows, open, card, status);
        _menu.CopyRequested += Copy;
        _menu.ExtractRequested += Extract;
        _menu.SelectAllRequested += rows.SelectAll;
        foreach (var view in views)
        {
            view.ContextRequested += OnContextRequested;
            view.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => LookOf(rows.Chosen.Count)), true);
            ItemFileDrag.Attach(view, () => transfer, item => item is ListingRow row ? Prepare(row) : null);
        }
    }

    public void Copy(IReadOnlyList<ListingRow> rows) => _ = _transfer.CopyAsync(Capture(rows));

    public void Extract(IReadOnlyList<ListingRow> rows)
    {
        if (_rows.Shown is not { } listing || !rows.Any(row => IsEntry(listing, row)))
            return;
        if (IsOneFile(rows))
        {
            _ = _extract.RunAsync(Capture(rows));
            return;
        }
        string[] chosen = PathsOf(rows);
        if (IsIncomplete(listing, rows))
            return;
        if (Plan(listing, chosen, "").Bytes > ArchiveExtractCommand.MaxBytes)
        {
            _status(UiStrings.Format(UiStrings.Get("SelectionTooLarge"), PreviewMetadataFormatter.FormatBytes(ArchiveExtractCommand.MaxBytes)));
            return;
        }
        _ = _extract.RunAsync(folder => Plan(listing, chosen, folder, System.IO.Path.Exists), token => _open(listing, token), _session.Token);
    }

    /// <summary>Ends an extraction that is under way.</summary>
    public bool TryStop()
    {
        if (_extract.TryStop())
            return true;
        if (_last is not { Export.Pending: true })
            return false;
        Reset();
        _status(UiStrings.Get("ExtractStopped"));
        return true;
    }

    /// <summary>Rows with a button for it.</summary>
    public static bool CanExtract(PreviewListing listing, ListingRow row)
        => !row.IsFolder && IsEntry(listing, row) && row.Size <= NativeAbi.MaxArchiveEntryOutputBytes;

    /// <summary>What can be done with the rows as a whole.</summary>
    public static (bool Extract, bool Copy) Offers(PreviewListing listing, IReadOnlyList<ListingRow> rows)
    {
        bool extract = rows.Any(row => IsEntry(listing, row));
        return (extract, extract || rows.Any(IsFile));
    }

    /// <summary>The preview has gone on. A file that nobody took goes with it.</summary>
    public void Reset()
    {
        Drop();
        _menu.Hide();
    }

    private void Drop()
    {
        if (_last is not { } last)
            return;
        _last = null;
        last.Stop.Cancel();
        last.Export.Dispose();
    }

    // A folder in an archive stands for the files in it.
    private static bool IsEntry(PreviewListing listing, ListingRow row)
        => listing is { CanPreviewEntries: true, ListingKind: "archive" } && !IsFile(row) && !row.IsEncrypted;

    private static bool IsFile(ListingRow row) => !string.IsNullOrWhiteSpace(row.NativePath);

    private static bool IsOneFile(IReadOnlyList<ListingRow> rows) => rows is [{ IsFolder: false }];

    private static string[] PathsOf(IReadOnlyList<ListingRow> rows) => [.. rows.Select(row => row.Path)];

    private static ArchiveExtractPlan Plan(PreviewListing listing, string[] chosen, string folder, Func<string, bool>? exists = null)
        => ArchiveExtractPlan.Create(listing.Items, chosen, folder, exists);

    // Files that the listing left out would be missing without a word.
    private bool IsIncomplete(PreviewListing listing, IReadOnlyList<ListingRow> rows)
    {
        if (!listing.IsPartial || !rows.Any(row => row.IsFolder))
            return false;
        _status(UiStrings.Get("ArchiveListIncomplete"));
        return true;
    }

    // Whoever drags a chosen row means all of them.
    private PreparedFileDrag? Prepare(ListingRow row)
    {
        var chosen = _rows.Chosen;
        IReadOnlyList<ListingRow> rows = chosen.Contains(row) ? chosen : [row];
        if (Capture(rows) is not { } offer)
            return null;
        return LookOf(rows.Count) is { } look ? _transfer.Prepare(offer, look) : _transfer.Prepare(offer);
    }

    // Drawn when the mouse goes down. A drag that has begun does not wait for it.
    private Task<DragLook?>? LookOf(int count)
    {
        if (count < 2)
            return null;
        if (_looks is not { } last || last.Count != count || last.Theme != _card.ActualTheme)
            _looks = last = (count, _card.ActualTheme, DrawAsync());
        return last.Look;

        async Task<DragLook?> DrawAsync()
        {
            var drawn = await _card.DrawAsync(count);
            return PreviewFileTransfer.Look(() => drawn, _card.Density);
        }
    }

    private FileTransferOffer? Capture(IReadOnlyList<ListingRow> rows)
    {
        if (rows.Count == 0)
            return null;
        if (rows.All(IsFile))
        {
            if (rows.Count <= MaxListed)
                return _transfer.CaptureListed([.. rows.Select(row => row.NativePath!)]);
            _status(UiStrings.Format(UiStrings.Get("TooManyItems"), MaxListed));
            return null;
        }
        if (_rows.Shown is not { } listing || !rows.Any(row => IsEntry(listing, row)))
            return null;
        string[] chosen = PathsOf(rows);
        if (IsOneFile(rows))
        {
            if (rows[0].Size <= NativeAbi.MaxArchiveEntryOutputBytes)
                return _transfer.CaptureEntries(chosen, token => ExportAsync(chosen, one => ExportOneAsync(listing, chosen[0], one), token));
            _status(UiStrings.Get("EntryTooLarge"));
            return null;
        }
        if (IsIncomplete(listing, rows))
            return null;
        var plan = Plan(listing, chosen, "");
        if (plan.Bytes <= ArchiveEntryExports.MaxBytes && plan.Files.Count <= MaxHandedOut)
            return _transfer.CaptureEntries(chosen, token => ExportAsync(chosen, all => ExportAllAsync(listing, chosen, all), token));
        _status(UiStrings.Get("SelectionNeedsExtract"));
        return null;
    }

    private async Task<ArchiveEntryExport> ExportOneAsync(PreviewListing listing, string path, CancellationToken token)
    {
        var read = await _open(listing, token);
        using var entry = await read(path, token)
            ?? throw new System.IO.InvalidDataException("The archive entry cannot be read.");
        return await entry.CopyAsync(_exports, token);
    }

    private async Task<ArchiveEntryExport> ExportAllAsync(PreviewListing listing, string[] chosen, CancellationToken token)
        => await _exports.CreateAsync(folder => Plan(listing, chosen, folder), await _open(listing, token), token);

    // Whoever had to wait for a file and tries it again gets it at once.
    private async Task<ArchiveEntryExport> ExportAsync(
        string[] chosen, Func<CancellationToken, Task<ArchiveEntryExport>> export, CancellationToken token)
    {
        string rows = string.Join('\n', chosen);
        if (_last is not { } last || last.Generation != _session.Generation || last.Rows != rows)
        {
            Drop();
            var stop = CancellationTokenSource.CreateLinkedTokenSource(_session.Token);
            _last = last = (_session.Generation, rows, new SharedArchiveExport(() => export(stop.Token)), stop);
        }
        try { return await last.Export.GetAsync(token); }
        catch (OperationCanceledException) when (last.Stop.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new ArchiveExportReplacedException();
        }
    }

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not ListViewBase view || RowOf(e.OriginalSource as DependencyObject) is not { } row
            || _rows.Shown is not { } listing)
            return;
        IReadOnlyList<ListingRow> rows = _rows.Chosen;
        if (!rows.Contains(row))
            rows = [row];
        var (extract, copy) = Offers(listing, rows);
        if (!copy)
            return;
        e.Handled = true;
        if (rows.Count == 1)
            _rows.ChooseOnly(row);
        var target = view.ContainerFromItem(row) as FrameworkElement ?? view;
        var options = new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        if (e.TryGetPosition(target, out Windows.Foundation.Point position))
            options.Position = position;
        _menu.ShowFor(rows, extract, target, options);
    }

    private static ListingRow? RowOf(DependencyObject? element)
    {
        while (element is not null and not SelectorItem)
            element = VisualTreeHelper.GetParent(element);
        return (element as SelectorItem)?.Content as ListingRow;
    }
}
