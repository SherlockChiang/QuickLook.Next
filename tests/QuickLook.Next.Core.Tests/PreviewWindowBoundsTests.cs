using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewWindowBoundsTests
{
    [Fact]
    public void Prepared_content_uses_the_limits_of_its_renderer()
    {
        var controller = new PreviewPresentationController(
            new PreviewCoordinator(), new PdfTextController((_, _, _, _) => throw new NotSupportedException()));
        using var input = new PreparedPreviewInput("file", new FileProbe("file", "", []), null, 0, "test");
        var ready = new PreviewReady("id", "image", "title", 10, 20);
        var text = ready with { TextContent = "metadata" };
        var media = text with { MediaPath = "movie.mkv" };
        var document = new PreviewWindowBounds(1440, 1000);

        PreviewWindowBounds Bounds(PreviewReady item, PreviewRoute route)
            => PreviewWindowBounds.For(controller.Prepare(input, item, route));

        Assert.Equal(new PreviewWindowBounds(1320, 900, 760), Bounds(ready, PreviewRoute.RasterHost));
        Assert.Equal(new PreviewWindowBounds(1040, 900), Bounds(text with { Kind = "pdf" }, PreviewRoute.RasterHost));
        Assert.Equal(new PreviewWindowBounds(1320, 900), Bounds(media, PreviewRoute.Media));
        Assert.Equal(document, Bounds(media, PreviewRoute.CloudMetadata));
        Assert.Equal(document, Bounds(text, PreviewRoute.ParserHost));
        Assert.Equal(document, Bounds(ready with { OfficeLayout = new OfficeLayout("slides") }, PreviewRoute.ParserHost));
        Assert.Equal(document, Bounds(ready with { Table = new PreviewTable("csv") }, PreviewRoute.ParserHost));
        Assert.Equal(document, Bounds(ready with { Listing = new PreviewListing("root", "file", "archive") }, PreviewRoute.ParserHost));
        Assert.Throws<ArgumentOutOfRangeException>(() => Bounds(ready, PreviewRoute.NativeThenRaster));
    }

    [Theory]
    [InlineData(1600, 400, 1060, 362)]
    [InlineData(400, 1200, 460, 762)]
    [InlineData(800, 600, 1060, 762)]
    [InlineData(20, 10, 280, 172)]
    [InlineData(0, 0, 260, 162)]
    public void Raster_fit_preserves_aspect_without_upscaling_and_adds_chrome_once(
        double width, double height, double expectedWidth, double expectedHeight)
    {
        var result = PreviewWindowBounds.FitRaster("image", width, height, (1060, 762));
        Assert.Equal(new PreviewRenderResult("image", expectedWidth, expectedHeight), result);
    }

    [Theory]
    [InlineData(6000, 4000, 6000, 4000, 1612, 725.333)] // each gets 800 of the width
    [InlineData(6000, 4000, 2000, 3000, 1612, 892)]     // the higher one decides the height
    [InlineData(100, 80, 200, 50, 412, 272)]
    [InlineData(0, 0, 0, 0, 12, 192)]
    public void Two_images_get_equal_halves_as_large_as_both_need(
        double leftWidth, double leftHeight, double rightWidth, double rightHeight, double width, double height)
    {
        var size = PreviewWindowBounds.FitPair((leftWidth, leftHeight), (rightWidth, rightHeight), (1612, 892));
        Assert.Equal(width, size.Width, precision: 3);
        Assert.Equal(height, size.Height, precision: 3);
    }

    [Theory]
    [InlineData(true, false, 274)]
    [InlineData(true, true, 14)]
    [InlineData(false, false, 14)]
    [InlineData(false, true, 14)]
    public void Only_a_docked_rail_reserves_its_width_and_a_gap_beyond_the_outer_margin(
        bool show, bool compact, double expected)
        => Assert.Equal(expected, PreviewWindowBounds.RasterRightMargin(show, compact));

    [Fact]
    public void Small_images_reserve_toolbar_space_without_widening_media_or_documents()
    {
        var result = PreviewWindowBounds.FitRaster("image", 12, 10, (1000, 750));
        Assert.Equal(760, PreviewWindowBounds.Raster.ContentWidth(result.Width));
        Assert.Equal(1000, PreviewWindowBounds.Raster.ContentWidth(1000));
        Assert.Equal(result.Width, PreviewWindowBounds.For(PreviewRenderer.Media).ContentWidth(result.Width));
        Assert.Equal(result.Width, PreviewWindowBounds.Text.ContentWidth(result.Width));
    }

    [Fact]
    public void Decode_target_rounds_up_only_after_reserving_the_same_space_as_the_image()
    {
        var available = (Width: 1060.25, Height: 762.75);
        Assert.Equal((801u, 601u), PreviewWindowBounds.DecodeTarget(available));
        var result = PreviewWindowBounds.FitRaster("", 1600, 800, available);
        Assert.Equal(1060.25, result.Width);
        Assert.Equal(562.125, result.Height);
        Assert.Equal((1u, 1u), PreviewWindowBounds.DecodeTarget((200, 120)));
        Assert.Equal(new PreviewRenderResult("", 261, 163), PreviewWindowBounds.FitRaster("", 2, 2, (200, 120)));
    }
}
