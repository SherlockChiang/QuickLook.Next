using System.Numerics;
using System.Runtime.InteropServices;

namespace QuickLook.Next.Core;

/// <summary>Whether something shows through a decoded image.</summary>
public static class ImageTransparency
{
    // Scaling can leave slightly less than full opacity in an image without transparent parts.
    private const uint LeastOpaque = 250u << 24;

    /// <param name="bgra">Whole pixels of four bytes, with the alpha value in the last one.</param>
    public static bool IsVisible(ReadOnlySpan<byte> bgra)
    {
        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(bgra);
        var least = new Vector<uint>(LeastOpaque);
        while (pixels.Length >= Vector<uint>.Count)
        {
            if (Vector.LessThanAny(new Vector<uint>(pixels), least))
                return true;
            pixels = pixels[Vector<uint>.Count..];
        }
        foreach (uint pixel in pixels)
            if (pixel < LeastOpaque)
                return true;
        return false;
    }
}
