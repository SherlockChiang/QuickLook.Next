using QuickLook.Next.Contracts;

namespace QuickLook.Next.Core;

public enum PreviewRoute
{
    CloudMetadata,
    Media,
    ParserHost,
    NativeThenRaster,
    RasterHost,
}

public readonly record struct PreviewRouteDecision(PreviewRoute Route, bool PrepareAnimation);

public static class PreviewRoutePlanner
{
    // Use the same authoritative probe for both the host choice and the optional frame upgrade.
    public static PreviewRouteDecision PlanForProbe(FileProbe probe, bool mayRequireHydration, bool reducedMotion)
    {
        bool staticOnly = reducedMotion || mayRequireHydration;
        bool prepareAnimation = !staticOnly
            && probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase)
            && probe.IsAnimated is not false
            && probe.Extension.ToLowerInvariant() is ".gif" or ".webp" or ".png";
        return new(Plan(probe.Kind, mayRequireHydration, forceRaster: staticOnly || prepareAnimation), prepareAnimation);
    }

    public static PreviewRoute Plan(string? kind, bool mayRequireHydration, bool forceRaster)
    {
        if (mayRequireHydration)
        {
            if (IsMedia(kind)
                || string.Equals(kind, "unknown", StringComparison.OrdinalIgnoreCase)
                || !PreviewFormatPolicy.UsesCloudParserHost(kind)
                    && !string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(kind, "pdf", StringComparison.OrdinalIgnoreCase))
            {
                return PreviewRoute.CloudMetadata;
            }
        }

        if (IsMedia(kind))
            return PreviewRoute.Media;
        if (PreviewFormatPolicy.UsesParserHost(kind))
            return PreviewRoute.ParserHost;
        return forceRaster ? PreviewRoute.RasterHost : PreviewRoute.NativeThenRaster;
    }

    public static bool IsMedia(string? kind)
        => string.Equals(kind, "video", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "audio", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "media", StringComparison.OrdinalIgnoreCase);
}
