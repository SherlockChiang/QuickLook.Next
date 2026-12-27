namespace QuickLook.Next.App;

internal static class VideoFramePolicy
{
    public const int ThumbnailWidth = 192;
    public const int ThumbnailHeight = 108;
    public const int BucketMs = 250;

    // Match the slider template's 14 DIP thumb. The centre stops half a thumb from either end.
    public static TimeSpan Position(double x, double width, TimeSpan duration)
    {
        if (width <= 14 || !double.IsFinite(width) || !double.IsFinite(x) || duration <= TimeSpan.Zero)
            return TimeSpan.Zero;
        return TimeSpan.FromTicks((long)(Math.Clamp((x - 7) / (width - 14), 0, 1) * duration.Ticks));
    }

    public static (int Width, int Height) Fit(uint width, uint height, int maxWidth, int maxHeight)
    {
        if (width is 0 or > 16384 || height is 0 or > 16384 || maxWidth <= 0 || maxHeight <= 0)
            return default;
        double scale = Math.Min(1, Math.Min((double)maxWidth / width, (double)maxHeight / height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    // MediaComposition may pad an odd video dimension to the next even pixel.
    public static bool Matches(int expected, uint actual)
        => expected is > 0 and <= 4096 && (actual == expected || actual == expected + (expected & 1));

    public static TimeSpan Sample(TimeSpan position, TimeSpan duration)
        => TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, Math.Max(0, duration.Ticks - 1)));
}
