using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PdfPageLayoutTests
{
    private static readonly PdfPageGeometry[] Mixed =
        [new(800, 1100), new(1600, 1100), new(400, 260), new(2000, 100)];

    private static PdfPageLayout Create(int count, PdfPageGeometry[]? sizes)
    {
        var layout = new PdfPageLayout(16);
        layout.Reset(count, 800, 1100, sizes);
        return layout;
    }

    [Fact]
    public void Every_page_fits_the_width_by_its_own_size()
    {
        PdfPageLayout layout = Create(4, Mixed);

        Assert.True(layout.Arrange(1000, 2000, 1));

        Assert.Equal([1000, 1000, 640, 1000], Enumerable.Range(0, 4).Select(layout.Width));
        Assert.Equal([1375, 688, 416, 50], Enumerable.Range(0, 4).Select(layout.Height));
        Assert.Equal([0, 1391, 2095, 2527], Enumerable.Range(0, 4).Select(layout.Top));
        Assert.Equal((1000d, 2577d), (layout.ContentWidth, layout.TotalHeight));
        Assert.Equal([1.25, 0.625, 1.6], new[] { 0, 1, 2 }.Select(layout.ScaleOf));
    }

    [Fact]
    public void Wide_pages_also_fit_the_height_but_never_shrink_to_a_strip()
    {
        PdfPageLayout layout = Create(2, Mixed);

        layout.Arrange(1000, 550, 1);
        Assert.Equal((1000d, 1375d), (layout.Width(0), layout.Height(0)));
        Assert.Equal((800d, 550d), (layout.Width(1), layout.Height(1)));

        layout.Arrange(1000, 40, 1);
        Assert.Equal((500d, 344d), (layout.Width(1), layout.Height(1)));
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public void Pages_cover_whole_pixels_on_scaled_displays(double pixelsPerDip)
    {
        PdfPageLayout layout = Create(4, Mixed);

        layout.Arrange(777.3, 900, pixelsPerDip);

        for (int index = 0; index < layout.Count; index++)
        {
            Assert.Equal(Math.Round(layout.Width(index) * pixelsPerDip), layout.Width(index) * pixelsPerDip, precision: 6);
            Assert.Equal(Math.Round(layout.Height(index) * pixelsPerDip), layout.Height(index) * pixelsPerDip, precision: 6);
            Assert.InRange(layout.Width(index), 1, 778);
        }
    }

    [Fact]
    public void Arranging_reports_only_real_changes()
    {
        PdfPageLayout layout = Create(1, null);

        Assert.True(layout.Arrange(1000, 900, 1));
        Assert.False(layout.Arrange(1000, 900, 1));
        Assert.False(layout.Arrange(1001, 899, 1));
        // Upright pages do not depend on the height.
        Assert.False(layout.Arrange(1000, 500, 1));
        Assert.True(layout.Arrange(1010, 500, 1));
        // The largest fitted size is reached.
        Assert.True(layout.Arrange(2000, 500, 1));
        Assert.False(layout.Arrange(3000, 500, 1));
    }

    [Fact]
    public void Pages_without_a_usable_size_are_as_large_as_the_first_page()
    {
        PdfPageGeometry[] sizes = [new(500, 1000), new(double.NaN, 10), new(0, 10), new(-1, 5), new(300, double.PositiveInfinity)];
        PdfPageLayout layout = Create(7, sizes);
        layout.Arrange(500, 900, 1);
        Assert.All(Enumerable.Range(0, 7), index => Assert.Equal((500d, 1000d), (layout.Width(index), layout.Height(index))));

        // The host may also report more sizes than pages, or an unusable first page.
        layout = Create(1, sizes);
        Assert.Equal(1, layout.Count);
        layout.Reset(2, double.NaN, double.PositiveInfinity, [new(double.NaN, 1)]);
        Assert.True(layout.Arrange(500, 900, double.NaN));
        Assert.All(new[] { 0, 1 }, index => Assert.InRange(layout.Width(index), 1, 500));
    }
}

public sealed class PdfPageRasterTests
{
    [Fact]
    public void Pages_are_drawn_at_the_pixels_they_cover()
    {
        Assert.Equal((992, 1404), PdfPageRaster.Target(992, 1404, 1));
        Assert.Equal((1984, 2808), PdfPageRaster.Target(992, 1404, 2));
        (int width, int height) = PdfPageRaster.Target(992, 1404, 12);
        Assert.InRange((long)width * height, PdfRenderBudget.MaxPixels * 99 / 100, PdfRenderBudget.MaxPixels * 101 / 100);
    }

    [Fact]
    public void Hidden_pages_share_what_the_visible_ones_leave()
    {
        Assert.Equal(6_000_000, PdfPageRaster.HiddenPagePixels(3_000_000, 3));
        Assert.Equal(5_000_000, PdfPageRaster.HiddenPagePixels(13_000_000, 3));
        Assert.Equal(2_000_000, PdfPageRaster.HiddenPagePixels(40_000_000, 3));
        Assert.Equal(6_000_000, PdfPageRaster.HiddenPagePixels(0, 0));
    }

    [Theory]
    [InlineData(1000, 1000, true, false)]
    [InlineData(1000, 1001, true, false)]
    [InlineData(1000, 1010, true, true)]
    [InlineData(1000, 990, true, true)]
    [InlineData(1000, 1010, false, true)]
    [InlineData(1000, 700, false, false)]
    [InlineData(1000, 600, false, true)]
    public void Pages_are_drawn_again_only_for_a_visible_gain(int rendered, int target, bool isVisible, bool expected)
        => Assert.Equal(expected, PdfPageRaster.NeedsRender(rendered, target, isVisible));

    [Fact]
    public void A_surface_for_the_present_view_is_shown_pixel_by_pixel()
    {
        Assert.Equal((0.5, 0d, 0d), PdfPageRaster.Place(500, 700, 1000, 1400, 2));
        // The host rounds the height by itself.
        Assert.Equal((0.5, 0d, 0d), PdfPageRaster.Place(500, 700, 1000, 1401, 2));
        // An older surface is stretched until the new one arrives, and one of another shape is not distorted.
        Assert.Equal((1d, 0d, 0d), PdfPageRaster.Place(500, 700, 500, 700, 2));
        Assert.Equal((0.5, 0d, 225d), PdfPageRaster.Place(500, 700, 1000, 500, 1));
    }

    [Fact]
    public void Pages_snap_to_whole_pixels()
    {
        Assert.Equal(0, PdfPageRaster.SnapToPixel(12, 1.5, 3));
        Assert.Equal(-0.1, PdfPageRaster.SnapToPixel(12.2, 1, 2), precision: 6);
        Assert.Equal(0.1, PdfPageRaster.SnapToPixel(-3.2, 1, 2), precision: 6);
        Assert.Equal(0, PdfPageRaster.SnapToPixel(100.0001, 1, 1));
    }
}

public sealed class PageZoomTests
{
    [Fact]
    public void Steps_return_exactly_to_the_fitted_size()
    {
        double zoom = PageZoom.Fit;
        for (int step = 0; step < 5; step++)
            zoom = PageZoom.By(zoom, PageZoom.Step);
        Assert.Equal(2.48832, zoom, precision: 6);
        for (int step = 0; step < 5; step++)
            zoom = PageZoom.By(zoom, 1 / PageZoom.Step);
        Assert.Equal(PageZoom.Fit, zoom);

        // A pinch may leave any size; no step jumps over the fitted one.
        Assert.Equal(PageZoom.Fit, PageZoom.By(1.1, 1 / PageZoom.Step));
        Assert.Equal(PageZoom.Fit, PageZoom.By(0.9, PageZoom.Step));
        Assert.Equal(1.0999, PageZoom.By(1.0999 * PageZoom.Step, 1 / PageZoom.Step), precision: 6);
    }

    [Fact]
    public void Zoom_is_bounded()
    {
        Assert.Equal(PageZoom.Max, PageZoom.By(PageZoom.Max, PageZoom.Step));
        Assert.Equal(PageZoom.Min, PageZoom.By(PageZoom.Min, 1 / PageZoom.Step));
    }

    [Fact]
    public void The_point_under_the_pointer_stays_in_place()
    {
        // 300 + 100 of 1000 is 40 percent of the content, and still is at twice the size.
        double offset = PageZoom.Offset(300, 100, 1000, 500, 1, 2, isCentered: false);
        Assert.Equal(700, offset);
        Assert.Equal(300, PageZoom.Offset(offset, 100, 1000, 500, 2, 1, isCentered: false));

        // Content narrower than the viewer has room on both sides: 100 at 800, none at 1600.
        offset = PageZoom.Offset(0, 500, 800, 1000, 1, 2, isCentered: true);
        Assert.Equal(300, offset);
        Assert.Equal(0, PageZoom.Offset(offset, 500, 800, 1000, 2, 1, isCentered: true));
        Assert.Equal(0, PageZoom.Offset(0, 0, 800, 1000, 1, 2, isCentered: false));
    }
}
