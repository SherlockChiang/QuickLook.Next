using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewChildResourceLoader(
    PreviewCoordinator coordinator,
    NativeThumbnailScheduler thumbnailScheduler,
    Func<CancellationToken, Task> ensureParserHostStartedAsync,
    Func<ParserHostSupervisor?> getParserSupervisor,
    Func<string, ArchiveEntryHandoff?, Task> previewWindowPathAsync,
    Action<string> showStatus)
{
    private PreviewSession Session => coordinator.Session;

    public Task<NativeRasterImage?> LoadOfficeLayoutImageAsync(
        string parentPreviewRequestId,
        string imageRef,
        int targetWidth,
        int targetHeight,
        CancellationToken cancellationToken)
        => PreviewChildResourceWorkflow.LoadOfficeImageAsync(
            Session,
            parentPreviewRequestId,
            imageRef,
            targetWidth,
            targetHeight,
            ensureParserHostStartedAsync,
            (requestId, id, width, height, token) => getParserSupervisor()!.ExtractOfficeImageAsync(
                requestId,
                id,
                width,
                height,
                token),
            static ex => DiagLog.Write("App", "Office layout image request failed: " + ex.Message),
            cancellationToken);

    public Task<OfficeLayout?> LoadOfficePagesAsync(
        string parentPreviewRequestId,
        int firstPage,
        int pageCount,
        CancellationToken cancellationToken)
        => PreviewChildResourceWorkflow.LoadOfficePagesAsync(
            Session,
            parentPreviewRequestId,
            firstPage,
            pageCount,
            ensureParserHostStartedAsync,
            (requestId, first, count, token) => getParserSupervisor()!.GetOfficePagesAsync(requestId, first, count, token),
            static ex => DiagLog.Write("App", "Office page request failed: " + ex.Message),
            cancellationToken);

    public Task PreviewListingItemAsync(PreviewListing? listing, ListingRow row)
        => PreviewChildResourceWorkflow.OpenListingItemAsync(
            Session,
            coordinator.CurrentProbe?.Kind,
            coordinator.MayRequireHydration,
            coordinator.ParserRequestId,
            listing,
            row.NativePath,
            row.Path,
            () => ensureParserHostStartedAsync(CancellationToken.None),
            async (rootPath, itemPath, parentRequestId, token) => await getParserSupervisor()!.ExtractArchiveEntryAsync(
                rootPath, itemPath, parentRequestId, await ReadZoneAsync(), token),
            static handoff => handoff.Path,
            handoff => getParserSupervisor()!.ReleaseArchiveEntryAsync(handoff),
            previewWindowPathAsync,
            () => showStatus(UiStrings.Get("ArchiveEntryPreviewFailed")));

    /// <summary>Takes a file out of the shown archive for another program. Throws if that is not possible.</summary>
    public async Task<ArchiveEntryExport> ExportEntryAsync(
        PreviewListing listing, ListingRow row, ArchiveEntryExports exports, CancellationToken token)
    {
        string? parent = PreviewChildResourceWorkflow.ResolveArchiveParentRequestId(
            listing, coordinator.CurrentProbe?.Kind, coordinator.MayRequireHydration, coordinator.ParserRequestId);
        if (parent is null && string.IsNullOrWhiteSpace(listing.RootPath))
            throw new InvalidOperationException("The archive is not open any more.");
        int? zone = await ReadZoneAsync();
        await ensureParserHostStartedAsync(token);
        using var entry = await getParserSupervisor()!.ExtractArchiveEntryAsync(listing.RootPath, row.Path, parent, zone, token)
            ?? throw new System.IO.InvalidDataException("The archive entry cannot be read.");
        return await entry.CopyAsync(exports, token);
    }

    // An archive inside another one comes from where that one came from.
    private Task<int?> ReadZoneAsync()
        => coordinator.ArchiveEntry is ArchiveEntryHandoff parent ? Task.FromResult(parent.Zone)
            : Session.ActivePath is { } path ? Task.Run(() => FileZoneMark.Read(path))
            : Task.FromResult<int?>(FileZoneMark.Internet);

    public async Task<ImageSource?> LoadTileAsync(PreviewListing listing, ListingRow row,
        FileTileLoader<ImageSource> tiles, CancellationToken token)
    {
        if (row.IsFolder || row.IsEncrypted || !FileTiles.HasPicture(row.Name))
            return await LoadListingIconAsync(row, Session.Generation, token);
        if (!string.IsNullOrWhiteSpace(row.NativePath))
            return await tiles.LoadPictureAsync(row.NativePath, token);

        // Grid browsing only uses an existing pinned archive. Never reopen a listed path to get a thumbnail.
        // The reader of a video keeps the file open, so its temporary copy could not be deleted.
        if (!listing.CanPreviewEntries || listing.ListingKind != "archive" || row.Size is <= 0 or > 8 * 1024 * 1024
            || FallbackFileProbe.KindFromName(row.Name) == "video"
            || getParserSupervisor() is not { } parser
            || PreviewChildResourceWorkflow.ResolveArchiveParentRequestId(listing, coordinator.CurrentProbe?.Kind,
                coordinator.MayRequireHydration, coordinator.ParserRequestId) is not { } parent)
            return null;
        using var file = await parser.ExtractArchiveEntryAsync(listing.RootPath, row.Path, parent, zone: null, token);
        if (file is null || token.IsCancellationRequested || coordinator.ParserRequestId != parent)
            return null;
        return await tiles.LoadPictureAsync(file.Path, token);
    }

    public async Task<ImageSource?> LoadListingIconAsync(
        ListingRow row,
        int generation,
        CancellationToken cancellationToken)
    {
        string? path = row.NativePath;
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            bool mayRequireHydration = await Task.Run(() => CloudFileStatus.MayRequireHydration(path), cancellationToken);
            if (mayRequireHydration || !Session.IsCurrent(generation, cancellationToken))
                return null;
            NativeRasterImage? raster = await thumbnailScheduler.LoadAsync(
                path,
                32,
                NativeThumbnailPriority.Foreground,
                cacheOnly: true,
                cancellationToken);

            if (!Session.IsCurrent(generation, cancellationToken) || raster is null)
                return null;

            return PreviewHeroPresenter.CreateBitmapSource(raster);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "listing icon load failed: " + ex.Message);
            return null;
        }
    }
}
