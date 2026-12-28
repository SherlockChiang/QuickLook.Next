namespace QuickLook.Next.App;

/// <summary>
/// The small picture that follows the mouse, with round corners and a soft shadow.
/// All sizes are physical pixels and the colours are premultiplied, as Windows draws it.
/// </summary>
internal sealed record DragPicture(int Width, int Height, int Margin, byte[] Bgra)
{
    private const double MaxEdge = 160;
    private const double CornerRadius = 6;
    private const double ShadowSize = 12;
    private const double ShadowDrop = 3;
    private const double ShadowOpacity = 0.35;

    public int InnerWidth => Width - 2 * Margin;
    public int InnerHeight => Height - 2 * Margin;

    /// <summary>Shrinks opaque pixels. A picture that is already small keeps its size.</summary>
    public static DragPicture? Create(byte[] source, int width, int height, double scale)
    {
        if (width <= 0 || height <= 0 || source.LongLength != (long)width * height * 4 || !(scale is > 0 and <= 10))
            return null;
        double factor = Math.Min(1, MaxEdge * scale / Math.Max(width, height));
        int innerWidth = Math.Max(1, (int)Math.Round(width * factor));
        int innerHeight = Math.Max(1, (int)Math.Round(height * factor));
        int margin = (int)Math.Ceiling(ShadowSize * scale);
        int fullWidth = innerWidth + 2 * margin, fullHeight = innerHeight + 2 * margin;
        double radius = Math.Min(CornerRadius * scale, Math.Min(innerWidth, innerHeight) / 2.0);
        byte[] pixels = new byte[fullWidth * fullHeight * 4];
        for (int y = 0; y < fullHeight; y++)
        {
            for (int x = 0; x < fullWidth; x++)
            {
                double centerX = x + 0.5 - margin, centerY = y + 0.5 - margin;
                double cover = Math.Clamp(0.5 - Outside(centerX, centerY, innerWidth, innerHeight, radius), 0, 1);
                double far = Math.Max(0, Outside(centerX, centerY - ShadowDrop * scale, innerWidth, innerHeight, radius));
                double near = Math.Max(0, 1 - far / (margin - ShadowDrop * scale));
                double alpha = cover + (1 - cover) * ShadowOpacity * near * near;
                int at = (y * fullWidth + x) * 4;
                if (cover > 0)
                {
                    int innerX = Math.Clamp(x - margin, 0, innerWidth - 1), innerY = Math.Clamp(y - margin, 0, innerHeight - 1);
                    Average(source, width, height, innerX, innerY, innerWidth, innerHeight, cover, pixels.AsSpan(at, 3));
                }
                pixels[at + 3] = (byte)Math.Round(alpha * 255);
            }
        }
        return new DragPicture(fullWidth, fullHeight, margin, pixels);
    }

    /// <summary>The point that stays under the mouse, given as a fraction of the picture.</summary>
    public (double X, double Y) Anchor(double fractionX, double fractionY)
        => (Margin + Math.Clamp(fractionX, 0, 1) * InnerWidth, Margin + Math.Clamp(fractionY, 0, 1) * InnerHeight);

    /// <summary>The distance to a rounded rectangle, negative inside it.</summary>
    private static double Outside(double x, double y, double width, double height, double radius)
    {
        double dx = Math.Abs(x - width / 2) - width / 2 + radius;
        double dy = Math.Abs(y - height / 2) - height / 2 + radius;
        double corner = Math.Sqrt(Math.Max(dx, 0) * Math.Max(dx, 0) + Math.Max(dy, 0) * Math.Max(dy, 0));
        return corner + Math.Min(Math.Max(dx, dy), 0) - radius;
    }

    private static void Average(
        byte[] source, int width, int height, int x, int y, int innerWidth, int innerHeight, double cover, Span<byte> result)
    {
        int left = (int)((long)x * width / innerWidth), top = (int)((long)y * height / innerHeight);
        int right = Math.Max(left + 1, (int)((x + 1L) * width / innerWidth));
        int bottom = Math.Max(top + 1, (int)((y + 1L) * height / innerHeight));
        long blue = 0, green = 0, red = 0;
        for (int row = top; row < bottom; row++)
        {
            int at = (row * width + left) * 4;
            for (int column = left; column < right; column++, at += 4)
            {
                blue += source[at];
                green += source[at + 1];
                red += source[at + 2];
            }
        }
        double share = cover / ((long)(right - left) * (bottom - top));
        result[0] = (byte)Math.Round(blue * share);
        result[1] = (byte)Math.Round(green * share);
        result[2] = (byte)Math.Round(red * share);
    }
}
