namespace QuickLook.Next.App;

/// <summary>One labelled fact about the previewed file.</summary>
public sealed record PreviewDetail(string Label, string Value)
{
    /// <summary>One line per detail, for pasting the whole list elsewhere.</summary>
    internal static string ToText(IEnumerable<PreviewDetail> details, string lineFormat)
        => string.Join(Environment.NewLine, details.Select(detail => string.Format(lineFormat, detail.Label, detail.Value)));
}
