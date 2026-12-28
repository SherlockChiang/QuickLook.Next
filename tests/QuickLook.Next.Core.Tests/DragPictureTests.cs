using Xunit;

namespace QuickLook.Next.App;

public sealed class DragPictureTests
{
    private static byte[] Solid(int width, int height, byte blue, byte green, byte red)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int at = 0; at < pixels.Length; at += 4)
            (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = (blue, green, red, 255);
        return pixels;
    }

    private static (byte Blue, byte Green, byte Red, byte Alpha) At(DragPicture picture, int x, int y)
    {
        int at = (y * picture.Width + x) * 4;
        return (picture.Bgra[at], picture.Bgra[at + 1], picture.Bgra[at + 2], picture.Bgra[at + 3]);
    }

    [Theory]
    [InlineData(1600, 800, 1.0, 160, 80)]
    [InlineData(800, 1600, 1.5, 120, 240)]
    [InlineData(100, 60, 1.0, 100, 60)]
    [InlineData(4000, 3, 1.0, 160, 1)]
    public void The_picture_keeps_its_shape_and_never_grows(int width, int height, double scale, int innerWidth, int innerHeight)
    {
        DragPicture picture = DragPicture.Create(Solid(width, height, 10, 20, 30), width, height, scale)!;

        Assert.Equal((innerWidth, innerHeight), (picture.InnerWidth, picture.InnerHeight));
        Assert.Equal(picture.Width * picture.Height * 4, picture.Bgra.Length);
    }

    [Fact]
    public void The_corners_are_round_and_the_shadow_ends_inside_the_picture()
    {
        DragPicture picture = DragPicture.Create(Solid(320, 320, 0, 128, 255), 320, 320, 1)!;
        int middle = picture.Width / 2;

        Assert.Equal(((byte)0, (byte)128, (byte)255, (byte)255), At(picture, middle, middle));
        Assert.Equal(255, At(picture, middle, picture.Margin).Alpha);
        Assert.InRange(At(picture, picture.Margin, picture.Margin).Alpha, 1, 200);
        Assert.InRange(At(picture, middle, picture.Height - picture.Margin + 2).Alpha, 1, 128);
        for (int edge = 0; edge < picture.Width; edge++)
        {
            Assert.InRange(At(picture, edge, 0).Alpha, 0, 2);
            Assert.InRange(At(picture, 0, edge).Alpha, 0, 8);
            Assert.InRange(At(picture, edge, picture.Height - 1).Alpha, 0, 8);
        }
    }

    [Fact]
    public void Colours_are_averaged_and_never_brighter_than_their_opacity()
    {
        byte[] stripes = Solid(640, 640, 0, 0, 0);
        for (int at = 0; at < stripes.Length; at += 8)
            stripes[at] = stripes[at + 1] = stripes[at + 2] = 200;
        DragPicture picture = DragPicture.Create(stripes, 640, 640, 1)!;

        Assert.Equal(((byte)100, (byte)100, (byte)100, (byte)255), At(picture, picture.Width / 2, picture.Height / 2));
        for (int at = 0; at < picture.Bgra.Length; at += 4)
            Assert.True(Math.Max(picture.Bgra[at], Math.Max(picture.Bgra[at + 1], picture.Bgra[at + 2])) <= picture.Bgra[at + 3]);
    }

    [Fact]
    public void The_mouse_holds_the_point_that_was_pressed()
    {
        DragPicture picture = DragPicture.Create(Solid(1600, 800, 1, 2, 3), 1600, 800, 1)!;

        Assert.Equal((picture.Margin + 40.0, picture.Margin + 60.0), picture.Anchor(0.25, 0.75));
        Assert.Equal((picture.Margin + 160.0, (double)picture.Margin), picture.Anchor(7, -1));
    }

    [Fact]
    public void Unusable_pixels_give_no_picture()
    {
        Assert.Null(DragPicture.Create([], 0, 0, 1));
        Assert.Null(DragPicture.Create(new byte[15], 2, 2, 1));
        Assert.Null(DragPicture.Create(new byte[16], 2, 2, 0));
        Assert.Null(DragPicture.Create(new byte[16], 2, 2, double.NaN));
    }
}
