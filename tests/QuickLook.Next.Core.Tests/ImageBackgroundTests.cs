using QuickLook.Next.App;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class ImageBackgroundTests
{
    [Fact]
    public void Every_background_is_reached_and_survives_the_settings()
    {
        var seen = new List<ImageBackground>();
        ImageBackground background = ImageBackground.Window;
        do
        {
            seen.Add(background);
            Assert.Equal(background, ImageBackgroundPolicy.Parse(ImageBackgroundPolicy.ToSetting(background)));
            background = ImageBackgroundPolicy.Next(background);
        }
        while (background != ImageBackground.Window && seen.Count < 10);

        Assert.Equal(Enum.GetValues<ImageBackground>(), seen);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("pink")]
    public void An_unknown_setting_is_the_window(string? setting)
        => Assert.Equal(ImageBackground.Window, ImageBackgroundPolicy.Parse(setting));

    [Fact]
    public void Every_background_but_the_window_has_a_picture()
    {
        Assert.Null(ImageBackgroundPolicy.KindOf(ImageBackground.Window));
        Assert.Equal(
            Enum.GetValues<ImageBackdropKind>().Select(kind => (ImageBackdropKind?)kind),
            Enum.GetValues<ImageBackground>().Skip(1).Select(ImageBackgroundPolicy.KindOf));
    }

    [Theory]
    [InlineData(ImageBackdropKind.Checkerboard, 8, 8)]
    [InlineData(ImageBackdropKind.White, 99.5 / 8, 49.5 / 8)]
    public void The_background_ends_on_whole_pixels_inside_the_image(ImageBackdropKind kind, double scaleX, double scaleY)
    {
        // 100.4 to 300.6 and 50 to 149.2 in physical pixels.
        var placed = Place(new(50.2, 25, 100.1, 49.6), 400, 300, dpi: 2, kind)!.Value;

        Assert.Equal((50.5, 25.0, scaleX, scaleY), (placed.Left, placed.Top, placed.ScaleX, placed.ScaleY));
        Assert.Equal((150.0, 74.5), End(placed));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public void An_image_on_whole_pixels_is_covered_completely(double dpi)
    {
        var image = new ImageViewLayout(13 / dpi, 7 / dpi, 641 / dpi, 333 / dpi);

        foreach (ImageBackdropKind kind in Enum.GetValues<ImageBackdropKind>())
        {
            var placed = Place(image, 1000, 800, dpi, kind)!.Value;
            var (right, bottom) = End(placed);

            Assert.Equal((13.0, 7.0, 654.0, 340.0), (
                Math.Round(placed.Left * dpi, 6), Math.Round(placed.Top * dpi, 6),
                Math.Round(right * dpi, 6), Math.Round(bottom * dpi, 6)));
        }
    }

    [Fact]
    public void The_checkerboard_moves_with_an_enlarged_image()
    {
        var first = Place(new(-50_000, -3, 200_000, 900), 1200, 800, dpi: 1)!.Value;
        var moved = Place(new(-50_005, -3, 200_000, 900), 1200, 800, dpi: 1)!.Value;

        Assert.Equal((0.0, -3.0), (first.Left, first.Top));
        Assert.Equal((-5.0, -3.0), (moved.Left, moved.Top));
        Assert.Equal((1200.0, 800.0), End(first));
        Assert.Equal((1200.0, 800.0), End(moved));
    }

    [Theory]
    [InlineData(1200, 800)]
    [InlineData(3840, 2160)]
    [InlineData(4090, 700)]
    [InlineData(7680, 4320)]
    [InlineData(20_000, 100)]
    public void One_checkerboard_is_large_enough_for_any_window(double width, double height)
    {
        // The image begins almost two cells before the window.
        var placed = Place(new(-15.9, -15.9, 100_000, 100_000), width, height, dpi: 1)!.Value;

        var (right, bottom) = End(placed);
        Assert.Equal((width, height), (Math.Round(right, 6), Math.Round(bottom, 6)));
        Assert.True(Math.Max(placed.Columns, placed.Rows) <= ImageBackdropPattern.Cells);
        Assert.Equal(width <= 4080 && height <= 4080, placed.ScaleX == 8);
    }

    [Theory]
    [InlineData(500, 10, 100, 100)]
    [InlineData(-200, 10, 100, 100)]
    [InlineData(10, 10, 0.3, 100)]
    [InlineData(double.NaN, 10, 100, 100)]
    public void Nothing_is_drawn_for_an_image_that_is_not_in_sight(double left, double top, double width, double height)
        => Assert.Null(Place(new(left, top, width, height), 400, 300, dpi: 1));

    private static (double Right, double Bottom) End(ImageBackdropPlace placed)
        => (placed.Left + placed.Columns * placed.ScaleX, placed.Top + placed.Rows * placed.ScaleY);

    private static ImageBackdropPlace? Place(
        ImageViewLayout image, double width, double height, double dpi,
        ImageBackdropKind kind = ImageBackdropKind.Checkerboard)
        => ImageBackgroundPolicy.Place(kind, image, width, height, dpi);

    [Theory]
    [InlineData(ImageBackdropKind.Checkerboard, 0xFF, 0xCC)]
    [InlineData(ImageBackdropKind.White, 0xFF, 0xFF)]
    [InlineData(ImageBackdropKind.Black, 0, 0)]
    public void The_shared_pictures_are_opaque_and_the_checkerboard_begins_with_white(
        ImageBackdropKind kind, int even, int odd)
    {
        byte[] pixels = ImageBackdropPattern.CreateBgra(kind);
        int size = ImageBackdropPattern.SizeOf(kind);

        Assert.Equal(size * size * 4, pixels.Length);
        Assert.False(ImageTransparency.IsVisible(pixels));
        for (int y = 0; y < size; y += size == ImageBackdropPattern.Cells ? 73 : 1)
            for (int x = 0; x < size; x++)
                Assert.Equal((x + y) % 2 == 0 ? even : odd, pixels[(y * size + x) * 4 + 1]);
    }

    [Fact]
    public void A_single_transparent_pixel_is_found_wherever_it_is()
    {
        var pixels = new byte[37 * 4];
        Assert.False(ImageTransparency.IsVisible([]));
        for (int at = 0; at < 37; at++)
        {
            Array.Fill(pixels, (byte)255);
            Assert.False(ImageTransparency.IsVisible(pixels));
            pixels[at * 4 + 3] = 200;
            Assert.True(ImageTransparency.IsVisible(pixels));
        }
    }

    [Theory]
    [InlineData(255, false)]
    [InlineData(250, false)]
    [InlineData(249, true)]
    [InlineData(0, true)]
    public void Rounding_does_not_make_an_image_transparent(byte alpha, bool expected)
    {
        // Black, so that only the alpha value can decide.
        var pixels = new byte[64 * 4];
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = alpha;

        Assert.Equal(expected, ImageTransparency.IsVisible(pixels));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    public void An_animation_tells_whether_something_shows_through(int transparentFrame, bool expected)
    {
        using var owner = SharedSectionOwner.Create(5 * 16);
        SharedSectionView view = owner.MapWritable();
        for (int i = 0; i < 5 * 16; i++)
            view.WritableBytes[i] = i / 16 == transparentFrame ? (byte)0 : (byte)255;
        var frames = new NativeAnimationFrames(
            2, 2, view, [.. Enumerable.Range(0, 5).Select(i => new NativeAnimationFrameDescriptor(50, i * 16))]);

        Assert.Equal(expected, frames.HasTransparency());
        frames.Dispose();
        Assert.False(frames.HasTransparency());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_host_reports_transparency_with_the_surface(bool transparent)
    {
        var message = new PreviewSurface("request", 1234, 64, 32, 96, PreviewSurfaceFormats.SdrBgra8) { HasTransparency = transparent };

        Assert.Equal(message, ProtocolJson.Deserialize(ProtocolJson.Serialize(message)));
    }

    [Fact]
    public void A_background_is_requested_and_transferred()
    {
        foreach (ControlMessage message in new ControlMessage[]
        {
            new PreviewImageBackdropOpen("request", ImageBackdropKind.Black),
            new PreviewImageBackdropReady("request", 1234, "transfer"),
            new HostReady(1) { ImageBackdropSupported = true },
        })
            Assert.Equal(message, ProtocolJson.Deserialize(ProtocolJson.Serialize(message)));
    }
}
