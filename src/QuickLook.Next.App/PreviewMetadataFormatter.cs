using System.IO;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal static class PreviewMetadataFormatter
{
    private static readonly string[] ByteSizeFormatResourceKeys =
    [
        "ByteSizeBytesFormat",
        "ByteSizeKilobytesFormat",
        "ByteSizeMegabytesFormat",
        "ByteSizeGigabytesFormat",
        "ByteSizeTerabytesFormat",
    ];

    public static PreviewMetadata Build(PreviewReady ready, string? currentPath, FileProbe? probe)
    {
        string? path = currentPath ?? ready.MediaPath;
        string title = PreviewMetadata.ResolveTitle(path, ready.Title, UiStrings.AppName);
        string dimensions = BuildDimensionsText(ready);
        string size = FileSizeText(path, probe);
        string kind = UiStrings.LocalizePreviewKind(ready.Kind);
        string type = PreviewTypeTextFor(kind, path);
        string modified = ModifiedText(path, probe);
        return new PreviewMetadata(
            title, kind, string.IsNullOrWhiteSpace(path) ? UiStrings.EmptyValue : path,
            dimensions, size, type, modified,
            ready.CodecText ?? PreviewMetadata.ExtractContainer(ready.TextContent),
            PreviewMetadata.FormatPlayback(ready.DurationSeconds, ready.FrameRate, UiStrings.Get("MediaFrameRateFormat")));
    }

    private static string BuildDimensionsText(PreviewReady ready)
    {
        if (ready.Kind == "database")
            return UiStrings.EmptyValue;
        if (ready.Kind == "pdf" && ready.PageCount > 0)
            return FormatPageCount(ready.PageCount);
        if (ready.OfficeLayout is { Pages.Length: > 0 } layout)
        {
            int pageCount = Math.Max(layout.Pages.Length, layout.TotalPageCount);
            return layout.TotalIsEstimate
                ? UiStrings.PageCountPending
                : FormatPageCount(pageCount);
        }
        if (ready.Listing is { } listing)
            return ListingPreviewPresenter.BuildRootSummary(listing);
        if (ready.Table is { } table)
            return UiStrings.Format(UiStrings.TableDimensionsFormat, table.TotalRows, table.TotalColumns);
        // The preferred size belongs to the window, so it must never pass for the file's own size.
        return PreviewMetadata.FormatImageDimensions(ready, UiStrings.Get("ImageMetadataDimensionsFormat"))
            ?? UiStrings.EmptyValue;
    }

    public static string FormatPageCount(int pageCount)
        => UiStrings.Format(pageCount == 1 ? UiStrings.PageCountSingularFormat : UiStrings.PageCountFormat, pageCount);

    private static string PreviewTypeTextFor(string kind, string? path)
    {
        string ext = string.IsNullOrWhiteSpace(path)
            ? ""
            : Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        return ext.Length == 0 || ext.Equals(kind, StringComparison.OrdinalIgnoreCase) ? kind : $"{ext} {kind}";
    }

    private static string FileSizeText(string? path, FileProbe? probe)
    {
        if (ProbeMatchesPath(probe, path) && !probe!.Kind.Equals("folder", StringComparison.OrdinalIgnoreCase))
            return FormatBytes(probe.Size);
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return FormatBytes(new FileInfo(path).Length);
        }
        catch { }
        return UiStrings.EmptyValue;
    }

    public static string ModifiedText(string? path, FileProbe? probe)
    {
        if (ProbeMatchesPath(probe, path) && probe!.ModifiedUnix > 0)
            return DateTimeOffset.FromUnixTimeSeconds(probe.ModifiedUnix).LocalDateTime.ToString("g");
        try
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (File.Exists(path))
                    return new FileInfo(path).LastWriteTime.ToString("g");
                if (Directory.Exists(path))
                    return new DirectoryInfo(path).LastWriteTime.ToString("g");
            }
        }
        catch { }
        return UiStrings.EmptyValue;
    }

    private static bool ProbeMatchesPath(FileProbe? probe, string? path)
        => probe is not null
           && !string.IsNullOrWhiteSpace(path)
           && string.Equals(probe.Path, path, StringComparison.OrdinalIgnoreCase);

    public static string FormatBytes(long bytes)
    {
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < ByteSizeFormatResourceKeys.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return UiStrings.Format(
            UiStrings.Get(ByteSizeFormatResourceKeys[unit]),
            unit == 0 ? bytes : value);
    }
}
