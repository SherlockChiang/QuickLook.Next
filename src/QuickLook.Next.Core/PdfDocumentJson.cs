using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace QuickLook.Next.Core;

/// <summary>Limits of an open PDF: its table of contents, and the places of the text on its pages.</summary>
public static class PdfDocumentJson
{
    /// <summary>Pages one request may ask for.</summary>
    public const int MaxPagesPerRequest = 8;
    public const int MaxOutlineItems = 5_000;
    public const int MaxOutlineLevel = 15;
    public const int MaxTitleChars = 400;
    public const int MaxLinesPerPage = 8_192;
    /// <summary>The length of a line's direction.</summary>
    public const int DirectionUnits = 10_000;
    /// <summary>Places and sizes of text are in hundredths of a point.</summary>
    public const int UnitsPerPoint = 100;

    public static bool IsValidPageRequest(int firstPageIndex, int pageCount)
        => firstPageIndex is >= 0 and < PdfTextJson.MaxSourcePages
            && pageCount is >= 1 and <= MaxPagesPerRequest;

    public static bool TryParseInfo(
        string json, [NotNullWhen(true)] out PdfDocumentInfo? document, out string? error)
        => TryParse(json, IsValid, out document, out error);

    public static bool TryParsePages(
        string json,
        int firstPageIndex,
        int pageCount,
        [NotNullWhen(true)] out PdfPageText[]? pages,
        out string? error)
        => TryParse(json, parsed => AreValid(parsed, firstPageIndex, pageCount), out pages, out error);

    public static bool IsValid(PdfDocumentInfo? document)
    {
        if (document?.Outline is null
            || document.PageCount is < 0 or > PdfTextJson.MaxSourcePages
            || document.Outline.Length > MaxOutlineItems)
        {
            return false;
        }

        int previousLevel = -1;
        foreach (PdfOutlineItem item in document.Outline)
        {
            // Every title belongs to the last one that is a level above it.
            if (item?.Title is null
                || item.Title.Length > MaxTitleChars
                || item.Level is < 0 or > MaxOutlineLevel
                || item.Level > previousLevel + 1
                || item.PageIndex < 0
                || item.PageIndex >= document.PageCount
                || item.Top is { } top && (item.PageIndex is null || !double.IsFinite(top)))
            {
                return false;
            }
            previousLevel = item.Level;
        }
        return true;
    }

    /// <summary>
    /// The pages must be the first ones of those that were asked for. There are none only when the
    /// document ends before them.
    /// </summary>
    public static bool AreValid(PdfPageText[]? pages, int firstPageIndex, int pageCount)
    {
        if (pages is null || pages.Length > pageCount)
            return false;
        for (int index = 0; index < pages.Length; index++)
        {
            if (!IsValid(pages[index], firstPageIndex + index))
                return false;
        }
        return true;
    }

    private static bool IsValid(PdfPageText? page, int pageIndex)
    {
        if (page?.Text is null || page.Lines is null || page.PageIndex != pageIndex)
            return false;
        if (page.Failed)
            return page.Text.Length == 0 && page.Lines.Length == 0;
        if (!double.IsFinite(page.Width) || page.Width <= 0
            || !double.IsFinite(page.Height) || page.Height <= 0
            || page.Lines.Length > MaxLinesPerPage
            || Encoding.UTF8.GetByteCount(page.Text) > PdfTextJson.MaxPageTextBytes)
        {
            return false;
        }

        // The lines are the whole text, with a line break between every two of them.
        int next = 0;
        foreach (PdfTextLine line in page.Lines)
        {
            if (line?.Advances is not { Length: > 0 } advances
                || line.Start != next
                || advances.Length > page.Text.Length - line.Start
                || line.Height <= 0
                || line.Direction is { } direction && !IsDirection(direction))
            {
                return false;
            }
            long width = 0;
            foreach (int advance in advances)
            {
                if (advance < 0)
                    return false;
                width += advance;
            }
            if (width > int.MaxValue)
                return false;
            next = line.Start + advances.Length + 1;
            if (next <= page.Text.Length && page.Text[next - 1] != '\n')
                return false;
        }
        return page.Lines.Length == 0 ? page.Text.Length == 0 : next == page.Text.Length + 1;
    }

    private static bool IsDirection(int[] direction)
    {
        if (direction.Length != 2
            || direction[0] is < -DirectionUnits or > DirectionUnits
            || direction[1] is < -DirectionUnits or > DirectionUnits)
        {
            return false;
        }
        double length = Math.Sqrt((double)direction[0] * direction[0] + (double)direction[1] * direction[1]);
        return Math.Abs(length - DirectionUnits) <= 2;
    }

    private static bool TryParse<T>(
        string json, Func<T, bool> isValid, [NotNullWhen(true)] out T? value, out string? error)
        where T : class
    {
        value = null;
        error = null;
        try
        {
            T? parsed = JsonSerializer.Deserialize<T>(json, ProtocolJson.Options);
            if (parsed is null || !isValid(parsed))
            {
                error = "Native PDF result violated its bounded contract.";
                return false;
            }
            value = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }
}
