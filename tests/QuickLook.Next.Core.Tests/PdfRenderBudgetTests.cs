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
}
