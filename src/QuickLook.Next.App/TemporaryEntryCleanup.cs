using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// Deletes the files taken out of an archive. Each lies alone in a folder of its own, or several that belong
/// together do. A host may still hold one for a moment after its preview has ended, so a single attempt would
/// leave it behind.
/// </summary>
internal static class TemporaryEntryCleanup
{
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromDays(1);
    private static readonly int[] RetryDelays = [100, 400, 1500, 5000, 20000];
    private static readonly EnumerationOptions Whole = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public static string Root { get; } = Path.Combine(Path.GetTempPath(), "QuickLookNext", "app-preview");

    /// <param name="path">The file, or the folder of several.</param>
    public static Task DeleteAsync(string path, Func<int, Task>? delay = null)
        => TryDelete(path) ? Task.CompletedTask : RetryAsync(path, delay ?? Task.Delay);

    private static async Task RetryAsync(string path, Func<int, Task> delay)
    {
        foreach (int wait in RetryDelays)
        {
            await delay(wait).ConfigureAwait(false);
            if (TryDelete(path))
                return;
        }
        DiagLog.Write("App", "an archive entry is still in use and stays until a later start");
    }

    /// <summary>What an earlier run could not delete, for example because it was ended.</summary>
    public static void DeleteLeftovers(string root, DateTime now)
    {
        try
        {
            foreach (var entry in Folders(root))
            {
                if (now - entry.LastWriteTimeUtc >= LeftoverAge)
                    TryDelete(Entry(entry).Path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagLog.Write("App", $"archive entry cleanup stopped: {ex.HResult:X8}");
        }
    }

    /// <summary>What lies there now, oldest first.</summary>
    public static IReadOnlyList<(string Path, long Length)> FindEntries(string root)
    {
        try
        {
            return [.. Folders(root).OrderBy(entry => entry.LastWriteTimeUtc).Select(Entry)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagLog.Write("App", $"archive entry search stopped: {ex.HResult:X8}");
            return [];
        }
    }

    private static (string Path, long Length) Entry(DirectoryInfo folder)
        => folder.EnumerateFileSystemInfos().Take(2).ToArray() is [FileInfo file]
            ? (file.FullName, file.Length)
            : (folder.FullName, folder.EnumerateFiles("*", Whole).Sum(part => part.Length));

    // Only folders that this program made, and none that leads elsewhere.
    private static IEnumerable<DirectoryInfo> Folders(string root)
    {
        var folder = new DirectoryInfo(root);
        return !folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0 ? []
            : folder.EnumerateDirectories().Where(entry => Guid.TryParseExact(entry.Name, "N", out _)
                && (entry.Attributes & FileAttributes.ReparsePoint) == 0);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                // A link in it is deleted itself, and not what it leads to.
                Directory.Delete(path, recursive: true);
                return true;
            }
            File.Delete(path);
            if (Path.GetDirectoryName(path) is { } folder)
                Directory.Delete(folder, recursive: false);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
