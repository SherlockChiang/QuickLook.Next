using Xunit;

namespace QuickLook.Next.App;

public sealed class PageTurnTargetTests
{
    private static double OffsetOf(int page) => page * 100;

    [Fact]
    public void Turning_again_during_the_scroll_counts_from_the_page_turned_to()
    {
        var turn = new PageTurnTarget();
        int current = 0;
        for (int press = 0; press < 9; press++)
        {
            turn.TurnTo(current + 1);
            // The pages have only moved a little when the next press comes.
            turn.OnViewChanged(isIntermediate: true);
            current = turn.Follow(offset: press * 5, OffsetOf) ?? 0;
        }

        Assert.Equal(9, current);
        Assert.True(turn.IsTurning);
    }

    [Fact]
    public void Page_turned_to_stays_the_current_one_until_the_reader_scrolls_away()
    {
        var turn = new PageTurnTarget();
        turn.TurnTo(4);

        Assert.Equal(4, turn.Follow(399.5, OffsetOf));
        Assert.False(turn.IsTurning);
        turn.OnViewChanged(isIntermediate: false);
        Assert.Equal(4, turn.Follow(400, OffsetOf));

        turn.OnViewChanged(isIntermediate: true);
        Assert.Null(turn.Follow(420, OffsetOf));
        Assert.Null(turn.Page);
    }

    [Fact]
    public void Last_page_is_reached_where_the_document_cannot_scroll_further()
    {
        var turn = new PageTurnTarget();
        turn.TurnTo(9);

        Assert.Equal(9, turn.Follow(700, static page => Math.Min(OffsetOf(page), 700)));
        Assert.False(turn.IsTurning);
        Assert.Equal(9, turn.Follow(700, static page => Math.Min(OffsetOf(page), 700)));
    }

    [Fact]
    public void Scroll_that_ends_elsewhere_gives_the_page_up()
    {
        var turn = new PageTurnTarget();
        turn.TurnTo(4);
        turn.OnViewChanged(isIntermediate: true);
        Assert.Equal(4, turn.Follow(150, OffsetOf));

        turn.OnViewChanged(isIntermediate: false);

        Assert.False(turn.IsTurning);
        Assert.Null(turn.Follow(150, OffsetOf));
    }

    [Fact]
    public void Clear_forgets_the_page()
    {
        var turn = new PageTurnTarget();
        turn.TurnTo(4);

        turn.Clear();

        Assert.Null(turn.Page);
        Assert.False(turn.IsTurning);
        Assert.Null(turn.Follow(400, OffsetOf));
    }
}
