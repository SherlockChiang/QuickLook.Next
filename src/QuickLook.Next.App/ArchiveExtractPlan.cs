using System.IO;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <param name="Entry">The path in the archive.</param>
/// <param name="Target">The path on this computer.</param>
internal readonly record struct ArchiveExtractFile(string Entry, string Target);

/// <summary>
/// Where the chosen entries of an archive go, with all that is in their folders: each file under a safe name,
/// and none over another. It takes the folders for what the listing shows of them.
/// </summary>
/// <param name="Folders">Each after the one it is in.</param>
/// <param name="Roots">What lies directly in the target, for whoever takes the whole.</param>
/// <param name="Bytes">What the archive claims.</param>
/// <param name="Skipped">Files that are encrypted or too large to be read.</param>
internal sealed record ArchiveExtractPlan(
    IReadOnlyList<ArchiveExtractFile> Files, IReadOnlyList<string> Folders, IReadOnlyList<string> Roots, long Bytes, int Skipped)
{
    /// <param name="chosen">The paths of rows.</param>
    /// <param name="folder">The target.</param>
    /// <param name="exists">Whether a path in the target is in use already.</param>
    public static ArchiveExtractPlan Create(
        IReadOnlyList<PreviewListingItem> items, IEnumerable<string> chosen, string folder, Func<string, bool>? exists = null)
    {
        var children = items.Take(ListingFilter.MaxItems).ToLookup(item => Normalize(item.ParentPath), StringComparer.OrdinalIgnoreCase);
        var wanted = chosen.ToHashSet(StringComparer.Ordinal);
        var names = new TargetNames(folder, exists);
        var files = new List<ArchiveExtractFile>();
        var folders = new List<string>();
        var roots = new List<string>();
        // An archive can name an entry twice, or a folder that is in itself.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        int skipped = 0;
        var open = new Queue<(PreviewListingItem Item, string Target)>(
            items.Take(ListingFilter.MaxItems).Where(item => wanted.Contains(item.Path)).Select(item => (item, folder)));
        while (open.TryDequeue(out var next))
        {
            var (item, parent) = next;
            if (!seen.Add(item.Path))
                continue;
            if (!item.IsFolder && (item.IsEncrypted || item.Size > NativeAbi.MaxArchiveEntryOutputBytes))
            {
                skipped++;
                continue;
            }
            string target = names.Take(parent, item);
            if (parent == folder)
                roots.Add(target);
            if (!item.IsFolder)
            {
                files.Add(new(item.Path, target));
                bytes += Math.Max(0, item.Size);
                continue;
            }
            folders.Add(target);
            foreach (var child in children[Normalize(item.Path)])
                open.Enqueue((child, target));
        }
        return new(files, folders, roots, bytes, skipped);
    }

    private static string Normalize(string path)
    {
        path = path.Replace('\\', '/').Trim('/');
        return path.Length == 0 ? path : path + "/";
    }

    /// <summary>Two entries can get the same name here: Windows does not tell A from a, nor what was no name at all.</summary>
    private sealed class TargetNames(string folder, Func<string, bool>? exists)
    {
        private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);

        public string Take(string parent, PreviewListingItem item)
        {
            string wanted = ArchiveExportName.PathIn(parent, item.Path.TrimEnd('/', '\\')), path = wanted;
            string extension = item.IsFolder ? "" : Path.GetExtension(wanted);
            while (!_taken.Add(path) || (parent == folder && exists?.Invoke(path) == true))
            {
                int count = _counts.GetValueOrDefault(wanted, 1) + 1;
                _counts[wanted] = count;
                path = $"{wanted[..^extension.Length]} ({count}){extension}";
            }
            return path;
        }
    }
}
