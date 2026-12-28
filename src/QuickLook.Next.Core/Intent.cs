using System.Globalization;

namespace QuickLook.Next.Core;

/// <summary>High-level intents the Rust native layer emits over its FFI callback (never raw key events).</summary>
public enum PreviewIntent
{
    Open,       // space pressed on a valid selection
    Toggle,     // space toggles the open preview
    Switch,     // arrow keys: preview the newly selected item
    Close,      // escape
    Reload,     // F5
    Fullscreen, // F11
    ZoomIn,     // + / numpad+
    ZoomOut,    // - / numpad-
}

public enum NativeHookState
{
    Ready,
    Degraded,
    Failed,
    Stopped,
}

public sealed record NativeHookStatus(NativeHookState State, string? Component = null, int? ErrorCode = null)
{
    public static NativeHookStatus? TryParse(string line)
    {
        string[] parts = line.Split('\t');
        if (parts.Length == 1)
        {
            return parts[0] switch
            {
                "HOOK_READY" => new NativeHookStatus(NativeHookState.Ready),
                "HOOK_STOPPED" => new NativeHookStatus(NativeHookState.Stopped),
                _ => null,
            };
        }
        if (parts.Length != 3 || !int.TryParse(parts[2], out int errorCode)) return null;
        if (parts[1] is not ("KEYBOARD" or "MOUSE" or "PUMP" or "START")) return null;
        return parts[0] switch
        {
            "HOOK_FAILED" => new NativeHookStatus(NativeHookState.Failed, parts[1], errorCode),
            "HOOK_DEGRADED" => new NativeHookStatus(NativeHookState.Degraded, parts[1], errorCode),
            _ => null,
        };
    }
}

/// <summary>How the files of a selection relate to what is selected.</summary>
public enum SelectionCoverage
{
    Exact,
    /// <summary>Virtual items or files over the limits are missing.</summary>
    Partial,
    /// <summary>Some files are only there because they have the name of a selected one.</summary>
    SameName,
    /// <summary>One item is selected, which is one of these files.</summary>
    OneOf,
}

/// <summary>A decoded native intent. <see cref="Paths"/> carries the current shell selection for Open/Switch.</summary>
public sealed record NativeIntent(PreviewIntent Intent, IReadOnlyList<string> Paths)
{
    /// <summary>The file to show first: the one with the focus. The paths themselves keep the order of the view.</summary>
    public string? PrimaryPath => Paths.Count > 0 ? Paths[FirstIndex < Paths.Count ? FirstIndex : 0] : null;
    public int FirstIndex { get; init; }
    public SelectionCoverage Coverage { get; init; }
    public nint SourceWindowHandle { get; init; }
    public nint SourceViewHandle { get; init; }

    /// <summary>
    /// Parse the tab-delimited line the native callback emits, e.g. "OPEN\tC:\a.png\tC:\b.png".
    /// (Spike 3 used this wire shape; see spikes/spike3-native/SPIKE3_FINDINGS.md.)
    /// </summary>
    public static NativeIntent? TryParse(string line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        string[] parts = line.Split('\t');
        PreviewIntent? intent = parts[0] switch
        {
            "OPEN" => PreviewIntent.Open,
            "TOGGLE" => PreviewIntent.Toggle,
            "SWITCH" => PreviewIntent.Switch,
            "CLOSE" => PreviewIntent.Close,
            "RELOAD" => PreviewIntent.Reload,
            "FULLSCREEN" => PreviewIntent.Fullscreen,
            "ZOOM_IN" => PreviewIntent.ZoomIn,
            "ZOOM_OUT" => PreviewIntent.ZoomOut,
            _ => null,
        };
        if (intent is null) return null;
        var paths = parts.Skip(1).Where(p => p.Length > 0 && !p.StartsWith('<')).ToArray();
        var result = new NativeIntent(intent.Value, paths);
        if (intent is PreviewIntent.Open or PreviewIntent.Switch)
        {
            result = result with
            {
                FirstIndex = ReadIndex(parts),
                Coverage = parts.Contains("<partial>") ? SelectionCoverage.Partial
                    : parts.Contains("<same-name>") ? SelectionCoverage.SameName
                    : parts.Contains("<one-of>") ? SelectionCoverage.OneOf
                    : SelectionCoverage.Exact,
                SourceWindowHandle = ReadHandle(parts, 1, "<hwnd="),
                SourceViewHandle = ReadHandle(parts, 2, "<view="),
            };
        }
        return result;
    }

    private static int ReadIndex(string[] parts)
    {
        const string prefix = "<first=";
        string? field = Array.Find(parts, part => part.StartsWith(prefix, StringComparison.Ordinal) && part.EndsWith('>'));
        return field is not null
            && int.TryParse(field.AsSpan(prefix.Length, field.Length - prefix.Length - 1),
                NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            ? index
            : 0;
    }

    private static nint ReadHandle(string[] parts, int index, string prefix)
        => index < parts.Length
            && parts[index].StartsWith(prefix, StringComparison.Ordinal)
            && parts[index].EndsWith('>')
            && nuint.TryParse(parts[index].AsSpan(prefix.Length, parts[index].Length - prefix.Length - 1),
                NumberStyles.None, CultureInfo.InvariantCulture, out nuint handle)
            ? unchecked((nint)handle)
            : 0;
}
