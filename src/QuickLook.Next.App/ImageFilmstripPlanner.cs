using QuickLook.Next.Contracts;

namespace QuickLook.Next.App;

internal static class ImageFilmstripPlanner
{
    public static string[] BuildSiblingPaths(PreviewListing listing, Func<string, bool> includeFile, int maxItems)
        => listing.Items
            .Where(i => !i.IsFolder && includeFile(i.Path))
            .OrderBy(i => Path.GetFileName(i.Path), StringComparer.CurrentCultureIgnoreCase)
            .Select(i => i.NativePath ?? i.Path)
            .Take(maxItems)
            .ToArray();

    public static string? GetRelativePath(string[] siblings, string currentPath, int delta)
    {
        if (siblings.Length < 2)
            return null;
        int index = Array.FindIndex(siblings, path => string.Equals(path, currentPath, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? null : siblings[(index + delta + siblings.Length) % siblings.Length];
    }

    public static IEnumerable<string> AdjacentPaths(string[] siblings, string currentPath, int radius)
    {
        int current = Array.FindIndex(siblings, p => string.Equals(p, currentPath, StringComparison.OrdinalIgnoreCase));
        if (current < 0)
            yield break;

        for (int distance = 1; distance <= radius; distance++)
        {
            int next = current + distance;
            if (next < siblings.Length)
                yield return siblings[next];

            int previous = current - distance;
            if (previous >= 0)
                yield return siblings[previous];
        }
    }

    public static IEnumerable<(string Path, int Distance)> PrioritizeWithDistance(string[] siblings, string currentPath)
    {
        int current = Array.FindIndex(siblings, p => string.Equals(p, currentPath, StringComparison.OrdinalIgnoreCase));
        if (current < 0)
            return siblings.Select((path, index) => (Path: path, Distance: index));

        return siblings
            .Select((path, index) => (Path: path, Distance: Math.Abs(index - current)))
            .OrderBy(i => i.Distance)
            .ThenBy(i => i.Path, StringComparer.CurrentCultureIgnoreCase);
    }
}
