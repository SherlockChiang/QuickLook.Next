using System.Globalization;
using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// The heading and details rail must describe the same file, including when
// metadata falls back to a file-system lookup.
internal sealed record PreviewMetadata(
    string Title, string Kind, string PathText, string Dimensions,
    string Size, string Type, string Modified, string Container, string Playback = "")
{
    public static string ResolveTitle(string? path, string fallback, string appName)
    {
        string title = string.IsNullOrWhiteSpace(path) ? fallback : Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(title) ? appName : title;
    }

    // Preferred dimensions describe the decoded surface, which can be downsampled.
    public static string? FormatImageDimensions(PreviewReady ready, string format)
        => ready.SourceWidth > 0 && ready.SourceHeight > 0
            ? string.Format(CultureInfo.CurrentCulture, format, ready.SourceWidth, ready.SourceHeight)
            : null;

    /// <summary>Length and frame rate of a media file, or nothing while neither is known.</summary>
    public static string FormatPlayback(double durationSeconds, double frameRate, string frameRateFormat)
    {
        var parts = new List<string>();
        if (durationSeconds is > 0 and < 360_000)
        {
            var duration = TimeSpan.FromSeconds(Math.Max(1, Math.Round(durationSeconds)));
            parts.Add(duration.TotalHours >= 1
                ? $"{(int)duration.TotalHours}:{duration:mm\\:ss}"
                : duration.ToString("m\\:ss", CultureInfo.InvariantCulture));
        }
        if (frameRate >= 1)
            parts.Add(string.Format(CultureInfo.CurrentCulture, frameRateFormat, Math.Round(frameRate, 2)));
        return string.Join("  |  ", parts);
    }

    public string BuildSummary(string emptyValue, string modifiedFormat)
    {
        var parts = new List<string>();
        if (Dimensions != emptyValue)
            parts.Add(Dimensions);
        if (Playback.Length > 0)
            parts.Add(Playback);
        if (Size != emptyValue)
            parts.Add(Size);
        if (!string.IsNullOrWhiteSpace(Container))
            parts.Add(Container);
        parts.Add(Type);
        if (Modified != emptyValue)
            parts.Add(string.Format(CultureInfo.CurrentCulture, modifiedFormat, Modified));
        return string.Join("  |  ", parts);
    }

    public static string ExtractContainer(string? text)
    {
        const string prefix = "Container:";
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return line[prefix.Length..].Trim().ToString();
        }
        return "";
    }
}
