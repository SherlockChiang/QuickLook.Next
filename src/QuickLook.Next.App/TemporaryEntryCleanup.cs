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

    private static string ExportRoot => Path.Combine(Root, "outgoing");

    public static string NewExportDirectory()
    {
        foreach (string root in new[] { Root, ExportRoot })
        {
            if ((Directory.CreateDirectory(root).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected archive export root.");
        }
        string folder = Path.Combine(ExportRoot, Guid.NewGuid().ToString("N"));
        if ((Directory.CreateDirectory(folder).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected archive export directory.");
        return folder;
    }

    public static async Task FinishExportAsync(string file, bool copied, Func<int, Task>? delay = null)
    {
        // Explorer may accept the drop before it starts its asynchronous file copy.
        // This lease is independent of any later preview and owns only its unique file.
        if (copied)
            await (delay ?? Task.Delay)(30_000).ConfigureAwait(false);
        await DeleteAsync(file, delay).ConfigureAwait(false);
    }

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
        => Clean(new DirectoryInfo(root), now, outgoing: false);

    private static void Clean(DirectoryInfo folder, DateTime now, bool outgoing)
    {
        try
        {
            if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            if (!outgoing)
                Clean(new DirectoryInfo(Path.Combine(folder.FullName, "outgoing")), now, outgoing: true);
            foreach (var entry in folder.EnumerateDirectories())
            {
                if (!Guid.TryParseExact(entry.Name, "N", out _)
                    || (entry.Attributes & FileAttributes.ReparsePoint) != 0
                    || now - entry.LastWriteTimeUtc < LeftoverAge)
                {
                    continue;
                }
                foreach (var file in entry.EnumerateFiles(outgoing ? "*" : "entry*"))
                    TryDelete(file.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagLog.Write("App", $"archive entry cleanup stopped: {ex.HResult:X8}");
        }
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
