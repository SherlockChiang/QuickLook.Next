using Xunit;

namespace QuickLook.Next.App;

public sealed class DoubleClickFilterTests
{
    private const long Limit = 500;

    [Fact]
    public void Only_the_second_half_of_a_double_click_is_left_out()
    {
        var clicks = new DoubleClickFilter();

        Assert.False(clicks.IsSecond(1000, 100, 100, Limit));
        Assert.True(clicks.IsSecond(1200, 103, 98, Limit));
        // A third click begins again, as it does for Windows.
        Assert.False(clicks.IsSecond(1400, 100, 100, Limit));
        Assert.True(clicks.IsSecond(1900, 100, 100, Limit));
    }

    [Theory]
    [InlineData(1501, 100, 100)]
    [InlineData(1100, 105, 100)]
    [InlineData(1100, 100, 60)]
    public void A_later_click_or_one_on_another_row_counts(long time, double x, double y)
    {
        var clicks = new DoubleClickFilter();
        clicks.IsSecond(1000, 100, 100, Limit);

        Assert.False(clicks.IsSecond(time, x, y, Limit));
        // The new click is the first one of a pair again.
        Assert.True(clicks.IsSecond(time + 100, x, y, Limit));
    }
}
