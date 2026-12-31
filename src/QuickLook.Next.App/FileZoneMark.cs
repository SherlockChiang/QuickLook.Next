using System.IO;
using System.Text;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// The mark that Windows gives to files from the internet. Programs open marked files with more care, so the
/// mark has to follow a file out of its archive.
/// </summary>
internal static class FileZoneMark
{
    public const int Internet = 3;
    private const int Untrusted = 4;
    private const int MaxBytes = 4096;
    private const string Stream = ":Zone.Identifier";
    private const int InvalidName = unchecked((int)0x8007007B);

    /// <summary>Null for a file without a mark. One that cannot be read counts as a file from the internet.</summary>
    public static int? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path + Stream, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[MaxBytes];
            return Parse(Encoding.Latin1.GetString(bytes, 0, stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return File.Exists(path) ? null : Internet;
        }
        catch (IOException ex) when (ex.HResult == InvalidName && File.Exists(path))
        {
            // The drive has no room for such a mark, as on most memory cards.
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Internet;
        }
    }

    public static void Write(string path, int zone)
    {
        try
        {
            File.WriteAllText(path + Stream, $"[ZoneTransfer]\r\nZoneId={zone}\r\n");
        }
        catch (IOException ex) when (ex.HResult == InvalidName && File.Exists(path))
        {
            // The drive has no room for such a mark. Windows copies files there without it as well.
        }
    }

    /// <summary>For the copy behind a preview, which is worth more than its mark.</summary>
    public static void TryWrite(string path, int? zone)
    {
        try
        {
            if (zone is { } mark)
                Write(path, mark);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagLog.Write("App", $"archive entry stays without its mark: {ex.HResult:X8}");
        }
    }

    internal static int Parse(string text)
    {
        const string key = "ZoneId=";
        foreach (string line in text.Split('\n'))
            if (line.StartsWith(key, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line.AsSpan(key.Length).Trim(), out int zone) && zone is >= 0 and <= Untrusted)
                return zone;
        return Internet;
    }
}
