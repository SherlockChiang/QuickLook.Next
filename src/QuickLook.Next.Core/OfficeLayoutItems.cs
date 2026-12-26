using QuickLook.Next.Contracts;

namespace QuickLook.Next.Core;

/// <summary>Finds every positioned item of an Office layout, however deep it sits in the text.</summary>
public static class OfficeLayoutItems
{
    public static IEnumerable<OfficeLayoutItem> Enumerate(OfficeLayout layout)
        => (layout.Layers ?? [])
            .SelectMany(static layer => Enumerate(layer.Items))
            .Concat(layout.Pages.SelectMany(static page => Enumerate(page)));

    /// <summary>The page's own items, without those of its shared layer.</summary>
    public static IEnumerable<OfficeLayoutItem> Enumerate(OfficePage page)
        => Enumerate(page.Items)
            .Concat(Enumerate(page.Header))
            .Concat(Enumerate(page.Blocks))
            .Concat(Enumerate(page.Footer));

    // The JSON reader's depth limit bounds how far these can nest.
    private static IEnumerable<OfficeLayoutItem> Enumerate(OfficeLayoutItem[] items)
    {
        foreach (OfficeLayoutItem item in items)
        {
            yield return item;
            if (item.Blocks is null)
                continue;
            foreach (OfficeLayoutItem nested in Enumerate(item.Blocks))
                yield return nested;
        }
    }

    private static IEnumerable<OfficeLayoutItem> Enumerate(OfficeBlock[]? blocks)
        => (blocks ?? []).SelectMany(static block =>
            (block.Drawing is { } drawing ? Enumerate(drawing.Items) : [])
                .Concat((block.Table?.Rows ?? [])
                    .SelectMany(static row => row.Cells)
                    .SelectMany(static cell => Enumerate(cell.Blocks)))
                .Concat((block.Columns?.Columns ?? []).SelectMany(static column => Enumerate(column))));
}
