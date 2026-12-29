using System.IO;
using System.Text;

namespace QuickLook.Next.App;

/// <summary>The name of a file from an archive on this computer. The archive itself is not trusted with it.</summary>
internal static class ArchiveExportName
{
    // Some programs cannot open a file with a longer path.
    private const int LongestPath = 259;
    private const int LongestName = 160;
    private const int LongestExtension = 32;

    public static string PathIn(string folder, string entryPath)
        => Path.Combine(folder, From(entryPath, Math.Clamp(LongestPath - folder.Length - 1, 16, LongestName)));

    public static string From(string entryPath, int maxLength)
    {
        var safe = new StringBuilder();
        foreach (char c in entryPath[(entryPath.LastIndexOfAny(['/', '\\']) + 1)..])
            if (!TurnsText(c))
                safe.Append(char.IsControl(c) || "<>:\"|?*".Contains(c) ? '_' : c);
        // Windows drops dots and spaces at the end, so another file could be meant.
        string name = safe.ToString().Trim(' ').TrimEnd('.', ' ');
        if (name.Length == 0)
            return "file";
        if (IsDevice(name))
            name = "_" + name;
        if (name.Length <= maxLength)
            return name;

        string extension = Path.GetExtension(name);
        if (extension.Length > Math.Min(LongestExtension, maxLength - 1))
            extension = "";
        int end = maxLength - extension.Length;
        if (char.IsHighSurrogate(name[end - 1]))
            end--;
        return name[..end].TrimEnd('.', ' ') + extension;
    }

    // These marks change the direction of the text after them and so can hide the real extension.
    private static bool TurnsText(char c)
        => c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private static bool IsDevice(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]));
    }
}
