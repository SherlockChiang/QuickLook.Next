using System.Runtime.InteropServices;

namespace QuickLook.Next.App;

/// <summary>
/// A part of the preview window as Windows shows it, in physical pixels. The image itself lives in a surface
/// that XAML cannot read back, and this way a turned image or a running animation looks the same too.
/// </summary>
internal sealed record WindowPicture(int Width, int Height, byte[] Bgra)
{
    private const int MaxPixels = 64 * 1024 * 1024;
    private const uint ClientOnly = 1, RenderFullContent = 2;

    /// <summary>Reads only a window of this process. The area is cut to the client area.</summary>
    public static unsafe WindowPicture? Read(nint window, int left, int top, int width, int height)
    {
        if (!GetClientRect(window, out Bounds client) || client.Right <= 0 || client.Bottom <= 0
            || (long)client.Right * client.Bottom > MaxPixels)
            return null;
        int right = (int)Math.Min(client.Right, (long)left + width), bottom = (int)Math.Min(client.Bottom, (long)top + height);
        left = Math.Max(0, left);
        top = Math.Max(0, top);
        if (right <= left || bottom <= top)
            return null;

        nint device = CreateCompatibleDC(0), bitmap = 0, previous = 0;
        if (device == 0)
            return null;
        try
        {
            // Negative, because the first row is the upper one.
            var header = new Header { Size = sizeof(Header), Width = client.Right, Height = -client.Bottom, Planes = 1, BitCount = 32 };
            bitmap = CreateDIBSection(device, header, 0, out byte* bits, 0, 0);
            if (bitmap == 0 || bits is null)
                return null;
            previous = SelectObject(device, bitmap);
            if (!PrintWindow(window, device, ClientOnly | RenderFullContent))
                return null;
            GdiFlush();
            int rowBytes = (right - left) * 4;
            byte[] pixels = new byte[rowBytes * (bottom - top)];
            for (int row = top; row < bottom; row++)
            {
                new ReadOnlySpan<byte>(bits + ((long)row * client.Right + left) * 4, rowBytes)
                    .CopyTo(pixels.AsSpan((row - top) * rowBytes));
            }
            for (int alpha = 3; alpha < pixels.Length; alpha += 4)
                pixels[alpha] = 255;
            return new WindowPicture(right - left, bottom - top, pixels);
        }
        finally
        {
            if (previous != 0)
                SelectObject(device, previous);
            if (bitmap != 0)
                DeleteObject(bitmap);
            DeleteDC(device);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, ImageSize, PixelsPerMeterX, PixelsPerMeterY, ColorsUsed, ColorsImportant;
    }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out Bounds bounds);
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint window, nint device, uint flags);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint device);
    [DllImport("gdi32.dll")]
    private static extern unsafe nint CreateDIBSection(
        nint device, in Header header, uint usage, out byte* bits, nint section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint device, nint item);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint item);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint device);
    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
}
