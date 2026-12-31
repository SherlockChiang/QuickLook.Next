using System.Text.Json.Serialization;
using QuickLook.Next.Contracts;

namespace QuickLook.Next.Core;

/// <summary>
/// App ⇄ preview-host control-channel messages (line-delimited JSON over a named pipe).
/// Full preview pixels flow through the shared composition surface referenced by
/// <see cref="PreviewSurface"/>. Validated by Spike 1 (see spikes/spike1-composition/SPIKE1_FINDINGS.md).
/// Optional thumbnail sidecars are limited to 96x96 BGRA pixels (36 KiB before JSON encoding).
///
/// Contract invariant: the App accepts at most one terminal Host message per <c>RequestId</c>.
/// It may instead stop waiting because of client cancellation, timeout, disconnect, or service
/// failure; late and duplicate Host terminals are rejected.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(HostReady), "host.ready")]
[JsonDerivedType(typeof(ParserReady), "parser.ready")]
[JsonDerivedType(typeof(ShellBrokerReady), "shell.ready")]
[JsonDerivedType(typeof(PreviewOpen), "preview.open")]
[JsonDerivedType(typeof(PreviewOpenHandle), "preview.open.handle")]
[JsonDerivedType(typeof(PreviewOpenSqliteHandles), "preview.open.sqlite-handles")]
[JsonDerivedType(typeof(PreviewSurface), "preview.surface")]
[JsonDerivedType(typeof(PreviewImageWaveform), "preview.image.waveform")]
[JsonDerivedType(typeof(PreviewImageThumbnail), "preview.image.thumbnail")]
[JsonDerivedType(typeof(PreviewImageRefresh), "preview.image.refresh")]
[JsonDerivedType(typeof(PreviewImageRefreshClose), "preview.image.refresh.close")]
[JsonDerivedType(typeof(PreviewImageRefreshError), "preview.image.refresh.error")]
[JsonDerivedType(typeof(PreviewImageRegionOpen), "preview.image.region.open")]
[JsonDerivedType(typeof(PreviewImageRegionClose), "preview.image.region.close")]
[JsonDerivedType(typeof(PreviewImageRegionError), "preview.image.region.error")]
[JsonDerivedType(typeof(PreviewImageBackdropOpen), "preview.image.backdrop.open")]
[JsonDerivedType(typeof(PreviewImageBackdropReady), "preview.image.backdrop.ready")]
[JsonDerivedType(typeof(PreviewImagePrefetch), "preview.image.prefetch")]
[JsonDerivedType(typeof(PreviewImagePrefetchReady), "preview.image.prefetch.ready")]
[JsonDerivedType(typeof(PreviewNeighborThumbnail), "preview.neighbor.thumbnail")]
[JsonDerivedType(typeof(PreviewNeighborThumbnailReady), "preview.neighbor.thumbnail.ready")]
[JsonDerivedType(typeof(PreviewAudioWaveformOpen), "preview.audio.waveform.open")]
[JsonDerivedType(typeof(PreviewAudioWaveformContinue), "preview.audio.waveform.continue")]
[JsonDerivedType(typeof(PreviewAudioWaveformClose), "preview.audio.waveform.close")]
[JsonDerivedType(typeof(PreviewAudioWaveformReady), "preview.audio.waveform.ready")]
[JsonDerivedType(typeof(PreviewImageMetadataOpen), "preview.image.metadata.open")]
[JsonDerivedType(typeof(PreviewImageMetadataReady), "preview.image.metadata.ready")]
[JsonDerivedType(typeof(PreviewImageMetadataClose), "preview.image.metadata.close")]
[JsonDerivedType(typeof(PreviewSurfaceRelease), "preview.surface.release")]
[JsonDerivedType(typeof(PreviewReady), "preview.ready")]
[JsonDerivedType(typeof(PreviewError), "preview.error")]
[JsonDerivedType(typeof(PreviewResize), "preview.resize")]
[JsonDerivedType(typeof(PreviewPageOpen), "preview.page.open")]
[JsonDerivedType(typeof(PreviewPageClose), "preview.page.close")]
[JsonDerivedType(typeof(PreviewPageError), "preview.page.error")]
[JsonDerivedType(typeof(PdfTextOpenHandle), "pdf.text.open.handle")]
[JsonDerivedType(typeof(PdfTextReady), "pdf.text.ready")]
[JsonDerivedType(typeof(PdfTextClose), "pdf.text.close")]
[JsonDerivedType(typeof(PdfDocumentOpenHandle), "pdf.document.open.handle")]
[JsonDerivedType(typeof(PdfDocumentReady), "pdf.document.ready")]
[JsonDerivedType(typeof(PdfDocumentClose), "pdf.document.close")]
[JsonDerivedType(typeof(PdfPagesOpen), "pdf.pages.open")]
[JsonDerivedType(typeof(PdfPagesReady), "pdf.pages.ready")]
[JsonDerivedType(typeof(PreviewClose), "preview.close")]
[JsonDerivedType(typeof(ArchiveEntryExtract), "archive.entry.extract")]
[JsonDerivedType(typeof(ArchiveEntryExtracted), "archive.entry.extracted")]
[JsonDerivedType(typeof(ArchiveEntryExtractClose), "archive.entry.extract.close")]
[JsonDerivedType(typeof(HeroRasterExtract), "hero.raster.extract")]
[JsonDerivedType(typeof(HeroRasterExtracted), "hero.raster.extracted")]
[JsonDerivedType(typeof(HeroRasterExtractClose), "hero.raster.extract.close")]
[JsonDerivedType(typeof(OfficeImageOpen), "office.image.open")]
[JsonDerivedType(typeof(OfficeImageReady), "office.image.ready")]
[JsonDerivedType(typeof(OfficeImageClose), "office.image.close")]
[JsonDerivedType(typeof(OfficePagesOpen), "office.pages.open")]
[JsonDerivedType(typeof(OfficePagesReady), "office.pages.ready")]
[JsonDerivedType(typeof(OfficePagesClose), "office.pages.close")]
[JsonDerivedType(typeof(PreviewImagePixelsOpen), "preview.image.pixels.open")]
[JsonDerivedType(typeof(PreviewImagePixelsReady), "preview.image.pixels.ready")]
[JsonDerivedType(typeof(PreviewImagePixelsClose), "preview.image.pixels.close")]
[JsonDerivedType(typeof(PreviewPageThumbnailOpen), "preview.page.thumbnail.open")]
[JsonDerivedType(typeof(PreviewImageTextOpen), "preview.image.text.open")]
[JsonDerivedType(typeof(PreviewImageTextReady), "preview.image.text.ready")]
[JsonDerivedType(typeof(PreviewImageTextClose), "preview.image.text.close")]
[JsonDerivedType(typeof(PreviewAnimationFramesOpen), "preview.animation.open")]
[JsonDerivedType(typeof(PreviewAnimationFramesReady), "preview.animation.ready")]
[JsonDerivedType(typeof(PreviewAnimationFramesClose), "preview.animation.close")]
[JsonDerivedType(typeof(ShellThumbnailOpen), "shell.thumbnail.open")]
[JsonDerivedType(typeof(ShellThumbnailReady), "shell.thumbnail.ready")]
[JsonDerivedType(typeof(ShellThumbnailClose), "shell.thumbnail.close")]
public abstract record ControlMessage;

/// <summary>
/// App → Host on connect: authenticates the launch. AppProcessId is identity metadata checked against
/// the named-pipe server PID; the host never opens the App process or duplicates handles into it.
/// </summary>
public sealed record Hello(int AppProcessId, string SessionToken) : ControlMessage;

/// <summary>Host → App once ready. AdapterLuid must match the App's compositor adapter for sharing.</summary>
public sealed record HostReady(long AdapterLuid) : ControlMessage
{
    /// <summary>Optional capability reported by newer RasterHost builds; absent means unsupported.</summary>
    public bool HdrScRgbSurfaceSupported { get; init; }
    public bool ImageRefreshSupported { get; init; }
    public bool ImagePrefetchSupported { get; init; }
    public bool NeighborThumbnailSupported { get; init; }
    public bool AudioWaveformSupported { get; init; }
    public bool ImageRegionSupported { get; init; }
    public bool ImageBackdropSupported { get; init; }
}

/// <summary>ParserHost → App after the authenticated handshake completes.</summary>
public sealed record ParserReady : ControlMessage;

/// <summary>ShellBroker → App after the authenticated handshake completes.</summary>
public sealed record ShellBrokerReady : ControlMessage;

/// <summary>App → Host: open a path. Used for cloud fail-closed metadata and compatibility paths.</summary>
public sealed record PreviewOpen(string RequestId, string Path, FileProbe Probe) : ControlMessage
{
    public uint TargetWidth { get; init; }
    public uint TargetHeight { get; init; }
    public bool PrepareAnimation { get; init; }
    /// <summary>True when the App window is currently on an HDR-capable display.</summary>
    public bool HdrDisplayEnabled { get; init; }
}

/// <summary>App → preview host: open the exact read-only file object duplicated into the host.</summary>
public sealed record PreviewOpenHandle(
    string RequestId, long SourceHandle, long SourceLength, string LogicalPath, FileProbe Probe) : ControlMessage
{
    public uint TargetWidth { get; init; }
    public uint TargetHeight { get; init; }
    public bool PrepareAnimation { get; init; }
    /// <summary>True when the App window is currently on an HDR-capable display.</summary>
    public bool HdrDisplayEnabled { get; init; }
    /// <summary>
    /// RasterHost images only: the App still shows this request from a host that ended. Keep the file
    /// for later requests, decode nothing now, and send no reply on success.
    /// </summary>
    public bool RetainOnly { get; init; }
}

/// <summary>
/// App → ParserHost: open one exact SQLite input plus optional WAL/SHM companions already
/// duplicated into the host. An absent companion is represented only by the tuple (0, 0).
/// </summary>
public sealed record PreviewOpenSqliteHandles(
    string RequestId,
    long MainHandle,
    long MainLength,
    long WalHandle,
    long WalLength,
    long ShmHandle,
    long ShmLength,
    string LogicalPath,
    FileProbe Probe) : ControlMessage;

/// <summary>
/// RasterHost → App: a host-local composition handle value. The App pulls a duplicate through its
/// existing RasterHost process handle, then acknowledges so the host can close its transfer handle.
/// </summary>
public sealed record PreviewSurface(
    string RequestId, long SharedHandle, uint Width, uint Height, double Dpi, string Format,
    int PageIndex = -1, long PageGeneration = 0) : ControlMessage
{
    public string TransferId { get; init; } = "";
    public ImageWaveform? Waveform { get; init; }

    /// <summary>
    /// True only for a producer-validated FP16 scRGB surface. Older peers omit
    /// this field and remain SDR-compatible.
    /// </summary>
    public bool? IsHdr { get; init; }
    /// <summary>Zero for the initial image; positive for a display-policy refresh.</summary>
    public long ImageGeneration { get; init; }
    /// <summary>Positive only for the reply to a <see cref="PreviewImageRegionOpen"/>.</summary>
    public long RegionGeneration { get; init; }
    /// <summary>Whether what lies behind a whole image shows through it. Pages and regions do not say.</summary>
    public bool HasTransparency { get; init; }
}

/// <summary>Re-render a retained image HANDLE without reopening its logical path.</summary>
public sealed record PreviewImageRefresh(string RequestId, long ImageGeneration, bool HdrDisplayEnabled) : ControlMessage
{
    /// <summary>
    /// Optional larger decode box for zoomed views, within <see cref="PreviewRasterBudget"/>.
    /// Zero keeps the box of the original open; older peers omit both fields.
    /// </summary>
    public uint TargetWidth { get; init; }
    public uint TargetHeight { get; init; }
}

/// <summary>Cancel/release one refresh after its surface is discarded or replaced.</summary>
public sealed record PreviewImageRefreshClose(string RequestId, long ImageGeneration) : ControlMessage;

public sealed record PreviewImageRefreshError(string RequestId, long ImageGeneration) : ControlMessage;

/// <summary>
/// App → RasterHost: decode only the visible part of the retained image HANDLE at up to its own
/// resolution. The reply is a <see cref="PreviewSurface"/> with the same generation, shown on top of
/// the whole-image surface, or a <see cref="PreviewImageRegionError"/>. A newer region replaces it.
/// </summary>
public sealed record PreviewImageRegionOpen(
    string RequestId, long RegionGeneration, bool HdrDisplayEnabled, ImageRegion Region) : ControlMessage;

/// <summary>Cancel/release one region after its surface is discarded or replaced.</summary>
public sealed record PreviewImageRegionClose(string RequestId, long RegionGeneration) : ControlMessage;

public sealed record PreviewImageRegionError(string RequestId, long RegionGeneration) : ControlMessage;

/// <summary>
/// App → RasterHost: share one <see cref="ImageBackdropPattern"/>, which does not belong to any preview.
/// Behind the surface of a transparent image the App can only show another shared surface.
/// </summary>
public sealed record PreviewImageBackdropOpen(string RequestId, ImageBackdropKind Kind) : ControlMessage;

/// <summary>The handle is transferred like that of a <see cref="PreviewSurface"/>.</summary>
public sealed record PreviewImageBackdropReady(string RequestId, long SharedHandle, string TransferId) : ControlMessage;

/// <summary>
/// App → RasterHost: decode a neighboring image ahead of time. This never replaces the active
/// preview; a later open of the same file object and target box can reuse the decoded pixels.
/// </summary>
public sealed record PreviewImagePrefetch(
    string RequestId, long SourceHandle, long SourceLength, string LogicalPath, FileProbe Probe) : ControlMessage
{
    public uint TargetWidth { get; init; }
    public uint TargetHeight { get; init; }
    public bool HdrDisplayEnabled { get; init; }
}

/// <summary>RasterHost → App: the only reply to a prefetch. A failed one is not a preview error.</summary>
public sealed record PreviewImagePrefetchReady(string RequestId, bool Decoded) : ControlMessage;

/// <summary>
/// App → RasterHost: make a thumbnail of an image that Windows has none for, or of the first page of a
/// PDF. Like a prefetch, this never replaces the active preview.
/// </summary>
public sealed record PreviewNeighborThumbnail(
    string RequestId, long SourceHandle, long SourceLength, string LogicalPath, FileProbe Probe) : ControlMessage
{
    /// <summary>The longer side of the picture. Zero asks only for the size of the image itself.</summary>
    public int Edge { get; init; } = PreviewImageThumbnail.MaxEdge;
}

/// <summary>RasterHost → App: the only reply to a thumbnail request; null when there is none.</summary>
public sealed record PreviewNeighborThumbnailReady(string RequestId, PreviewImageThumbnail? Thumbnail) : ControlMessage
{
    /// <summary>The size of the image itself, or zero if it is not known or the file is no image.</summary>
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
}

/// <summary>
/// App → RasterHost: measure the loudness of an audio file around the moment that the App plays. The
/// host keeps the file open until its end, a close, or another preview.
/// </summary>
public sealed record PreviewAudioWaveformOpen(
    string RequestId, string WaveformId, long SourceHandle, long SourceLength, string LogicalPath,
    long StartMilliseconds) : ControlMessage;

/// <summary>App → RasterHost: measure what follows the last levels of the open waveform.</summary>
public sealed record PreviewAudioWaveformContinue(string RequestId, string WaveformId) : ControlMessage;

/// <summary>App → RasterHost: the waveform is no longer shown; release its file. There is no reply.</summary>
public sealed record PreviewAudioWaveformClose(string WaveformId) : ControlMessage;

/// <summary>
/// RasterHost → App: the only reply to an open or a continue. Null when Windows cannot decode the file
/// or the waveform is not open any more.
/// </summary>
public sealed record PreviewAudioWaveformReady(string RequestId, AudioLevels? Levels) : ControlMessage;

/// <summary>Loudness of consecutive moments. The first index counts from the beginning of the file.</summary>
public sealed record AudioLevels(long First, byte[] Values, bool Ended)
{
    public const int PerSecond = 40;
    public const int MaxCount = 2048;

    public bool IsValid() => First >= 0 && Values is { Length: <= MaxCount } && (Values.Length > 0 || Ended);

    /// <summary>The square root keeps quiet passages apart in a byte. Loudness goes from 0 to 1.</summary>
    public static byte Encode(double loudness)
        => (byte)Math.Round(Math.Sqrt(Math.Clamp(loudness, 0, 1)) * byte.MaxValue);

    public static double Decode(byte level) => Math.Pow((double)level / byte.MaxValue, 2);
}

/// <summary>Bounded RGB density scope derived from decoded pixels; channels are planar and row-major.</summary>
public sealed record ImageWaveform(int Width, int Height, byte[] RgbDensity);

/// <summary>RasterHost → App: optional image analysis computed after the first surface is published.</summary>
public sealed record PreviewImageWaveform(string RequestId, ImageWaveform Waveform) : ControlMessage;

/// <summary>RasterHost → App: bounded presentation pixels from the already-decoded current image.</summary>
public sealed record PreviewImageThumbnail(string RequestId, int Width, int Height, byte[] Bgra) : ControlMessage
{
    public const int MaxEdge = 96;

    /// <summary>The longer side of a picture for a file grid.</summary>
    public const int TileEdge = 256;

    public bool HasValidPixels(int maxEdge = MaxEdge)
        => Width > 0 && Width <= maxEdge && Height > 0 && Height <= maxEdge
            && Bgra is not null && Bgra.Length == Width * Height * 4;
}

/// <summary>
/// App → RasterHost: read optional metadata from an already-open exact image HANDLE. The child
/// request carries no path and fails closed when the retained parent is unavailable.
/// </summary>
public sealed record PreviewImageMetadataOpen(
    string RequestId,
    string PreviewRequestId) : ControlMessage;

/// <summary>RasterHost → App: bounded metadata from the exact retained parent image object.</summary>
public sealed record PreviewImageMetadataReady(
    string RequestId,
    string PreviewRequestId,
    ImageMetadata Metadata) : ControlMessage;

/// <summary>App → RasterHost: cancel or release an image-metadata child request.</summary>
public sealed record PreviewImageMetadataClose(string RequestId) : ControlMessage;

/// <summary>App → RasterHost: the host-local surface handle was copied or rejected and can be closed.</summary>
public sealed record PreviewSurfaceRelease(string TransferId) : ControlMessage;

/// <summary>Host → App: terminal success for a RequestId.</summary>
public sealed record PreviewReady(
    string RequestId, string Kind, string Title, double PreferredWidth, double PreferredHeight) : ControlMessage
{
    /// <summary>Original pixel size of an image, or the display size of a video; zero when unknown.</summary>
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public int PageCount { get; init; }
    public double PageWidth { get; init; }
    public double PageHeight { get; init; }
    public PdfPageGeometry[]? PdfPageGeometries { get; init; }
    public string? TextContent { get; init; }
    public string? TextFormat { get; init; }
    public string? TextLanguage { get; init; }
    public string? MediaPath { get; init; }
    /// <summary>The media file has sound but no picture, so its waveform is shown instead.</summary>
    public bool ShowsWaveform { get; init; }
    /// <summary>Length of a media file in seconds; zero when unknown.</summary>
    public double DurationSeconds { get; init; }
    /// <summary>Frames per second of a video; zero when unknown.</summary>
    public double FrameRate { get; init; }
    /// <summary>Codecs of a media file, as the user knows them.</summary>
    public string? CodecText { get; init; }
    public PreviewListing? Listing { get; init; }
    public PreviewTable? Table { get; init; }
    public PreviewMarkdown? Markdown { get; init; }
    /// <summary>A few facts about a file whose content is not shown.</summary>
    public PreviewCard? Card { get; init; }
    public OfficeLayout? OfficeLayout { get; init; }
}

/// <summary>Logical dimensions of one PDF page, in the PDF renderer's native units.</summary>
public readonly record struct PdfPageGeometry(double Width, double Height);

/// <summary>Host → App: terminal failure for a RequestId.</summary>
public sealed record PreviewError(string RequestId, string Message) : ControlMessage
{
    public const string StableFailureMessage = "Preview failed.";

    public string? Code { get; init; }
    public string? Format { get; init; }
    public string? Phase { get; init; }

    public static PreviewError InternalFailure(
        string requestId,
        string phase,
        string? format = null)
        => new(requestId, StableFailureMessage)
        {
            Code = PreviewErrorCodes.ContentFailed,
            Format = PreviewFailureDiagnostics.NormalizeFormat(format),
            Phase = PreviewFailureDiagnostics.NormalizePhase(phase),
        };
}

/// <summary>App → Host: the preview region resized; host reallocates and emits a fresh PreviewSurface.</summary>
public sealed record PreviewResize(string RequestId, uint Width, uint Height, double Dpi) : ControlMessage;

/// <summary>App → Host: render one page from an already-open document preview.</summary>
public sealed record PreviewPageOpen(string RequestId, int PageIndex, long PageGeneration, double Scale) : ControlMessage;

/// <summary>App → Host: a page scrolled out of the keep-alive window; release its GPU surface.</summary>
public sealed record PreviewPageClose(string RequestId, int PageIndex, long PageGeneration) : ControlMessage;

/// <summary>Host → App: one requested page failed before publishing a surface.</summary>
public sealed record PreviewPageError(
    string RequestId, int PageIndex, long PageGeneration, bool TimedOut, string Message) : ControlMessage;

/// <summary>
/// App → ParserHost: lazily extract bounded text from the exact PDF object duplicated into the
/// host. The receiving host adopts SourceHandle before validating the remaining fields.
/// </summary>
public sealed record PdfTextOpenHandle(
    string RequestId, long SourceHandle, long SourceLength, string LogicalPath) : ControlMessage;

/// <summary>ParserHost → App: bounded page-mapped PDF text suitable for search and copy.</summary>
public sealed record PdfTextReady(
    string RequestId, PdfTextDocument Document) : ControlMessage;

/// <summary>App → ParserHost: cancel an in-flight PDF text extraction.</summary>
public sealed record PdfTextClose(string RequestId) : ControlMessage;

public sealed record PdfTextDocument(
    string Status,
    int PageCount,
    PdfTextPage[] Pages,
    bool Truncated,
    int FailedPages);

public sealed record PdfTextPage(int PageIndex, string Text, bool Truncated);

/// <summary>
/// App → ParserHost: keep a PDF parsed for its table of contents and the places of its text. The
/// receiving host adopts SourceHandle before validating the remaining fields, and closes it as soon
/// as the document is parsed.
/// </summary>
public sealed record PdfDocumentOpenHandle(
    string RequestId, long SourceHandle, long SourceLength, string LogicalPath) : ControlMessage;

/// <summary>ParserHost → App: the document is open until the App closes this request.</summary>
public sealed record PdfDocumentReady(string RequestId, PdfDocumentInfo Document) : ControlMessage;

/// <summary>App → ParserHost: free an open PDF, or stop loading it.</summary>
public sealed record PdfDocumentClose(string RequestId) : ControlMessage;

/// <summary>App → ParserHost: read the text of some pages of an open PDF.</summary>
public sealed record PdfPagesOpen(
    string RequestId, string DocumentRequestId, int FirstPageIndex, int PageCount) : ControlMessage;

/// <summary>
/// ParserHost → App: the pages, from the first one asked for. There may be fewer than asked for when
/// they have much text, and none when the document ends before them.
/// </summary>
public sealed record PdfPagesReady(string RequestId, PdfPageText[] Pages) : ControlMessage;

public sealed record PdfDocumentInfo(int PageCount, PdfOutlineItem[] Outline, bool IsOutlineTruncated);

/// <summary>A title in the table of contents.</summary>
/// <param name="PageIndex">Null when the title leads nowhere in this document.</param>
/// <param name="Top">How far down that page, in points.</param>
/// <param name="IsOpen">Whether the document wants the titles below it to be seen at first.</param>
public sealed record PdfOutlineItem(string Title, int Level, int? PageIndex, double? Top, bool IsOpen);

/// <summary>The text of a page, which is the same that <see cref="PdfTextPage"/> has for search.</summary>
/// <param name="Width">In points, as the page is shown.</param>
public sealed record PdfPageText(
    int PageIndex, double Width, double Height, string Text, PdfTextLine[] Lines, bool Truncated, bool Failed);

/// <summary>
/// Text on one line of a page. All sizes are in hundredths of a point from the top left corner of the
/// page. The box of the line starts at X, Y and goes along the direction, with its height to the right
/// hand of it, which is down for ordinary text.
/// </summary>
/// <param name="Start">Where the line starts in the text of the page.</param>
/// <param name="Advances">How wide each UTF-16 code unit is.</param>
/// <param name="Direction">Ten thousand long. Null for ordinary text, which goes to the right.</param>
public sealed record PdfTextLine(int Start, int X, int Y, int Height, int[] Advances, int[]? Direction);

/// <summary>App → Host: tear down a preview.</summary>
public sealed record PreviewClose(string RequestId) : ControlMessage;

/// <summary>
/// App → ParserHost: extract one archive listing entry directly into an App-owned bounded output
/// file HANDLE. OutputHandle is transferred to ParserHost, which must adopt it before validation.
/// </summary>
public sealed record ArchiveEntryExtract(
    string RequestId,
    string ArchivePath,
    string EntryPath,
    long OutputHandle,
    long OutputCapacity) : ControlMessage
{
    /// <summary>
    /// For a local HANDLE preview, identifies the parent source retained by ParserHost. When present,
    /// ParserHost must fail closed if that exact parent is unavailable and must not fall back to ArchivePath.
    /// </summary>
    public string? ParentPreviewRequestId { get; init; }
}

/// <summary>
/// ParserHost → App: terminal successful archive entry extraction. The bytes already reside in the
/// App-owned output object supplied by <see cref="ArchiveEntryExtract"/>.
/// </summary>
public sealed record ArchiveEntryExtracted(
    string RequestId, long FileLength, string LogicalName) : ControlMessage;

/// <summary>App → ParserHost: cancel an archive entry extraction.</summary>
public sealed record ArchiveEntryExtractClose(string RequestId) : ControlMessage;

/// <summary>
/// App → ParserHost: extract a package icon, an Office embedded image, or the letters of a font into a
/// bounded temp raster.
/// </summary>
public sealed record HeroRasterExtract(string RequestId, string Path, string Kind) : ControlMessage
{
    public string? ParentPreviewRequestId { get; init; }
    /// <summary>Pixels the letters of a font are drawn wide. Other rasters have a size of their own.</summary>
    public int TargetWidth { get; init; }
}

/// <summary>
/// ParserHost → App: a bounded BGRA raster is ready in a host-owned anonymous section.
/// The App duplicates a read-only section handle and acknowledges consumption with close.
/// </summary>
public sealed record HeroRasterExtracted(string RequestId, long SectionHandle, long PacketLength, int Width, int Height) : ControlMessage;

/// <summary>App → ParserHost: release a hero-raster section after the App has consumed it.</summary>
public sealed record HeroRasterExtractClose(string RequestId) : ControlMessage;

/// <summary>
/// App → ParserHost: decode one image referenced by an already-open Office preview. The parent
/// request binds ImageRef to the exact retained package HANDLE and prevents path fallback.
/// </summary>
public sealed record OfficeImageOpen(
    string RequestId,
    string ParentPreviewRequestId,
    string ImageRef,
    uint TargetWidth,
    uint TargetHeight) : ControlMessage;

/// <summary>
/// ParserHost → App: a bounded BGRA raster is ready in a host-owned anonymous section.
/// The App duplicates a read-only section handle and acknowledges consumption with close.
/// </summary>
public sealed record OfficeImageReady(
    string RequestId,
    long SectionHandle,
    long PacketLength,
    int Width,
    int Height) : ControlMessage;

/// <summary>App → ParserHost: release or cancel an Office-image section request.</summary>
public sealed record OfficeImageClose(string RequestId) : ControlMessage;

/// <summary>
/// App → ParserHost: lay out more pages of an already-open Office preview. The first page is number
/// one. The parent request binds the pages to its retained package HANDLE and prevents path fallback.
/// </summary>
public sealed record OfficePagesOpen(
    string RequestId,
    string ParentPreviewRequestId,
    int FirstPage,
    int PageCount) : ControlMessage;

/// <summary>
/// ParserHost → App: the pages, from the first one asked for. There may be fewer than asked for when
/// they would outgrow one message, and none when the document ends before them.
/// </summary>
public sealed record OfficePagesReady(string RequestId, OfficeLayout Layout) : ControlMessage;

/// <summary>App → ParserHost: stop laying out Office pages.</summary>
public sealed record OfficePagesClose(string RequestId) : ControlMessage;

/// <summary>App → RasterHost: decode animation frames for the currently open parent preview.</summary>
public sealed record PreviewAnimationFramesOpen(
    string RequestId, string PreviewRequestId, uint TargetWidth, uint TargetHeight) : ControlMessage;

/// <summary>
/// RasterHost → App: a bounded animation frame packet is ready in a host-owned anonymous section.
/// The App duplicates a read-only section handle and acknowledges consumption with close.
/// </summary>
public sealed record PreviewAnimationFramesReady(
    string RequestId,
    string PreviewRequestId,
    long SectionHandle,
    int FrameCount,
    int Width,
    int Height,
    long PacketLength,
    bool IsTruncated = false) : ControlMessage;

/// <summary>App → RasterHost: release an animation section after consumption.</summary>
public sealed record PreviewAnimationFramesClose(string RequestId) : ControlMessage;

/// <summary>App → RasterHost: decode the displayed image, or a part of it, at full size for the clipboard.</summary>
public sealed record PreviewImagePixelsOpen(
    string RequestId, string PreviewRequestId, ImageRegion? Region = null) : ControlMessage;

/// <summary>
/// RasterHost → App: premultiplied BGRA rows, top first, in a host-owned anonymous section of
/// exactly Width × Height × 4 bytes. The App acknowledges consumption with close.
/// </summary>
public sealed record PreviewImagePixelsReady(
    string RequestId, string PreviewRequestId, long SectionHandle, int Width, int Height) : ControlMessage;

/// <summary>
/// App → RasterHost: draw a page of the shown PDF small enough for this many pixels. The answer and its
/// release are those of a copied image. The pages that are read come first.
/// </summary>
public sealed record PreviewPageThumbnailOpen(
    string RequestId, string PreviewRequestId, int PageIndex, int MaxWidth, int MaxHeight) : ControlMessage;

/// <summary>App → RasterHost: release the copied pixels or stop decoding them.</summary>
public sealed record PreviewImagePixelsClose(string RequestId) : ControlMessage;

/// <summary>App → RasterHost: recognize the text in a part of the displayed image.</summary>
/// <param name="QuarterTurns">How the image is turned clockwise on screen, so that its text is upright.</param>
public sealed record PreviewImageTextOpen(
    string RequestId, string PreviewRequestId, ImageRegion Region, int QuarterTurns) : ControlMessage;

/// <summary>RasterHost → App: the text, or null when Windows has no language to recognize text in.</summary>
public sealed record PreviewImageTextReady(
    string RequestId, string PreviewRequestId, ImageText? Text) : ControlMessage;

/// <summary>App → RasterHost: stop recognizing text.</summary>
public sealed record PreviewImageTextClose(string RequestId) : ControlMessage;

/// <summary>App → ShellBroker: request one bounded thumbnail for an explicit compatibility path.</summary>
public sealed record ShellThumbnailOpen(string RequestId, string Path, int Size) : ControlMessage;

/// <summary>ShellBroker → App: a bounded BGRA packet in broker-owned temporary storage.</summary>
public sealed record ShellThumbnailReady(
    string RequestId, long FileHandle, long PacketLength, int Width, int Height) : ControlMessage;

/// <summary>App → ShellBroker: release a thumbnail packet or cancel its extraction.</summary>
public sealed record ShellThumbnailClose(string RequestId) : ControlMessage;
