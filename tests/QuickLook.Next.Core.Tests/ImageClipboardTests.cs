using System.Buffers.Binary;
using QuickLook.Next.App;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class ImageClipboardTests
{
    // Three columns by two rows; the blue channel numbers the pixels 1 to 6.
    private static byte[] Pixels(byte alpha = 255)
        => Enumerable.Range(1, 6).SelectMany(n => new byte[] { (byte)n, (byte)(n * 10), (byte)(n * 20), alpha }).ToArray();

    [Theory]
    [InlineData(0, 3, 2, "123456")]
    [InlineData(1, 2, 3, "415263")]
    [InlineData(2, 3, 2, "654321")]
    [InlineData(3, 2, 3, "362514")]
    [InlineData(-1, 2, 3, "362514")]
    public void Copy_is_turned_the_way_the_picture_is_shown(int turns, int columns, int rows, string expected)
    {
        byte[] dib = ImageClipboard.Write(ImageClipboard.FormatDib, Pixels(), 3, 2, turns);
        Assert.Equal((columns, rows), (ReadInt(dib, 4), ReadInt(dib, 8)));
        Assert.Equal(24, BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14)));
        int stride = (columns * 3 + 3) & ~3;
        Assert.Equal(40 + stride * rows, dib.Length);

        string shown = "";
        for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
                shown += dib[40 + (rows - 1 - row) * stride + column * 3];
        Assert.Equal(expected, shown);
    }

    [Fact]
    public void Transparent_image_keeps_its_alpha_and_has_a_white_background_elsewhere()
    {
        // Half-transparent red and an empty pixel, premultiplied.
        byte[] pixels = [0, 0, 128, 128, 0, 0, 0, 0];
        Assert.True(ImageClipboard.HasTransparency(pixels));
        Assert.False(ImageClipboard.HasTransparency(Pixels()));

        byte[] dib = ImageClipboard.Write(ImageClipboard.FormatDib, pixels, 2, 1, 0);
        Assert.Equal(new byte[] { 127, 127, 255, 255, 255, 255 }, dib[40..46]);
        byte[] v5 = ImageClipboard.Write(ImageClipboard.FormatDibV5, pixels, 2, 1, 0);
        Assert.Equal((124, 32), (ReadInt(v5, 0), BinaryPrimitives.ReadInt16LittleEndian(v5.AsSpan(14))));
        Assert.Equal(new byte[] { 0, 0, 255, 128, 0, 0, 0, 0 }, v5[124..]);
    }

    [Fact]
    public void Pixels_that_do_not_match_the_size_are_refused()
        => Assert.Throws<ArgumentException>(() => ImageClipboard.Write(ImageClipboard.FormatDib, Pixels(), 4, 2, 0));

    [Theory]
    [InlineData(8064, 6048, 8064, 6048)]
    [InlineData(1, 1, 1, 1)]
    public void Phone_photos_are_copied_at_full_size(long width, long height, int copyWidth, int copyHeight)
        => Assert.Equal((copyWidth, copyHeight), ImageCopyBudget.Fit(width, height));

    [Theory]
    [InlineData(20000, 15000)]
    [InlineData(1_000_000, 10)]
    [InlineData(3, 900_000)]
    public void Larger_images_shrink_into_the_budget(long width, long height)
    {
        var (copyWidth, copyHeight) = ImageCopyBudget.Fit(width, height);
        Assert.True(ImageCopyBudget.IsValid(copyWidth, copyHeight));
        Assert.True(copyWidth < width || copyHeight < height);
    }

    private static int ReadInt(byte[] bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
}
