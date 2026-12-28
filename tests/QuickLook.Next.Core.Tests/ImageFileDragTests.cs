using Xunit;

namespace QuickLook.Next.App;

public sealed class ImageFileDragTests
{
    [Theory]
    [InlineData(108, 100)]
    [InlineData(92, 100)]
    [InlineData(100, 108)]
    [InlineData(100, 92)]
    public void A_press_that_moves_in_any_direction_starts_one_drag(double x, double y)
    {
        var drag = new ImageFileDrag();
        drag.Begin(1, 100, 100);

        Assert.False(drag.TryStart(1, 107, 93));
        Assert.True(drag.TryStart(1, x, y));
        Assert.False(drag.TryStart(1, x + 50, y + 50));
    }

    [Fact]
    public void Only_the_pointer_that_pressed_can_drag()
    {
        var drag = new ImageFileDrag();
        drag.Begin(1, 100, 100);

        Assert.False(drag.TryStart(2, 200, 200));
        Assert.True(drag.TryStart(1, 200, 200));
    }

    [Fact]
    public void A_press_that_ended_is_forgotten()
    {
        var drag = new ImageFileDrag();
        Assert.False(drag.TryStart(1, 200, 200));

        drag.Begin(1, 100, 100);
        drag.End();

        Assert.False(drag.TryStart(1, 200, 200));
    }
}
