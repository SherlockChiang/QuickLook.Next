using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// Only the media and native routes may use these path-based preview providers.
internal sealed class PreviewContentLoader(
    NativeBridge native, Func<string, CancellationToken, Task<MediaFacts?>> prepareVideo)
{
    public async Task<PreviewReady?> LoadAsync(
        PreviewSessionSnapshot session, FileProbe probe, PreviewRoute route, CloudFileAvailability availability)
    {
        if (route == PreviewRoute.NativeThenRaster)
            return await LoadNativeAsync(session, probe);
        if (route == PreviewRoute.Media)
            return await LoadMediaAsync(session, probe);

        bool media = PreviewRoutePlanner.IsMedia(probe.Kind);
        bool unknown = probe.Kind.Equals("unknown", StringComparison.OrdinalIgnoreCase);
        bool needsDownload = availability == CloudFileAvailability.RequiresHydration;
        string status = media
            ? needsDownload ? UiStrings.CloudMediaDeferred : UiStrings.CloudMediaAvailabilityUnknownDeferred
            : unknown && needsDownload ? UiStrings.CloudUnknownDeferred : UiStrings.CloudAvailabilityUnknownDeferred;
        string reason = media ? "media" : unknown ? "unknown" : "deferred";
        return CreateCloudMetadataPreview($"cloud-{reason}-{session.Generation}", session.Path, probe, status);
    }

    public static PreviewReady CreateCloudMetadataPreview(string requestId, string path, FileProbe probe, string status)
    {
        string fileName = System.IO.Path.GetFileName(path);
        string modified = PreviewMetadataFormatter.ModifiedText(path, probe);
        return new PreviewReady(requestId, probe.Kind, fileName, 680, 420)
        {
            TextContent = UiStrings.Format(
                UiStrings.CloudMetadataPreviewFormat,
                fileName,
                UiStrings.LocalizePreviewKind(probe.Kind),
                PreviewMetadataFormatter.FormatBytes(probe.Size),
                modified,
                status),
            TextFormat = "plain",
            TextLanguage = "text",
        };
    }

    private async Task<PreviewReady> LoadMediaAsync(PreviewSessionSnapshot session, FileProbe probe)
    {
        var (generation, previewToken, path, _) = session;
        bool audio = probe.Kind.Equals("audio", StringComparison.OrdinalIgnoreCase);
        // The player opens the file while its index is read. Sound has no first picture to wait for.
        Task<MediaFacts?> opening = audio ? Task.FromResult<MediaFacts?>(null) : prepareVideo(path, previewToken);
        Task<PreviewReady?> reading = Task.Run(
            () => native.TryPreview($"media-info-{generation}", path, probe, previewToken), previewToken);
        await Task.WhenAll(opening, reading);
        previewToken.ThrowIfCancellationRequested();
        PreviewReady? mediaInfo = reading.Result;
        MediaFacts? facts = opening.Result;
        DiagLog.Write("App", $"preview media info end gen={generation}; hasInfo={mediaInfo is not null}; opened={facts is not null}");
        audio |= facts is { IsSoundOnly: true };
        bool waveform = audio && MediaPlaybackPolicy.HasWaveform(probe.Extension);
        var ready = new PreviewReady(
            $"media-{generation}",
            "media",
            System.IO.Path.GetFileName(path),
            800,
            waveform ? 260 : audio ? 140 : 450)
        {
            MediaPath = path,
            ShowsWaveform = waveform,
            SourceWidth = audio ? 0 : mediaInfo?.SourceWidth ?? 0,
            SourceHeight = audio ? 0 : mediaInfo?.SourceHeight ?? 0,
            FrameRate = audio ? 0 : mediaInfo?.FrameRate ?? 0,
            TextContent = mediaInfo?.TextContent,
            TextFormat = mediaInfo?.TextFormat,
            TextLanguage = mediaInfo?.TextLanguage,
        };
        return facts?.ApplyTo(ready, UiStrings.Get("MediaSilentCodecFormat")) ?? ready;
    }

    private async Task<PreviewReady?> LoadNativeAsync(PreviewSessionSnapshot session, FileProbe probe)
    {
        var (generation, previewToken, path, _) = session;
        PreviewReady? nativeReady = await Task.Run(() => native.TryPreview($"native-{generation}", path, probe, previewToken), previewToken);
        previewToken.ThrowIfCancellationRequested();
        if (nativeReady is null && probe.Kind.Equals("text", StringComparison.OrdinalIgnoreCase))
            nativeReady = await Task.Run(
                () => FallbackFileProbe.TryCreateTextPreview($"managed-{generation}", path, previewToken),
                previewToken);
        if (nativeReady is null && probe.Kind.Equals("database", StringComparison.OrdinalIgnoreCase))
        {
            nativeReady = new PreviewReady(
                $"database-{generation}",
                "database",
                System.IO.Path.GetFileName(path),
                720,
                500)
            {
                TextContent = UiStrings.DatabasePreviewUnavailable,
                TextFormat = "plain",
                TextLanguage = "text",
            };
        }
        return nativeReady;
    }
}
