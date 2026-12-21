using Xunit;

namespace QuickLook.Next.App;

public sealed class FilmstripDragTests
{
    [Fact]
    public void SmallDragWithinThresholdUpdatesOffsetWithoutSuppressingClick()
    {
        var drag = new FilmstripDrag();

        Assert.True(drag.Begin(1, 100, 50));
        Assert.Equal(46, drag.Move(1, 104));
        Assert.True(drag.End(1));
        Assert.False(drag.ConsumeClick());
    }

    [Fact]
    public void DragBeyondThresholdSuppressesExactlyOneClick()
    {
        var drag = new FilmstripDrag();

        Assert.True(drag.Begin(1, 100, 50));
        Assert.Equal(44, drag.Move(1, 106));
        Assert.True(drag.End(1));

        Assert.True(drag.ConsumeClick());
        Assert.False(drag.ConsumeClick());
    }

    [Fact]
    public void SecondaryPointerCannotHijackMoveOrEndActiveDrag()
    {
        var drag = new FilmstripDrag();

        Assert.True(drag.Begin(1, 100, 50));
        Assert.False(drag.Begin(2, 200, 10));
        Assert.Null(drag.Move(2, 220));
        Assert.False(drag.End(2));

        Assert.Equal(40, drag.Move(1, 110));
        Assert.True(drag.End(1));
        Assert.True(drag.ConsumeClick());
    }

    [Fact]
    public void NewBeginAfterEndResetsUnconsumedClickSuppression()
    {
        var drag = new FilmstripDrag();

        Assert.True(drag.Begin(1, 100, 50));
        Assert.Equal(40, drag.Move(1, 110));
        Assert.True(drag.End(1));

        Assert.True(drag.Begin(2, 20, 0));
        Assert.False(drag.ConsumeClick());
        Assert.True(drag.End(2));
    }
}
