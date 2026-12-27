using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal enum PreviewFailureKind { Content, TimedOut, Service, Surface, CodecRequired, DecodeFailed, MediaUnsupported }

/// <summary>A provider in the App knows why the file cannot be shown.</summary>
internal sealed class PreviewFailedException(PreviewFailure failure) : Exception(failure.ErrorCode)
{
    public PreviewFailure Failure { get; } = failure;
}

internal readonly record struct PreviewFailure(
    PreviewFailureKind Kind,
    bool CanRetry,
    string? ReportedFormat = null,
    string? Phase = null,
    string? HostCode = null)
{
    public string ErrorCode => HostCode ?? Kind switch
    {
        PreviewFailureKind.TimedOut => PreviewErrorCodes.TimedOut,
        PreviewFailureKind.Service => PreviewErrorCodes.ServiceUnavailable,
        PreviewFailureKind.Surface => PreviewErrorCodes.SurfaceFailed,
        PreviewFailureKind.MediaUnsupported => PreviewErrorCodes.MediaUnsupported,
        _ => PreviewErrorCodes.ContentFailed,
    };

    // Never display a host message or infer retryability from free-form text.
    public static PreviewFailure FromHost(PreviewError error)
    {
        string? format = ImageCodecPolicy.NormalizeFormat('.' + error.Format);
        var kind = error.Code switch
        {
            PreviewErrorCodes.ImageCodecRequired when format is not null => PreviewFailureKind.CodecRequired,
            PreviewErrorCodes.ImageDecodeFailed => PreviewFailureKind.DecodeFailed,
            PreviewErrorCodes.TimedOut => PreviewFailureKind.TimedOut,
            _ => PreviewFailureKind.Content,
        };
        DiagLog.Write("App", $"host preview error: kind={kind}; format={format ?? "unknown"}");
        return new(kind, false, error.Format, error.Phase, string.IsNullOrWhiteSpace(error.Code) ? null : error.Code);
    }

    public string FormatDisplayName => ImageCodecPolicy.NormalizeFormat('.' + ReportedFormat) switch
    {
        "avif" => "AVIF",
        "heic" => "HEIC/HEIF",
        "jxl" => "JPEG XL",
        string format => format.ToUpperInvariant(),
        _ => "",
    };
}
