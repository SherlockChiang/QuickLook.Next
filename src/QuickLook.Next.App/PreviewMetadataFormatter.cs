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

    public static string BuildMetaLine(PreviewReady ready, string? path, FileProbe? probe)
    {
        var parts = new List<string>();
        string dimensions = BuildDimensionsText(ready);
        if (dimensions != UiStrings.EmptyValue)
            parts.Add(dimensions);
        string size = FileSizeText(path, probe);
        if (size != UiStrings.EmptyValue)
            parts.Add(size);
        string container = ExtractInfoLine(ready.TextContent, "Container");
        if (!string.IsNullOrWhiteSpace(container))
            parts.Add(container);
        parts.Add(PreviewTypeTextFor(ready, path));
        string modified = ModifiedText(path, probe);
        if (modified != UiStrings.EmptyValue)
            parts.Add(UiStrings.Format(UiStrings.PreviewModifiedMetadataFormat, modified));
        return string.Join("  |  ", parts);
    }

    public static string ExtractInfoLine(string? text, string label)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        string prefix = label + ":";
        foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return line[prefix.Length..].Trim();
        }
        return "";
    }

    public static string BuildDimensionsText(PreviewReady ready)
    {
        if (ready.Kind == "database")
            return UiStrings.EmptyValue;
        if (ready.Kind == "pdf" && ready.PageCount > 0)
            return FormatPageCount(ready.PageCount);
        if (ready.PreferredWidth > 0 && ready.PreferredHeight > 0)
            return $"{ready.PreferredWidth:N0} x {ready.PreferredHeight:N0}";
        if (ready.OfficeLayout is { Pages.Length: > 0 } layout)
            return FormatPageCount(Math.Max(layout.Pages.Length, layout.TotalPageCount));
        if (ready.Listing is { } listing)
            return ListingPreviewPresenter.BuildRootSummary(listing);
        if (ready.Table is { } table)
            return UiStrings.Format(UiStrings.TableDimensionsFormat, table.TotalRows, table.TotalColumns);
        return UiStrings.EmptyValue;
    }

    public static string FormatPageCount(int pageCount)
        => UiStrings.Format(pageCount == 1 ? UiStrings.PageCountSingularFormat : UiStrings.PageCountFormat, pageCount);

    public static string PreviewTypeTextFor(PreviewReady ready, string? path)
    {
        string ext = string.IsNullOrWhiteSpace(path)
            ? ""
            : Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        string kind = UiStrings.LocalizePreviewKind(ready.Kind);
        return string.IsNullOrEmpty(ext) ? kind : $"{ext} {kind}";
    }

    public static string FileSizeText(string? path, FileProbe? probe)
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

    public static bool ProbeMatchesPath(FileProbe? probe, string? path)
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
