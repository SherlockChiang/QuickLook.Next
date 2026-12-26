using System.Text.Json;
using QuickLook.Next.Contracts;

namespace QuickLook.Next.Core;

/// <summary>Reads the pages that follow an Office preview, and holds them to what was asked for.</summary>
public static class OfficePagesJson
{
    public static bool TryParse(string json, int firstPage, int pageCount, out OfficeLayout? layout, out string? error)
    {
        layout = null;
        error = null;
        try
        {
            OfficeLayout? parsed = JsonSerializer.Deserialize<OfficeLayout>(json, ProtocolJson.Options);
            if (parsed is null || !IsValid(parsed, firstPage, pageCount))
            {
                error = "Native Office pages violated their bounded contract.";
                return false;
            }
            layout = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Whether a request stays inside the limits of the native exports.</summary>
    public static bool IsValidRequest(int firstPage, int pageCount)
        => firstPage is >= 1 and <= NativeAbi.MaxOfficePages
            && pageCount is >= 1 and <= NativeAbi.MaxOfficePagesPerRequest;

    /// <summary>Whether the pages follow each other from the first one asked for.</summary>
    public static bool IsValid(OfficeLayout layout, int firstPage, int pageCount)
    {
        if (string.IsNullOrEmpty(layout.LayoutKind)
            || layout.Pages is null
            || layout.Pages.Length > pageCount
            || layout.RepresentedPageCount is < 1 or > NativeAbi.MaxOfficePages
            || layout.TotalPageCount < layout.RepresentedPageCount)
        {
            return false;
        }
        for (int offset = 0; offset < layout.Pages.Length; offset++)
        {
            if (layout.Pages[offset] is not { } page
                || page.Index != firstPage + offset
                || page.Index > layout.RepresentedPageCount
                || (page.Layer is { } layer && (layer < 0 || layer >= (layout.Layers?.Length ?? 0))))
            {
                return false;
            }
        }
        // Only a document that ends earlier may answer without a page.
        return layout.Pages.Length > 0 || firstPage > layout.RepresentedPageCount;
    }
}
