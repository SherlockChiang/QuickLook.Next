using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// Only the media and native routes may use these path-based preview providers.
internal sealed class PreviewContentLoader(NativeBridge native)
{
    public async Task<PreviewReady> LoadMediaAsync(PreviewSessionSnapshot session, FileProbe probe)
    {
        var (generation, previewToken, path, _) = session;
        PreviewReady? mediaInfo = await Task.Run(() => native.TryPreview($"media-info-{generation}", path, probe, previewToken), previewToken);
        previewToken.ThrowIfCancellationRequested();
        DiagLog.Write("App", $"preview native media info end gen={generation}; hasInfo={mediaInfo is not null}");
        return new PreviewReady(
            $"media-{generation}",
            "media",
            System.IO.Path.GetFileName(path),
            800,
            probe.Kind.Equals("audio", StringComparison.OrdinalIgnoreCase) ? 140 : 450)
        {
            MediaPath = path,
            TextContent = mediaInfo?.TextContent,
            TextFormat = mediaInfo?.TextFormat,
            TextLanguage = mediaInfo?.TextLanguage,
        };
    }

    public async Task<PreviewReady?> LoadNativeAsync(PreviewSessionSnapshot session, FileProbe probe)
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
