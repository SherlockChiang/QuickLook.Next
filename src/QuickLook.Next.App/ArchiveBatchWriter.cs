using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Gets one file of the shown archive, or null if it cannot be read.</summary>
internal delegate Task<ArchiveEntryHandoff?> ArchiveReader(string entryPath, CancellationToken token);

/// <summary>
/// UI dispatcher only. Writes the files of a plan. It never writes over anything, and leaves nothing behind if it
/// has to stop.
/// </summary>
internal static class ArchiveBatchWriter
{
    /// <param name="maxBytes">The archive is not trusted with the sizes that it claims.</param>
    /// <param name="progress">Gets the number of files that are done.</param>
    /// <returns>How many files could not be read.</returns>
    public static async Task<(int Failed, long Bytes)> WriteAsync(
        ArchiveExtractPlan plan, ArchiveReader read, long maxBytes, Action<int>? progress, CancellationToken token)
    {
        var made = new Stack<string>();
        int failed = 0;
        long bytes = 0;
        try
        {
            await Task.Run(() =>
            {
                foreach (string folder in plan.Folders)
                {
                    token.ThrowIfCancellationRequested();
                    made.Push(Directory.CreateDirectory(folder).FullName);
                }
            }, token);
            for (int i = 0; i < plan.Files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var file = plan.Files[i];
                using var entry = await read(file.Entry, token);
                if (entry is null)
                    failed++;
                else if ((bytes += entry.Length) > maxBytes)
                    throw new InvalidDataException("The archive holds more than it claims.");
                else
                {
                    await entry.WriteAsync(file.Target, token);
                    made.Push(file.Target);
                }
                progress?.Invoke(i + 1);
            }
            if (failed > 0 && failed == plan.Files.Count)
                throw new InvalidDataException("None of the archive entries can be read.");
            token.ThrowIfCancellationRequested();
            return (failed, bytes);
        }
        catch
        {
            await Task.Run(() => Undo(made), CancellationToken.None);
            throw;
        }
    }

    // Only what was made here. A folder that got something else in the meantime stays.
    private static void Undo(Stack<string> made)
    {
        while (made.TryPop(out string? path))
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: false);
                else
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagLog.Write("App", $"an extracted file stays behind: {ex.HResult:X8}");
            }
        }
    }
}
