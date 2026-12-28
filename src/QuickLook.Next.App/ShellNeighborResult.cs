using System.Text;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal enum ShellNeighborStatus
{
    /// <summary>The Shell view could not answer; use the App's own sibling order.</summary>
    Unavailable,
    /// <summary>The view order was resolved and holds no other matching item.</summary>
    None,
    Found,
}

internal readonly record struct ShellNeighborResult(ShellNeighborStatus Status, string? Path)
{
    /// <summary>All files that the found item may be, or null if it can only be this one.</summary>
    public IReadOnlyList<string>? Alternatives { get; init; }

    public static ShellNeighborResult Unavailable { get; } = new(ShellNeighborStatus.Unavailable, null);

    /// <summary>Map <c>ql_shell_neighbor</c>'s byte count / status return.</summary>
    public static ShellNeighborResult FromNative(int written, byte[] output)
    {
        if (written == 0)
            return new(ShellNeighborStatus.None, null);
        if (written < 0 || written > output.Length)
            return Unavailable;
        // The answer has the form of a selection.
        var found = NativeIntent.TryParse("SWITCH\t" + Encoding.UTF8.GetString(output, 0, written));
        if (found?.PrimaryPath is not { } path || !found.Paths.All(System.IO.Path.IsPathFullyQualified)
            || found.Coverage != (found.Paths.Count > 1 ? SelectionCoverage.OneOf : SelectionCoverage.Exact))
            return Unavailable;
        return new(ShellNeighborStatus.Found, path) { Alternatives = found.Paths.Count > 1 ? found.Paths : null };
    }
}
