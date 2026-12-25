namespace QuickLook.Next.Core;

/// <summary>
/// Bounds for copying an image to the clipboard. It covers the 48-megapixel photos of current
/// phones at full size; anything larger is scaled down in proportion.
/// </summary>
public static class ImageCopyBudget
{
    public const long MaxPixels = 50_000_000;
    public const int MaxBgraBytes = (int)(MaxPixels * 4);
    private const int MaxEdge = 60_000;

    public static bool IsValid(int width, int height)
        => width is > 0 and <= MaxEdge && height is > 0 and <= MaxEdge && (long)width * height <= MaxPixels;

    public static (int Width, int Height) Fit(long width, long height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        double scale = Math.Min(1.0, (double)MaxEdge / Math.Max(width, height));
        double pixels = width * (double)height * scale * scale;
        if (pixels > MaxPixels)
            scale *= Math.Sqrt(MaxPixels / pixels);
        return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }
}
