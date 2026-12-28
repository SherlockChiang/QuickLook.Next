using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class ImageRegionCopyTests
{
    [Fact]
    public void Part_of_a_huge_image_keeps_its_pixels_unless_it_is_too_large_itself()
    {
        Assert.Equal(
            new ImageRegion(20_000, 15_000, 5_000, 4_000, 6_000, 5_000),
            ImageCopyBudget.Region(20_000, 15_000, 5_000, 4_000, 6_000, 5_000));

        ImageRegion large = ImageCopyBudget.Region(20_000, 15_000, 1_000, 500, 18_999, 14_499);
        Assert.True(large.IsValidCopy());
        Assert.False(large.IsValid());
        Assert.True(large.Matches(20_000, 15_000, copy: true));
        Assert.InRange((long)large.Width * large.Height, 49_000_000, ImageCopyBudget.MaxPixels);
        Assert.Equal(18_999.0 / 14_499, (double)large.Width / large.Height, precision: 2);
        Assert.False(new ImageRegion(100, 100, 50, 0, 51, 10).IsValidCopy());
        Assert.False(new ImageRegion(100, 100, 0, 0, 0, 10).IsValidCopy());
    }

    [Fact]
    public void Part_is_cut_from_a_decode_of_any_size()
    {
        byte[] pixels = new byte[8 * 6 * 4];
        for (int i = 0; i < 8 * 6; i++)
            (pixels[i * 4], pixels[i * 4 + 1]) = ((byte)(i % 8), (byte)(i / 8));
        (byte[] same, int width, int height) = new ImageRegion(8, 6, 3, 2, 4, 3).CutFrom(pixels, 8, 6);
        Assert.Equal((4, 3), (width, height));
        Assert.Equal((3, 2), (same[0], same[1]));
        Assert.Equal((6, 4), (same[^4], same[^3]));

        (byte[] smaller, width, height) = new ImageRegion(80, 60, 30, 20, 40, 30).CutFrom(pixels, 8, 6);
        Assert.Equal((4, 3), (width, height));
        Assert.Equal(same, smaller);
        (_, width, height) = new ImageRegion(8000, 6000, 7999, 5999, 1, 1).CutFrom(pixels, 8, 6);
        Assert.Equal((1, 1), (width, height));
        Assert.Throws<ArgumentException>(() => new ImageRegion(8, 6, 0, 0, 1, 1).CutFrom(pixels, 8, 5));
    }
}
