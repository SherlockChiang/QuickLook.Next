namespace QuickLook.Next.App;

internal static class PdfSearchPosition
{
    // A search may run out of its document budget partway through a page. The shared
    // prefix must still agree before using its UTF-16 offsets on the positioned text.
    public static bool Corresponds(string? indexed, string positioned)
        => !string.IsNullOrEmpty(indexed) && positioned.Length > 0
            && indexed.AsSpan(0, Math.Min(indexed.Length, positioned.Length))
                .SequenceEqual(positioned.AsSpan(0, Math.Min(indexed.Length, positioned.Length)));

    public static double Offset(double start, double end, double offset, double viewport, double maximum, double inset)
    {
        if (viewport <= 0 || maximum <= 0)
            return 0;
        inset = Math.Clamp(inset, 0, viewport / 4);
        if (start >= offset + inset && end <= offset + viewport - inset)
            return offset;

        double room = viewport - 2 * inset;
        double target = start - inset - Math.Max(0, (room - (end - start)) / 2);
        return Math.Clamp(target, 0, maximum);
    }
}
