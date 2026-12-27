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
    public void Scrolling_elsewhere_during_the_turn_gives_the_page_up_at_once()
    {
        var turn = new PageTurnTarget();
        turn.TurnTo(4);
        turn.AimAt(400);
        turn.OnViewChanging(destination: 400.4, scrollableHeight: 900);
        Assert.Equal(4, turn.Page);
        Assert.True(turn.IsTurning);

        turn.OnViewChanging(destination: 150, scrollableHeight: 900);

        Assert.Null(turn.Page);
        Assert.False(turn.IsTurning);
    }

    [Fact]
    public void Quick_turns_and_moving_pages_do_not_look_like_the_reader_scrolling()
    {
        var turn = new PageTurnTarget();
        for (int page = 1; page <= 40; page++)
        {
            turn.TurnTo(page);
            turn.AimAt(OffsetOf(page));
            // The scroll that is being replaced reports once more.
            turn.OnViewChanging(OffsetOf(Math.Max(1, page - 1)), scrollableHeight: 9_000);
            turn.OnViewChanging(OffsetOf(page), scrollableHeight: 9_000);
        }
        // A page above it grew.
        turn.AimAt(4_060);
        turn.OnViewChanging(OffsetOf(40), scrollableHeight: 9_000);
        turn.OnViewChanging(4_060, scrollableHeight: 9_000);

        Assert.Equal(40, turn.Page);
        Assert.True(turn.IsTurning);
    }

    [Fact]
    public void Completed_turns_do_not_claim_a_scroll_to_an_old_page()
    {
        var turn = new PageTurnTarget();
        for (int page = 1; page <= 8; page++)
        {
            turn.TurnTo(page);
            turn.AimAt(OffsetOf(page));
            turn.OnViewChanged(isIntermediate: false);
            Assert.Equal(page, turn.Follow(OffsetOf(page), OffsetOf));
        }

        turn.TurnTo(9);
        turn.AimAt(900);
        turn.OnViewChanging(900, scrollableHeight: 1200);
        turn.OnViewChanging(200, scrollableHeight: 1200);

        Assert.Null(turn.Page);
        Assert.False(turn.IsTurning);
        Assert.Null(turn.Follow(200, OffsetOf));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Finishing_a_redirect_keeps_only_its_last_offset(bool finalEvent)
    {
        var turn = new PageTurnTarget();
        turn.TurnTo(2);
        turn.AimAt(200);
        turn.TurnTo(3);
        turn.AimAt(300);
        if (finalEvent)
            turn.OnViewChanged(isIntermediate: false);
        else
            Assert.Equal(3, turn.Follow(300, OffsetOf));

        turn.OnViewChanging(300.5, scrollableHeight: 900);
        Assert.Equal(3, turn.Page);
        turn.OnViewChanging(200, scrollableHeight: 900);
        Assert.Null(turn.Page);
    }

    [Fact]
    public void A_settled_offset_expires_on_layout_change_and_on_the_next_turn()
    {
        var turn = new PageTurnTarget();
        turn.TurnTo(2);
        turn.AimAt(200);
        turn.OnViewChanged(isIntermediate: false);
        turn.AimAt(260);
        turn.OnViewChanging(200, scrollableHeight: 900);
        Assert.Null(turn.Page);

        turn.TurnTo(3);
        turn.AimAt(300);
        turn.Follow(300, OffsetOf);
        turn.TurnTo(4);
        turn.AimAt(400);
        turn.OnViewChanging(300, scrollableHeight: 900);
        Assert.Null(turn.Page);
    }

    [Fact]
    public void Turn_to_the_end_stops_where_the_document_cannot_scroll_further()
    {
        var turn = new PageTurnTarget();
        turn.TurnTo(9);
        turn.AimAt(900);

        turn.OnViewChanging(destination: 700, scrollableHeight: 700);

        Assert.Equal(9, turn.Page);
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
