namespace QuickLook.Next.Core;

public static partial class NativeAbi
{
    public const ulong ParserHandleInputs =
        HandleText
        | HandleExecutable
        | HandleTorrent
        | HandleSqliteSnapshot
        | HandleArchive
        | HandleOffice
        | HandleEbook
        | HandleArchiveEntry
        | HandleArchiveEntryOutput
        | HandlePackage
        | HandlePackageIcon
        | HandleOfficeLayoutImage
        | HandleOfficePages
        | HandleMail
        | HandlePdfText
        | HandlePdfDocument
        | HandleFont;
    public const ulong RasterHandleInputs = HandleStaticImage | HandleSvg | HandleGif | HandleRasterImage;
    public const int MaxLogicalNameUtf8Bytes = 4 * 255;
    public const int MaxOfficeImageRefUtf8Bytes = 2048;
    public const long MaxOfficeImageSourceBytes = 16L * 1024 * 1024;
    public const int MaxOfficeImageDimension = 2048;
    /// <summary>Different pictures one Office layout may refer to.</summary>
    public const int MaxOfficeImageReferences = 96;
    /// <summary>Pages of one Office document that can be shown.</summary>
    public const int MaxOfficePages = 10_000;
    /// <summary>Office pages one follow-up request may ask for.</summary>
    public const int MaxOfficePagesPerRequest = 32;
    public const long MaxOfficeImagePacketBytes =
        8L + (long)MaxOfficeImageDimension * MaxOfficeImageDimension * 4;
    public const long MaxParserHandleInputBytes = 256L * 1024 * 1024;
    // Archive readers seek across compressed payloads and retain only bounded headers/listing
    // metadata, so they can safely inspect large local archives without mapping the whole file.
    // Executables are read in a few bounded windows and fonts up to a limit of their own, so
    // installers and collections of fonts may be as large too.
    public const long MaxArchiveHandleInputBytes = 16L * 1024 * 1024 * 1024 * 1024;
    public const long MaxSqliteWalBytes = 64L * 1024 * 1024;
    public const long MaxSqliteShmBytes = 4L * 1024 * 1024;
    public const long MaxArchiveEntryOutputBytes = 64L * 1024 * 1024;
    public const long MaxPdfTextInputBytes = 128L * 1024 * 1024;
    /// <summary>Pixels a font's letters may be drawn wide.</summary>
    public const int MaxFontSampleWidth = 1_920;

    /// <summary>The longest file of a kind that ParserHost reads through a HANDLE.</summary>
    public static long MaxHandleInputBytesFor(string? kind)
        => string.Equals(kind, "archive", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "executable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "font", StringComparison.OrdinalIgnoreCase)
                ? MaxArchiveHandleInputBytes
                : MaxParserHandleInputBytes;

    public static void EnsureCompatible(uint actual)
    {
        if (actual != Version)
            throw new InvalidOperationException($"Native ABI mismatch: expected {Version}, received {actual}.");
    }

    public static void EnsureCapabilities(ulong actual, ulong required)
    {
        if ((actual & required) != required)
            throw new InvalidOperationException($"Native capabilities missing: required 0x{required:X}, received 0x{actual:X}.");
    }
}
