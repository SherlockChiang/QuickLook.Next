using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class PdfRenderBudgetTests
{
    [Theory]
    [InlineData(794, 1123, 794, 1123)]
    [InlineData(0.2, 5, 1, 5)]
    [InlineData(100_000, 100, 8192, 8)]
    [InlineData(double.NaN, 100, 1, 1)]
    [InlineData(double.PositiveInfinity, 100, 1, 1)]
    [InlineData(-5, 100, 1, 1)]
    public void Pages_keep_their_shape_within_the_budget(double width, double height, int expectedWidth, int expectedHeight)
        => Assert.Equal((expectedWidth, expectedHeight), PdfRenderBudget.Fit(width, height));

    [Fact]
    public void Fitting_a_fitted_size_changes_nothing()
    {
        (int width, int height) = PdfRenderBudget.Fit(5000, 7070);
        Assert.InRange((long)width * height, 1, PdfRenderBudget.MaxPixels + width);
        (int again, _) = PdfRenderBudget.Fit(5000 * (width / 5000d), 7070 * (width / 5000d));
        Assert.Equal(width, again);
    }

    [Theory]
    [InlineData(612, 792, 132, 188, 132, 171)]
    [InlineData(595, 842, 132, 188, 132, 187)]
    [InlineData(960, 540, 132, 188, 132, 74)]
    [InlineData(100, 10_000, 132, 188, 2, 188)]
    [InlineData(100_000, 1, 132, 188, 132, 1)]
    [InlineData(10, 10, 132, 188, 132, 132)]
    [InlineData(double.NaN, 10, 132, 188, 1, 1)]
    public void A_thumbnail_fills_its_frame_as_far_as_the_page_allows(
        double width, double height, int maxWidth, int maxHeight, int expectedWidth, int expectedHeight)
        => Assert.Equal((expectedWidth, expectedHeight), PdfRenderBudget.FitThumbnail(width, height, maxWidth, maxHeight));

    [Fact]
    public void A_thumbnail_has_a_limit()
    {
        Assert.True(PdfRenderBudget.IsThumbnail(1, PdfRenderBudget.MaxThumbnailEdge));
        Assert.False(PdfRenderBudget.IsThumbnail(0, 10));
        Assert.False(PdfRenderBudget.IsThumbnail(10, PdfRenderBudget.MaxThumbnailEdge + 1));
    }
}
