using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal static class PreviewChildResourceWorkflow
{
    public static string? ResolveArchiveParentRequestId(
        PreviewListing? listing,
        string? probeKind,
        bool wasCloudPlaceholder,
        string? parserRequestId)
    {
        bool isParentBoundArchiveListing =
            listing is not null
            && string.IsNullOrWhiteSpace(listing.RootPath)
            && (string.Equals(probeKind, "archive", StringComparison.OrdinalIgnoreCase)
                || string.Equals(probeKind, "ebook", StringComparison.OrdinalIgnoreCase));
        return isParentBoundArchiveListing
            ? (wasCloudPlaceholder ? null : parserRequestId)
            : null;
    }

    public static bool IsValidOfficeImageRequest(
        PreviewSession session,
        string parentPreviewRequestId,
        string imageRef,
        int targetWidth,
        int targetHeight)
        => !string.IsNullOrWhiteSpace(parentPreviewRequestId)
            && !string.IsNullOrWhiteSpace(imageRef)
            && targetWidth is > 0 and <= NativeAbi.MaxOfficeImageDimension
            && targetHeight is > 0 and <= NativeAbi.MaxOfficeImageDimension
            && session.IsCurrentRequest(parentPreviewRequestId);

    public static async Task<TResult?> LoadOfficeImageAsync<TResult>(
        PreviewSession session,
        string parentPreviewRequestId,
        string imageRef,
        int targetWidth,
        int targetHeight,
        Func<CancellationToken, Task> ensureParserHost,
        Func<string, string, int, int, CancellationToken, Task<TResult?>> extractOfficeImage,
        Action<Exception> onError,
        CancellationToken cancellationToken)
        where TResult : class
    {
        if (!IsValidOfficeImageRequest(session, parentPreviewRequestId, imageRef, targetWidth, targetHeight))
            return null;

        try
        {
            await ensureParserHost(cancellationToken);
            if (cancellationToken.IsCancellationRequested
                || !session.IsCurrentRequest(parentPreviewRequestId))
            {
                return null;
            }

            return await extractOfficeImage(
                parentPreviewRequestId,
                imageRef,
                targetWidth,
                targetHeight,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            onError(ex);
            return null;
        }
    }

    /// <summary>Loads more pages of the current Office preview, or nothing once another file took over.</summary>
    public static async Task<OfficeLayout?> LoadOfficePagesAsync(
        PreviewSession session,
        string parentPreviewRequestId,
        int firstPage,
        int pageCount,
        Func<CancellationToken, Task> ensureParserHost,
        Func<string, int, int, CancellationToken, Task<OfficeLayout?>> getOfficePages,
        Action<Exception> onError,
        CancellationToken cancellationToken)
    {
        if (!OfficePagesJson.IsValidRequest(firstPage, pageCount)
            || !session.IsCurrentRequest(parentPreviewRequestId))
        {
            return null;
        }

        try
        {
            await ensureParserHost(cancellationToken);
            if (cancellationToken.IsCancellationRequested
                || !session.IsCurrentRequest(parentPreviewRequestId))
            {
                return null;
            }

            OfficeLayout? layout = await getOfficePages(parentPreviewRequestId, firstPage, pageCount, cancellationToken);
            return session.IsCurrentRequest(parentPreviewRequestId) ? layout : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            onError(ex);
            return null;
        }
    }

    public static async Task OpenListingItemAsync<THandoff>(
        PreviewSession session,
        string? probeKind,
        bool wasCloudPlaceholder,
        string? parserRequestId,
        PreviewListing? listing,
        string? rowNativePath,
        string rowPath,
        Func<Task> ensureParserHost,
        Func<string, string, string?, CancellationToken, Task<THandoff?>> extractArchiveEntry,
        Func<THandoff, string?> getHandoffPath,
        Func<THandoff, Task> releaseArchiveEntry,
        Func<string, THandoff?, Task> previewPath,
        Action? extractionFailed = null)
        where THandoff : class
    {
        int generation = session.Generation;
        CancellationToken token = session.Token;
        string? requestId = session.CurrentRequestId;
        if (!session.IsCurrent(generation, token))
            return;

        string? path = rowNativePath;
        THandoff? handoff = null;
        string? archiveParentRequestId = ResolveArchiveParentRequestId(
            listing,
            probeKind,
            wasCloudPlaceholder,
            parserRequestId);
        if (string.IsNullOrWhiteSpace(path)
            && listing is not null
            && listing.ListingKind.Equals("archive", StringComparison.OrdinalIgnoreCase)
            && (archiveParentRequestId is not null || !string.IsNullOrWhiteSpace(listing.RootPath)))
        {
            try
            {
                await ensureParserHost();
                if (!session.IsCurrent(generation, token)
                    || !string.Equals(session.CurrentRequestId, requestId, StringComparison.Ordinal))
                {
                    return;
                }

                handoff = await extractArchiveEntry(
                    listing.RootPath,
                    rowPath,
                    archiveParentRequestId,
                    token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                DiagLog.Write("App", "archive entry preview failed: " + ex.GetType().Name);
            }
            if (!session.IsCurrent(generation, token)
                || !string.Equals(session.CurrentRequestId, requestId, StringComparison.Ordinal))
            {
                if (handoff is not null)
                    await releaseArchiveEntry(handoff);
                return;
            }

            if (handoff is null)
            {
                extractionFailed?.Invoke();
                return;
            }
            path = getHandoffPath(handoff);
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            if (handoff is not null)
                await releaseArchiveEntry(handoff);
            return;
        }

        if (session.IsCurrent(generation, token)
            && string.Equals(session.CurrentRequestId, requestId, StringComparison.Ordinal))
        {
            await previewPath(path, handoff);
        }
        else if (handoff is not null)
        {
            await releaseArchiveEntry(handoff);
        }
    }
}
