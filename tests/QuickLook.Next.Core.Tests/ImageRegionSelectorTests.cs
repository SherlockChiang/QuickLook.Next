using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ImageRegionSelectorTests
{
    // 1000 × 600 pixels shown at half size in the middle of 700 × 500 DIPs: from (100, 100) to (600, 400).
    private static (ImageViewState View, ImageRegionSelector Selector) Create(double dpi = 1)
    {
        var view = new ImageViewState();
        view.SetSource(1000, 600);
        view.SetViewport(700, 500, dpi);
        view.SetScale(0.5 * dpi);
        return (view, new ImageRegionSelector(view));
    }

    private static void Drag(ImageRegionSelector selector, double fromX, double fromY, double toX, double toY)
    {
        selector.Press(fromX, fromY);
        selector.Drag((fromX + toX) / 2, (fromY + toY) / 2);
        selector.Drag(toX, toY);
        selector.Release();
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    public void Drag_selects_the_pixels_under_it_in_any_direction(double dpi)
    {
        (_, ImageRegionSelector selector) = Create(dpi);
        Drag(selector, 150, 140, 250, 180);
        Assert.Equal(new ImageArea(100, 80, 200, 80), selector.Area);
        Assert.Equal(new ImageViewLayout(150, 140, 100, 40), selector.Rect);
        Assert.Equal(new ImageRegion(1000, 600, 100, 80, 200, 80), selector.ToRegion());

        Drag(selector, 500, 300, 400, 250);
        Assert.Equal(new ImageArea(600, 300, 200, 100), selector.Area);
    }

    [Fact]
    public void Touched_pixels_belong_to_the_selection_and_the_image_limits_it()
    {
        (ImageViewState view, ImageRegionSelector selector) = Create();
        view.SetScale(8);
        (double left, double top) = (view.Layout().Left, view.Layout().Top);
        Drag(selector, left + 4003, top + 2403, left + 4039, top + 2421);
        Assert.Equal(new ImageArea(500, 300, 5, 3), selector.Area);

        view.Fit();
        Drag(selector, 300, 200, -50, 900);
        Assert.Equal(0, selector.Area!.Value.X);
        Assert.Equal(600, selector.Area.Value.Bottom);
    }

    [Fact]
    public void Click_takes_the_selection_away_and_a_shaky_one_draws_nothing()
    {
        (_, ImageRegionSelector selector) = Create();
        Drag(selector, 300, 200, 302, 203);
        Assert.False(selector.HasArea);
        Assert.Null(selector.ToRegion());

        Drag(selector, 150, 140, 250, 180);
        Drag(selector, 200, 160, 201, 161); // Inside, it changes nothing either.
        Assert.Equal(new ImageArea(100, 80, 200, 80), selector.Area);
        Drag(selector, 500, 350, 501, 351);
        Assert.False(selector.HasArea);
    }

    [Theory]
    [InlineData(150, 160, (int)ImageRegionGrip.Left)]
    [InlineData(145, 135, (int)(ImageRegionGrip.Left | ImageRegionGrip.Top))]
    [InlineData(252, 182, (int)(ImageRegionGrip.Right | ImageRegionGrip.Bottom))]
    [InlineData(200, 141, (int)ImageRegionGrip.Top)]
    [InlineData(200, 160, (int)ImageRegionGrip.Inside)]
    [InlineData(200, 195, (int)ImageRegionGrip.Outside)]
    public void Press_takes_hold_of_the_side_corner_or_middle_below_it(double x, double y, int grip)
    {
        (_, ImageRegionSelector selector) = Create();
        Assert.Equal(ImageRegionGrip.Outside, selector.HitTest(x, y));
        Drag(selector, 150, 140, 250, 180);
        Assert.Equal((ImageRegionGrip)grip, selector.HitTest(x, y));
    }

    [Fact]
    public void Sides_move_alone_and_may_pass_each_other()
    {
        (_, ImageRegionSelector selector) = Create();
        Drag(selector, 150, 140, 250, 180);
        Drag(selector, 250, 160, 270, 300);
        Assert.Equal(new ImageArea(100, 80, 240, 80), selector.Area);
        Drag(selector, 150, 140, 160, 150);
        Assert.Equal(new ImageArea(120, 100, 220, 60), selector.Area);
        Drag(selector, 160, 165, 300, 165); // The left side goes beyond the right one.
        Assert.Equal(new ImageArea(340, 100, 60, 60), selector.Area);
        Drag(selector, 300, 165, 270, 165); // Onto the other side: one pixel is left.
        Assert.Equal(1, selector.Area!.Value.Width);
    }

    [Fact]
    public void Middle_moves_the_selection_but_not_out_of_the_image()
    {
        (_, ImageRegionSelector selector) = Create();
        Drag(selector, 150, 140, 250, 180);
        Drag(selector, 200, 160, 230, 170);
        Assert.Equal(new ImageArea(160, 100, 200, 80), selector.Area);
        Drag(selector, 230, 170, -900, 900);
        Assert.Equal(new ImageArea(0, 520, 200, 80), selector.Area);
    }

    [Fact]
    public void Selection_stays_on_its_part_while_the_view_changes()
    {
        (ImageViewState view, ImageRegionSelector selector) = Create();
        Drag(selector, 150, 140, 250, 180);
        ImageRegion region = selector.ToRegion()!;

        view.ZoomBy(3, 150, 140);
        Assert.Equal(new ImageArea(100, 80, 200, 80), selector.Area);
        Assert.Equal(300, selector.Rect!.Value.Width, precision: 6);
        Assert.Equal(150, selector.Rect.Value.Left, precision: 0);
        for (int turns = 1; turns <= 4; turns++)
        {
            view.Rotate(1);
            Assert.Equal(region, selector.ToRegion());
            Assert.Equal(turns % 2 == 0 ? (200, 80) : (80, 200), (selector.Area!.Value.Width, selector.Area.Value.Height));
        }

        // Turned clockwise, the left side of the picture is on top.
        view.Rotate(1);
        Assert.Equal(new ImageArea(440, 100, 80, 200), selector.Area);
        view.Rotate(1);
        Assert.Equal(new ImageArea(700, 440, 200, 80), selector.Area);
        view.Rotate(1);
        Assert.Equal(new ImageArea(80, 700, 80, 200), selector.Area);
    }

    [Fact]
    public void Selection_drawn_on_a_turned_image_is_kept_in_pixels_of_the_file()
    {
        (ImageViewState view, ImageRegionSelector selector) = Create();
        view.Rotate(1);
        view.Fit();
        ImageViewLayout all = view.Layout();
        Drag(selector, all.Left, all.Top, all.Left + all.Width / 2, all.Top + all.Height / 4);
        Assert.Equal((300, 250), (selector.Area!.Value.Width, selector.Area.Value.Height));
        // The upper left of the turned image is the lower left of the file.
        Assert.Equal(new ImageRegion(1000, 600, 0, 300, 250, 300), selector.ToRegion());
    }

    [Fact]
    public void Region_text_follows_zoom_but_expires_on_rotation_even_if_the_source_crop_is_identical()
    {
        var (view, selector) = Create();
        Drag(selector, 150, 140, 250, 180);
        var read = selector.CaptureTextRegion()!.Value;
        view.ZoomBy(3, 150, 140);
        Assert.Equal(read, selector.CaptureTextRegion());
        view.Rotate(1);
        var turned = selector.CaptureTextRegion()!.Value;
        Assert.Equal(read.Region, turned.Region);
        Assert.NotEqual(read, turned);
        Assert.Equal(1, turned.QuarterTurns);
    }

    [Fact]
    public void Region_text_expires_on_move_clear_or_recreating_the_same_selection()
    {
        var (view, selector) = Create();
        Drag(selector, 150, 140, 250, 180);
        var original = selector.CaptureTextRegion()!.Value;
        Drag(selector, 200, 160, 230, 180);
        Assert.NotEqual(original, selector.CaptureTextRegion());
        Drag(selector, 550, 300, 550, 300);
        Assert.Null(selector.CaptureTextRegion());
        var recreated = new ImageRegionSelector(view);
        Drag(recreated, 150, 140, 250, 180);
        var again = recreated.CaptureTextRegion()!.Value;
        Assert.Equal(original.Region, again.Region);
        Assert.NotEqual(original, again);
    }

    [Fact]
    public void Turning_the_image_ends_a_drag()
    {
        (ImageViewState view, ImageRegionSelector selector) = Create();
        selector.Press(150, 140);
        selector.Drag(250, 180);
        view.Rotate(1);
        ImageRegion region = selector.ToRegion()!;
        selector.Drag(300, 300);
        Assert.False(selector.IsDragging);
        Assert.Equal(region, selector.ToRegion());
    }

    [Theory]
    [InlineData(100, 100, 200, 100, 180, 208)] // below, on the right
    [InlineData(100, 300, 200, 90, 180, 262)]  // no room below: above
    [InlineData(100, 5, 200, 390, 180, 357)]   // neither: inside
    [InlineData(0, 100, 50, 100, 0, 208)]      // never beside the view
    [InlineData(300, -900, 5000, 5000, 372, 362)]
    public void Buttons_stay_in_view(double x, double y, double width, double height, double barX, double barY)
        => Assert.Equal(
            (barX, barY), ImageRegionSelector.PlaceBar(new ImageViewLayout(x, y, width, height), 120, 30, 500, 400));
}
