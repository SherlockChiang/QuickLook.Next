using Xunit;

namespace QuickLook.Next.App;

public sealed class PageStackTests
{
    [Fact]
    public void Pages_lie_below_each_other_with_a_gap_that_belongs_to_the_page_above()
    {
        var stack = new PageStack(10);
        stack.Reset(3, static index => 100 * (index + 1));

        Assert.Equal([0, 110, 320], Enumerable.Range(0, 3).Select(stack.Top));
        Assert.Equal(620, stack.TotalHeight);
        Assert.Equal(0, stack.PageAt(-50));
        Assert.Equal(0, stack.PageAt(109));
        Assert.Equal(1, stack.PageAt(110));
        Assert.Equal(2, stack.PageAt(10_000));

        stack.Reset(3, static index => index == 0 ? 150 : 100);
        Assert.Equal([0, 160, 270], Enumerable.Range(0, 3).Select(stack.Top));
        stack.Reset(1, static _ => 40);
        Assert.Equal(40, stack.TotalHeight);
    }

    [Fact]
    public void Current_page_is_the_first_at_the_top_the_last_at_the_end_and_the_middle_one_between()
    {
        var stack = new PageStack(0);
        stack.Reset(10, static _ => 100);

        // Three pages are in view, so the end is reached before the last page is at the top.
        Assert.Equal(0, stack.CurrentPage(0, 300));
        Assert.Equal(3, stack.CurrentPage(200, 300));
        Assert.Equal(9, stack.CurrentPage(700, 300));
        Assert.Equal(700, stack.OffsetOf(9, 300));
        Assert.Equal(400, stack.OffsetOf(4, 300));
        // Everything fits.
        Assert.Equal(0, stack.OffsetOf(9, 2_000));
    }

    [Fact]
    public void Empty_stack_has_no_height_and_no_page_to_look_up()
    {
        var stack = new PageStack(10);

        Assert.Equal(0, stack.TotalHeight);
        Assert.Equal(0, stack.PageAt(100));
        Assert.Equal(0, stack.CurrentPage(100, 100));
    }
}
