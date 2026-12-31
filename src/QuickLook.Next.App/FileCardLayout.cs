namespace QuickLook.Next.App;

/// <summary>How large the window is for a card. The numbers are those of FileCardView.</summary>
internal static class FileCardLayout
{
    public const double LettersWidth = 640;
    /// <summary>The native sample ends here. Few fonts need all of it.</summary>
    public const double LettersHeight = 376;
    public const int IconEdge = 72;
    private const double Width = 560;
    /// <summary>The card's own margin and border, and the one around all previews.</summary>
    private const double SideSpace = 2 * (28 + 1 + PreviewWindowBounds.ContentMargin);
    private const double Gap = 20;
    private const double FactHeight = 30;
    private const double ProgramsHeight = 62;
    private const double TechnicalHeight = 48;

    public static (double Width, double Height) Measure(FileCard card, (double Width, double Height) maxContent)
    {
        double height = 2 * (28 + 1) + PreviewWindowBounds.ContentMargin + IconEdge + Gap + card.Facts.Count * FactHeight;
        if (card.ShowsLetters)
            height += LettersHeight + Gap;
        if (card.OffersPrograms)
            height += ProgramsHeight + Gap;
        if (card.Technical.Count > 0)
            height += TechnicalHeight + Gap;
        double width = (card.ShowsLetters ? LettersWidth : Width) + SideSpace;
        return (Math.Min(width, maxContent.Width), Math.Min(height, maxContent.Height));
    }
}
