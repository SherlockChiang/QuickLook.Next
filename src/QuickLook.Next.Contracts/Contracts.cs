using System.Text.Json.Serialization;

namespace QuickLook.Next.Contracts;

/// <summary>
/// Cheap, host-produced facts about a file. Produced by the Rust native layer (type/magic/metadata)
/// and shipped to preview components; providers consume it for routing/CanHandle and never redo shell/IO probing.
/// <see cref="MagicPrefix"/> is a small immutable-by-convention prefix snapshot; hot-path probing should not
/// mutate or retain the backing array beyond the current preview request.
/// </summary>
public sealed record FileProbe(string Path, string Extension, byte[] MagicPrefix)
{
    /// <summary>Coarse type from the native layer: folder | image | pdf | text | archive | binary | unknown.</summary>
    public string Kind { get; init; } = "unknown";
    public long Size { get; init; }
    public long ModifiedUnix { get; init; }
    /// <summary>True/false when the native probe knows; null for old native builds or an unknown scan.</summary>
    public bool? IsAnimated { get; init; }
}

/// <summary>
/// Legacy .NET plugin result. The default preview hot path uses Rust/native JSON, Rust/native raster
/// buffers, and RasterHost shared surfaces instead of this large managed payload contract.
/// </summary>
public sealed record PreviewResult(string Kind, string Title)
{
    /// <summary>Provider's preferred initial size in DIPs, if any.</summary>
    public double PreferredWidth { get; init; }
    public double PreferredHeight { get; init; }

    /// <summary>
    /// Legacy plugin-only decoded pixels: premultiplied BGRA, row-major, stride =
    /// <see cref="PixelWidth"/> * 4. Null = info-only. New raster preview paths should use the
    /// native raster ABI plus shared surfaces to avoid LOH-sized managed arrays.
    /// </summary>
    [Obsolete("Legacy .NET plugin-only payload. Use Rust/native raster ABI plus shared surfaces for hot paths.")]
    public byte[]? Bgra { get; init; }
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }

    /// <summary>Text preview payload, capped by the provider. Null means this is not a text preview.</summary>
    public string? Text { get; init; }
    public string? TextFormat { get; init; }
    public string? TextLanguage { get; init; }

    /// <summary>Full path to a media file the host should pass back for playback (video/audio). Null = not a media file.</summary>
    public string? MediaPath { get; init; }

    /// <summary>Structured file/folder listing for archive and directory previews.</summary>
    public PreviewListing? Listing { get; init; }

    /// <summary>Structured delimited table preview produced by the Rust native parser.</summary>
    public PreviewTable? Table { get; init; }

    /// <summary>Structured Markdown AST produced by the Rust native parser and rendered by WinUI.</summary>
    public PreviewMarkdown? Markdown { get; init; }

    /// <summary>
    /// Approximate Office document layout produced by the Rust native parser. This is a preview model,
    /// not a full Office rendering engine; PPT/XLSX favor usable layout reconstruction over perfect parity.
    /// </summary>
    public OfficeLayout? OfficeLayout { get; init; }
}

public sealed record OfficeLayout(string LayoutKind)
{
    public double Width { get; init; }
    public double Height { get; init; }
    /// <summary>Pages that can be shown. <see cref="Pages"/> may hold only some of them.</summary>
    public int RepresentedPageCount { get; init; }
    public int TotalPageCount { get; init; }
    public int PageLimit { get; init; }
    /// <summary>The page counts were estimated because laying out the whole file takes longer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TotalIsEstimate { get; init; }
    /// <summary>Sizes of all pages in order, when they differ from <see cref="Width"/> and <see cref="Height"/>.</summary>
    public OfficePageSize[]? PageSizes { get; init; }
    public OfficePage[] Pages { get; init; } = [];
    /// <summary>Artwork that several pages share, such as a slide master's.</summary>
    public OfficeLayer[]? Layers { get; init; }
}

/// <summary>A run of equally large pages.</summary>
public sealed record OfficePageSize(int Count, double Width, double Height);

public sealed record OfficeLayer
{
    public OfficeLayoutItem[] Items { get; init; } = [];
}

public sealed record OfficePage(string Title)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Simplified { get; init; }
    public int Index { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public string? BackgroundColor { get; init; }
    public OfficeGradient? BackgroundGradient { get; init; }
    public int FreezeRows { get; init; }
    public int FreezeColumns { get; init; }
    public OfficeCell[] Cells { get; init; } = [];
    public OfficeLayoutItem[] Items { get; init; } = [];
    /// <summary>The entry of <see cref="OfficeLayout.Layers"/> drawn below this page's items.</summary>
    public int? Layer { get; init; }
    /// <summary>Distances from the page edges to the flowing text: left, top, right, bottom.</summary>
    public double[]? Margins { get; init; }
    /// <summary>Text that flows from the top margin. The page grows when it needs more room.</summary>
    public OfficeBlock[]? Blocks { get; init; }
    public OfficeBlock[]? Header { get; init; }
    public OfficeBlock[]? Footer { get; init; }
    /// <summary>Distances from the top edge to the header and from the bottom edge to the footer.</summary>
    public double[]? HeaderFooterDistance { get; init; }
}

public sealed record OfficeCell(int Row, int Column, string Text)
{
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public int RowSpan { get; init; } = 1;
    public int ColumnSpan { get; init; } = 1;
    public string? NumberFormat { get; init; }
    public string? FillColor { get; init; }
    public string? TextColor { get; init; }
    public string? HorizontalAlignment { get; init; }
    public string? VerticalAlignment { get; init; }
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public double? FontSize { get; init; }
    public bool WrapText { get; init; }
}

public sealed record OfficeLayoutItem(string Kind)
{
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ZIndex { get; init; }
    public string? Text { get; init; }
    public string? Shape { get; init; }
    public string? PlaceholderType { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Bold { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Italic { get; init; }
    public double? FontSize { get; init; }
    public string? FillColor { get; init; }
    public string? StrokeColor { get; init; }
    public string? ImageName { get; init; }
    public string? MimeType { get; init; }
    /// <summary>
    /// Normalized package-relative image identifier. New native parsers emit this instead of
    /// embedding image bytes in the control-channel JSON.
    /// </summary>
    public string? ImageRef { get; init; }
    /// <summary>Compressed byte length of the referenced package entry, or zero when unavailable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long ImageByteLength { get; init; }
    /// <summary>Legacy inline payload retained for compatibility with older native parsers.</summary>
    public string? ImageBase64 { get; init; }
    /// <summary>Clockwise degrees around the item's centre.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Rotation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FlipHorizontal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FlipVertical { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double CornerRadius { get; init; }
    /// <summary>Outline inside the item's own box: F0 or F1, then M, L, C and Z commands.</summary>
    public string? Path { get; init; }
    public OfficeGradient? Gradient { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double StrokeWidth { get; init; }
    public string? StrokeDash { get; init; }
    /// <summary>Fractions cut from the picture's left, top, right and bottom.</summary>
    public double[]? Crop { get; init; }
    public double? Opacity { get; init; }
    public OfficeBlock[]? Blocks { get; init; }
    /// <summary>Space between the item's edges and its text: left, top, right, bottom.</summary>
    public double[]? Inset { get; init; }
    public string? VerticalAlignment { get; init; }
    public string? TextDirection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoWrap { get; init; }
    /// <summary>Drawn below the page's flowing text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BehindText { get; init; }
}

public sealed record OfficeGradient
{
    /// <summary>Clockwise degrees from left to right; absent for a radial gradient.</summary>
    public double? Angle { get; init; }
    public OfficeGradientStop[] Stops { get; init; } = [];
}

public sealed record OfficeGradientStop(double Offset, string Color);

/// <summary>One piece of flowing Office content. Exactly one of the properties is set.</summary>
public sealed record OfficeBlock
{
    public OfficeParagraph? Paragraph { get; init; }
    public OfficeTable? Table { get; init; }
    public OfficeColumns? Columns { get; init; }
    public OfficeDrawing? Drawing { get; init; }
}

/// <summary>Positioned items that take exactly this much room in the flow.</summary>
public sealed record OfficeDrawing
{
    public double Width { get; init; }
    /// <summary>Zero when the items float over the text that follows.</summary>
    public double Height { get; init; }
    public string? Alignment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Indent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double SpaceBefore { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double SpaceAfter { get; init; }
    public OfficeLayoutItem[] Items { get; init; } = [];
}

public sealed record OfficeColumns
{
    public double Gap { get; init; }
    public OfficeBlock[][] Columns { get; init; } = [];
}

public sealed record OfficeRun(string Text)
{
    public double FontSize { get; init; }
    /// <summary>Font families to try in order, separated by commas.</summary>
    public string? Font { get; init; }
    public string? Color { get; init; }
    public string? Highlight { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Bold { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Italic { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Underline { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Strike { get; init; }
}

public sealed record OfficeParagraph
{
    public OfficeRun[] Runs { get; init; } = [];
    /// <summary>Text a tab stop moves to the middle of the line.</summary>
    public OfficeRun[]? CenterRuns { get; init; }
    /// <summary>Text a tab stop moves to the end of the line.</summary>
    public OfficeRun[]? EndRuns { get; init; }
    /// <summary>Dots lead from the text to <see cref="EndRuns"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Leader { get; init; }
    public OfficeRun? Bullet { get; init; }
    public string? Alignment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Left { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Right { get; init; }
    /// <summary>Extra indent of the first line; negative hangs it out to the left.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double FirstLine { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double SpaceBefore { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double SpaceAfter { get; init; }
    /// <summary>Zero keeps the font's own line height.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double LineHeight { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LineHeightExact { get; init; }
    public string? FillColor { get; init; }
    /// <summary>Left, top, right and bottom lines.</summary>
    public OfficeBorder?[]? Borders { get; init; }
}

public sealed record OfficeBorder(string Color, double Width);

public sealed record OfficeTable
{
    public double[] ColumnWidths { get; init; } = [];
    public OfficeTableRow[] Rows { get; init; } = [];
    public string? Alignment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Indent { get; init; }
}

public sealed record OfficeTableRow
{
    public double MinHeight { get; init; }
    public OfficeTableCell[] Cells { get; init; } = [];
}

public sealed record OfficeTableCell
{
    public int Column { get; init; }
    public int ColumnSpan { get; init; } = 1;
    public int RowSpan { get; init; } = 1;
    /// <summary>Left, top, right, bottom.</summary>
    public double[]? Padding { get; init; }
    public string? FillColor { get; init; }
    /// <summary>Left, top, right and bottom lines.</summary>
    public OfficeBorder?[]? Borders { get; init; }
    public string? VerticalAlignment { get; init; }
    public OfficeBlock[] Blocks { get; init; } = [];
}

public sealed record PreviewListing(string RootName, string RootPath, string ListingKind)
{
    public string Summary { get; init; } = "";
    public bool IsPartial { get; init; }
    /// <summary>The folder could not be opened, so nothing is known about its content.</summary>
    public bool IsUnreadable { get; init; }
    public bool CanPreviewEntries { get; init; } = true;
    public int EncryptedFileCount { get; init; }
    public PreviewListingItem[] Items { get; init; } = [];
}

public sealed record PreviewListingItem(string Name, string Path, string ParentPath, bool IsFolder)
{
    public long Size { get; init; }
    public long PackedSize { get; init; }
    public long ModifiedUnix { get; init; }
    public string Type { get; init; } = "";
    public string? NativePath { get; init; }
    public bool IsEncrypted { get; init; }
}

public sealed record ImageMetadata
{
    public string? Format { get; init; }
    public string? Title { get; init; }
    public string? Comment { get; init; }
    public string? Make { get; init; }
    public string? Model { get; init; }
    public string? DateTime { get; init; }
    public uint? Width { get; init; }
    public uint? Height { get; init; }
    public ushort? Orientation { get; init; }
    public string? LensMake { get; init; }
    public string? LensModel { get; init; }
    public string? Software { get; init; }
    public double? FNumber { get; init; }
    public double? MaxAperture { get; init; }
    public double? ExposureTime { get; init; }
    public uint? Iso { get; init; }
    public double? FocalLength { get; init; }
    public uint? FocalLengthIn35mmFilm { get; init; }
    public double? ExposureBias { get; init; }
    public ushort? ExposureProgram { get; init; }
    public ushort? ExposureMode { get; init; }
    public ushort? MeteringMode { get; init; }
    public ushort? Flash { get; init; }
    public ushort? WhiteBalance { get; init; }
    public ushort? LightSource { get; init; }
    public double? DigitalZoomRatio { get; init; }
    public double? SubjectDistance { get; init; }
    public ushort? Contrast { get; init; }
    public ushort? Saturation { get; init; }
    public ushort? Sharpness { get; init; }
    public ushort? GainControl { get; init; }
    public ushort? ColorSpace { get; init; }
    /// <summary>HDR transfer function when explicitly identified by the codec/profile (PQ or HLG).</summary>
    public string? HdrTransferFunction { get; init; }
    /// <summary>HDR color primaries when explicitly identified by the codec/profile (normally BT.2020).</summary>
    public string? HdrColorPrimaries { get; init; }
    /// <summary>True only when transfer, primaries, and bit depth were all validated by the decoder.</summary>
    public bool? HdrMetadataComplete { get; init; }
    public string? ExifVersion { get; init; }
    public string? CameraSerial { get; init; }
    public string? LensSerial { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? Altitude { get; init; }
    public double? Direction { get; init; }
    public double? HorizontalResolution { get; init; }
    public double? VerticalResolution { get; init; }
    public string? PhotometricInterpretation { get; init; }
    public byte? BitDepth { get; init; }
    public string? ColorType { get; init; }
    public string? Compression { get; init; }
    public bool? HasAlpha { get; init; }
    public string? Interlace { get; init; }
    public bool? Animated { get; init; }
    public uint? FrameCount { get; init; }
    public uint? DurationMs { get; init; }
}

public sealed record PreviewTable(string Format)
{
    public string? Summary { get; init; }
    public string Delimiter { get; init; } = ",";
    public string[] Headers { get; init; } = [];
    public PreviewTableRow[] Rows { get; init; } = [];
    public int TotalRows { get; init; }
    public int TotalColumns { get; init; }
    public bool IsPartial { get; init; }
    public PreviewTableSheet[] Sheets { get; init; } = [];
}

public sealed record PreviewTableRow(string[] Cells);
public sealed record PreviewTableSheet(string Name, PreviewTable Table);

public sealed record PreviewMarkdown
{
    public PreviewMarkdownBlock[] Blocks { get; init; } = [];
    public bool IsPartial { get; init; }
}

public sealed record PreviewMarkdownBlock(string Kind)
{
    public int Level { get; init; }
    public string Text { get; init; } = "";
    public string Language { get; init; } = "";
    public PreviewMarkdownInline[] Inlines { get; init; } = [];
    public PreviewMarkdownBlock[] Children { get; init; } = [];
    public string[] TableHeaders { get; init; } = [];
    public string[][] TableRows { get; init; } = [];
}

public sealed record PreviewMarkdownInline(string Kind)
{
    public string Text { get; init; } = "";
    public string Url { get; init; } = "";
    public PreviewMarkdownInline[] Children { get; init; } = [];
}

/// <summary>
/// Host-provided surface a provider uses while opening: report status/errors, and (in the full host)
/// obtain a composition container to mount its visual into. Kept minimal in the scaffold.
/// </summary>
public interface IPreviewContext
{
    void ReportStatus(string status);
    CancellationToken Cancellation { get; }
}

/// <summary>
/// Legacy .NET preview provider contract. It is kept so old provider source remains readable, but default
/// releases do not discover or load these providers; new preview logic should be implemented in Rust/native
/// preview code and rendered by the WinUI shell/RasterHost.
/// </summary>
public interface IPreviewProvider
{
    bool CanHandle(FileProbe probe);
    Task<PreviewResult> OpenAsync(string path, FileProbe probe, IPreviewContext context);
    ValueTask CloseAsync() => ValueTask.CompletedTask;
}
