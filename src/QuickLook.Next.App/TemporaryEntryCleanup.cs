using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// Deletes the files taken out of an archive. Each lies alone in a folder of its own. A host may still
/// hold one for a moment after its preview has ended, so a single attempt would leave it behind.
/// </summary>
internal static class TemporaryEntryCleanup
{
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromDays(1);
    private static readonly int[] RetryDelays = [100, 400, 1500, 5000, 20000];

    public static string Root { get; } = Path.Combine(Path.GetTempPath(), "QuickLookNext", "app-preview");

    public static Task DeleteAsync(string file, Func<int, Task>? delay = null)
        => TryDelete(file) ? Task.CompletedTask : RetryAsync(file, delay ?? Task.Delay);

    private static async Task RetryAsync(string file, Func<int, Task> delay)
    {
        foreach (int wait in RetryDelays)
        {
            await delay(wait).ConfigureAwait(false);
            if (TryDelete(file))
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
                if (now - entry.LastWriteTimeUtc < LeftoverAge)
                    continue;
                foreach (var file in entry.EnumerateFiles())
                    TryDelete(file.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagLog.Write("App", $"archive entry cleanup stopped: {ex.HResult:X8}");
        }
    }

    /// <summary>What lies there now, oldest first.</summary>
    public static IReadOnlyList<FileInfo> FindEntries(string root)
    {
        try
        {
            return [.. Folders(root).OrderBy(entry => entry.LastWriteTimeUtc).SelectMany(entry => entry.EnumerateFiles())];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagLog.Write("App", $"archive entry search stopped: {ex.HResult:X8}");
            return [];
        }
    }

    // Only folders that this program made, and none that leads elsewhere.
    private static IEnumerable<DirectoryInfo> Folders(string root)
    {
        var folder = new DirectoryInfo(root);
        return !folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0 ? []
            : folder.EnumerateDirectories().Where(entry => Guid.TryParseExact(entry.Name, "N", out _)
                && (entry.Attributes & FileAttributes.ReparsePoint) == 0);
    }

    private static bool TryDelete(string file)
    {
        try
        {
            File.Delete(file);
            if (Path.GetDirectoryName(file) is { } folder)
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
