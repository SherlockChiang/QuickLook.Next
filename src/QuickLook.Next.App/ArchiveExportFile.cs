using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;
using System.IO;

namespace QuickLook.Next.App;

/// <summary>Publish one fully extracted file under its own name, never its archive directory path.</summary>
internal static class ArchiveExportFile
{
    public static bool IsSafeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ')
            || name.AsSpan().ContainsAny("<>:\"/\\|?*") || name.Any(char.IsControl))
            return false;
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3]));
    }

    public static string Copy(SafeFileHandle source, string folder, string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsSafeName(name) || !Path.IsPathFullyQualified(folder))
            throw new InvalidDataException("Invalid export destination.");
        long size = RandomAccess.GetLength(source);
        if (size is < 0 or > NativeAbi.MaxArchiveEntryOutputBytes)
            throw new InvalidDataException("Archive entry exceeds extraction budget.");

        string destination = Path.Combine(folder, name);
        string staging = Path.Combine(folder, $".lumpeek-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                byte[] buffer = new byte[64 * 1024];
                long offset = 0;
                while (offset < size)
                {
                    token.ThrowIfCancellationRequested();
                    int count = RandomAccess.Read(source, buffer.AsSpan(0, (int)Math.Min(buffer.Length, size - offset)), offset);
                    if (count == 0)
                        throw new EndOfStreamException();
                    output.Write(buffer, 0, count);
                    offset += count;
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(staging, destination, overwrite: false);
            created = false;
            return destination;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(staging); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
