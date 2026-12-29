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
            (rootPath, itemPath, parentRequestId, token) => getParserSupervisor()!.ExtractArchiveEntryAsync(
                rootPath,
                itemPath,
                parentRequestId,
                token),
            static handoff => handoff.Path,
            handoff => getParserSupervisor()!.ReleaseArchiveEntryAsync(handoff),
            previewWindowPathAsync,
            () => showStatus(UiStrings.Get("ArchiveEntryPreviewFailed")));

    public async Task<ImageSource?> LoadTileAsync(PreviewListing listing, ListingRow row,
        ImageSidecarController images, CancellationToken token)
    {
        if (row.IsFolder || row.IsEncrypted || !(ShellNavigationController.IsImagePath(row.Name)
            || row.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || FallbackFileProbe.CreateMetadataOnlyProbe(row.Name).Kind == "video"))
            return await LoadListingIconAsync(row, Session.Generation, token);
        if (!string.IsNullOrWhiteSpace(row.NativePath))
            return await images.SelectionThumbnailAsync(row.NativePath, token);

        // Grid browsing only uses an existing pinned archive. Never reopen a listed path to get a thumbnail.
        if (!listing.CanPreviewEntries || listing.ListingKind != "archive" || row.Size is <= 0 or > 8 * 1024 * 1024
            || getParserSupervisor() is not { } parser
            || PreviewChildResourceWorkflow.ResolveArchiveParentRequestId(listing, coordinator.CurrentProbe?.Kind,
                coordinator.MayRequireHydration, coordinator.ParserRequestId) is not { } parent)
            return null;
        using var file = await parser.ExtractArchiveEntryAsync(listing.RootPath, row.Path, parent, token);
        if (file is null || token.IsCancellationRequested || coordinator.ParserRequestId != parent)
            return null;
        return await images.SelectionThumbnailAsync(file.Path, token);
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
