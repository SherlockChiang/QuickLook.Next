using QuickLook.Next.App;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class DetailRowTapTests
{
    private readonly DetailRowTap _tap = new();
    private readonly object _row = new();
    private readonly object _other = new();

    [Fact]
    public void Click_on_a_row_copies_it_every_time()
    {
        Assert.True(_tap.Copies(_row, hasSelection: false));
        Assert.True(_tap.Copies(_row, hasSelection: false));
        Assert.True(_tap.Copies(_other, hasSelection: false));
    }

    [Fact]
    public void Click_that_ends_a_selection_keeps_what_was_copied_of_it()
    {
        _tap.OnSelectionChanged(_row, hasSelection: true);
        // The press clears the selection before the click is complete.
        _tap.OnSelectionChanged(_row, hasSelection: false);

        Assert.False(_tap.Copies(_row, hasSelection: false));
        Assert.True(_tap.Copies(_row, hasSelection: false));
    }

    [Fact]
    public void Click_that_leaves_a_selection_does_not_copy()
    {
        _tap.OnSelectionChanged(_row, hasSelection: true);

        Assert.False(_tap.Copies(_row, hasSelection: true));
        Assert.False(_tap.Copies(_row, hasSelection: true));
    }

    [Fact]
    public void Selection_in_one_row_does_not_stop_a_click_on_another()
    {
        _tap.OnSelectionChanged(_row, hasSelection: true);

        Assert.True(_tap.Copies(_other, hasSelection: false));
        Assert.False(_tap.Copies(_row, hasSelection: false));
    }

    [Fact]
    public void Selection_that_ended_while_the_pointer_was_away_is_forgotten()
    {
        _tap.OnSelectionChanged(_row, hasSelection: true);
        _tap.OnPointerCrossed(_row, hasSelection: true);
        Assert.False(_tap.Copies(_row, hasSelection: true));

        _tap.OnPointerCrossed(_row, hasSelection: false);
        Assert.True(_tap.Copies(_row, hasSelection: false));
    }

    [Fact]
    public void Rows_of_the_next_file_start_without_a_selection()
    {
        _tap.OnSelectionChanged(_row, hasSelection: true);
        _tap.Reset();

        Assert.True(_tap.Copies(_row, hasSelection: false));
    }
}
