using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewFailureTests
{
    [Fact]
    public void HostTimeoutUsesLocalizedTimeoutInsteadOfADecodeFailure()
    {
        var failure = PreviewFailure.FromHost(new PreviewError("request", "ignored")
        {
            Code = PreviewErrorCodes.TimedOut,
            Phase = "image-decode",
        });

        Assert.Equal(PreviewFailureKind.TimedOut, failure.Kind);
        Assert.Equal(PreviewErrorCodes.TimedOut, failure.ErrorCode);
        Assert.Equal("image-decode", failure.Phase);
        Assert.False(failure.CanRetry);
    }

    [Fact]
    public void AnUnplayableFileHasItsOwnStableCode()
        => Assert.Equal(PreviewErrorCodes.MediaUnsupported, new PreviewFailure(PreviewFailureKind.MediaUnsupported, false).ErrorCode);

    [Theory]
    [InlineData("HEIF", "HEIC/HEIF")]
    [InlineData("jxl", "JPEG XL")]
    [InlineData("avif", "AVIF")]
    public void CodecFailureUsesKnownFormatAndPreservesDiagnosticFields(string format, string display)
    {
        var failure = PreviewFailure.FromHost(new PreviewError("request", "timeout")
        {
            Code = PreviewErrorCodes.ImageCodecRequired,
            Format = format,
            Phase = "image-decode",
        });

        Assert.Equal(PreviewFailureKind.CodecRequired, failure.Kind);
        Assert.Equal(display, failure.FormatDisplayName);
        Assert.Equal(PreviewErrorCodes.ImageCodecRequired, failure.ErrorCode);
        Assert.Equal(format, failure.ReportedFormat);
        Assert.Equal("image-decode", failure.Phase);
        Assert.False(failure.CanRetry);
    }

    [Theory]
    [InlineData(null, "avif")]
    [InlineData("unexpected", "avif")]
    [InlineData(PreviewErrorCodes.ImageCodecRequired, "unknown")]
    public void HostMessageCannotSelectAFailureOrEnableRetry(string? code, string format)
    {
        var failure = PreviewFailure.FromHost(new PreviewError("request", "image.codec.required timeout")
        {
            Code = code,
            Format = format,
        });

        Assert.Equal(PreviewFailureKind.Content, failure.Kind);
        Assert.Equal(code ?? PreviewErrorCodes.ContentFailed, failure.ErrorCode);
        Assert.False(failure.CanRetry);
    }
}
