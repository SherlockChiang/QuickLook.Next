namespace QuickLook.Next.Core;

/// <summary>
/// Text recognized in an image or a part of it. Positions are pixels of that part, turned the way it
/// was shown and scaled to <see cref="Width"/> by <see cref="Height"/>.
/// </summary>
public sealed record ImageText(int Width, int Height, IReadOnlyList<ImageTextLine> Lines)
{
    public bool Truncated { get; init; }

    public const int MaxLines = 4_000;
    public const int MaxWords = 30_000;
    public const int MaxWordLength = 200;

    public bool IsValid()
    {
        if (!ImageCopyBudget.IsValid(Width, Height) || Lines is null || Lines.Count > MaxLines)
            return false;
        int words = 0;
        foreach (ImageTextLine? line in Lines)
        {
            if (line?.Words is not { Count: > 0 } || !(Math.Abs(line.Angle) <= 180) || (words += line.Words.Count) > MaxWords)
                return false;
            foreach (ImageTextWord? word in line.Words)
            {
                if (word?.Text is not { Length: > 0 and <= MaxWordLength }
                    || !(word.X >= 0 && word.X <= Width && word.Y >= 0 && word.Y <= Height)
                    || !(word.Width > 0 && word.Width <= (long)Width + Height)
                    || !(word.Height > 0 && word.Height <= (long)Width + Height))
                    return false;
            }
        }
        return true;
    }
}

/// <param name="Angle">Degrees the line is turned clockwise from horizontal.</param>
public sealed record ImageTextLine(double Angle, IReadOnlyList<ImageTextWord> Words);

/// <summary>A word, or a single character of a script without spaces. Its box is turned around its center like the line.</summary>
/// <param name="X">The center of the box.</param>
/// <param name="Y">The center of the box.</param>
/// <param name="Space">Whether a space separates it from the word before it in the line.</param>
public sealed record ImageTextWord(string Text, double X, double Y, double Width, double Height, bool Space = false);

/// <summary>How much of an image is looked at for text, and at which size.</summary>
public static class ImageTextBudget
{
    // Shrinking a long screenshot to one decode would leave its text unreadable.
    private const int ReadableEdge = 2_000;

    /// <summary>A part of an image at the size to recognize it. Small images keep their size here.</summary>
    public static ImageRegion Region(int sourceWidth, int sourceHeight, int x, int y, int width, int height)
    {
        double pixels = (double)width * height;
        double scale = Math.Min(
            Math.Sqrt(ImageRegion.MaxPixels / pixels), (double)ImageRegion.MaxEdge / Math.Max(width, height));
        scale = Math.Max(scale, (double)ReadableEdge / Math.Min(width, height));
        (int fitWidth, _) = ImageCopyBudget.Fit(width, height);
        scale = Math.Min(Math.Min(scale, 1.0), (double)fitWidth / width);
        return ImageCopyBudget.Region(sourceWidth, sourceHeight, x, y, width, height, scale);
    }

    /// <summary>
    /// The pieces to decode one after another. Neighbors overlap, and what lies across the middle of an
    /// overlap is found whole in both; it counts for the piece that owns its center.
    /// </summary>
    /// <param name="overlap">At least the height of the text.</param>
    /// <returns>The piece, and which rows or columns of the whole region it owns.</returns>
    public static IEnumerable<(ImageRegion Piece, int OwnedFrom, int OwnedTo)> Split(
        ImageRegion region, long maxPixels = ImageRegion.MaxPixels, int overlap = 256)
    {
        bool tall = region.Height >= region.Width;
        (int length, int across) = tall ? (region.Height, region.Width) : (region.Width, region.Height);
        int size = (int)Math.Clamp(maxPixels / across, 2 * overlap, ImageRegion.MaxEdge);
        if (length <= size)
        {
            yield return (region, 0, length);
            yield break;
        }
        for (int start = 0; ; start += size - overlap)
        {
            int part = Math.Min(size, length - start);
            bool last = start + part >= length;
            yield return (
                tall ? region with { Y = region.Y + start, Height = part } : region with { X = region.X + start, Width = part },
                start == 0 ? 0 : start + overlap / 2,
                last ? length : start + part - overlap / 2);
            if (last)
                yield break;
        }
    }
}
