using System.Text;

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
    public static ShellNeighborResult Unavailable { get; } = new(ShellNeighborStatus.Unavailable, null);

    /// <summary>Map <c>ql_shell_neighbor</c>'s byte count / status return.</summary>
    public static ShellNeighborResult FromNative(int written, byte[] output)
    {
        if (written == 0)
            return new(ShellNeighborStatus.None, null);
        if (written < 0 || written > output.Length)
            return Unavailable;
        string path = Encoding.UTF8.GetString(output, 0, written);
        return System.IO.Path.IsPathFullyQualified(path)
            ? new(ShellNeighborStatus.Found, path)
            : Unavailable;
    }
}
