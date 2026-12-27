namespace QuickLook.Next.Core;

public static class PreviewErrorCodes
{
    public const string Unknown = "preview.unknown";
    public const string ContentFailed = "preview.content.failed";
    public const string TimedOut = "preview.timeout";
    public const string ServiceUnavailable = "preview.service.unavailable";
    public const string SurfaceFailed = "preview.surface.failed";
    public const string ImageCodecRequired = "image.codec.required";
    public const string ImageDecodeFailed = "image.decode.failed";
    public const string MediaUnsupported = "media.playback.unsupported";
}

public static class ImageCodecPolicy
{
    public static string? NormalizeFormat(string? extension)
        => extension?.ToLowerInvariant() switch
        {
            ".avif" => "avif",
            ".heic" or ".heif" => "heic",
            ".jxl" => "jxl",
            ".webp" => "webp",
            ".jpg" or ".jpeg" or ".jpe" => "jpeg",
            ".png" => "png",
            ".tif" or ".tiff" => "tiff",
            ".gif" => "gif",
            ".bmp" or ".dib" => "bmp",
            ".ico" => "ico",
            ".svg" => "svg",
            // ".raw" is this policy's own name coming back, as with every other format.
            ".raw" or ".arw" or ".cr2" or ".cr3" or ".dng" or ".nef" or ".orf" or ".pef" or ".raf" or ".rw2" => "raw",
            _ => null,
        };

    public static bool RequiresSystemCodec(string? extension)
        => NormalizeFormat(extension) is "avif" or "heic" or "jxl";

    /// <summary>Camera RAW files are shown through the JPEG preview stored inside them.</summary>
    public static bool IsCameraRaw(string? extension) => NormalizeFormat(extension) is "raw";
}
