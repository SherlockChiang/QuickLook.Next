namespace QuickLook.Next.Core;

public enum ImageBackdropKind { Checkerboard, White, Black }

/// <summary>
/// The small pictures that RasterHost shares and the App enlarges behind transparent images. The
/// checkerboard has one pixel for each cell.
/// </summary>
public static class ImageBackdropPattern
{
    public const int Cells = 512;
    public const int PlainSize = 8;

    public static int SizeOf(ImageBackdropKind kind)
        => kind == ImageBackdropKind.Checkerboard ? Cells : PlainSize;

    public static byte[] CreateBgra(ImageBackdropKind kind)
    {
        int size = SizeOf(kind);
        var pixels = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++)
        {
            Span<byte> pixel = pixels.AsSpan(i * 4, 4);
            pixel.Fill(kind switch
            {
                ImageBackdropKind.Black => 0,
                ImageBackdropKind.Checkerboard when ((i / size + i % size) & 1) != 0 => 0xCC,
                _ => 0xFF,
            });
            pixel[3] = 0xFF;
        }
        return pixels;
    }
}
