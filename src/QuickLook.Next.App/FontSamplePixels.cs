namespace QuickLook.Next.App;

internal static class FontSamplePixels
{
    /// <summary>
    /// Gives black letters the color of the App's text. The picture is premultiplied BGRA, and the colors
    /// of emoji stay as they are.
    /// </summary>
    public static byte[] Colored(NativeRasterImage sample, (byte A, byte R, byte G, byte B) ink)
    {
        byte[] pixels = sample.Bgra.AsSpan(0, sample.Width * sample.Height * 4).ToArray();
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int alpha = pixels[i + 3];
            if (alpha == 0 || (pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0)
                continue;
            alpha = Scale(alpha, ink.A);
            pixels[i] = (byte)Scale(ink.B, alpha);
            pixels[i + 1] = (byte)Scale(ink.G, alpha);
            pixels[i + 2] = (byte)Scale(ink.R, alpha);
            pixels[i + 3] = (byte)alpha;
        }
        return pixels;

        static int Scale(int value, int alpha) => (value * alpha + 127) / 255;
    }
}
