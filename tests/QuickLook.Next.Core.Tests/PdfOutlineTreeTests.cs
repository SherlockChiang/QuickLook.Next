using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PdfOutlineTreeTests
{
    [Fact]
    public void Titles_open_and_close_with_everything_below_them()
    {
        PdfOutlineTree tree = Tree((0, 0, false), (1, 1, true), (2, 2, false), (1, 3, false), (0, 4, false), (0, 5, false));
        Assert.Equal([0, 4, 5], tree.Rows);
        Assert.True(tree.HasChildren(0));
        Assert.False(tree.HasChildren(4));

        Assert.Equal((1, 3), tree.Toggle(0));
        Assert.Equal([0, 1, 2, 3, 4, 5], tree.Rows);
        Assert.Equal((2, -1), tree.Toggle(1));
        Assert.Equal([0, 1, 3, 4, 5], tree.Rows);
        Assert.Equal((1, -2), tree.Toggle(0));
        Assert.Equal([0, 4, 5], tree.Rows);
        // What was closed inside stays closed.
        Assert.Equal((1, 2), tree.Toggle(0));
        Assert.Equal([0, 1, 3, 4, 5], tree.Rows);
        Assert.Equal((0, 0), tree.Toggle(4));
        Assert.Equal((0, 0), tree.Toggle(2));
    }

    [Fact]
    public void The_name_of_the_document_does_not_hide_its_chapters()
    {
        Assert.Equal([0, 1, 3], Tree((0, 0, false), (1, 1, false), (2, 2, false), (1, 3, false)).Rows);
        Assert.Equal([0], Tree((0, 0, false)).Rows);
        Assert.Empty(Tree().Rows);
    }

    [Theory]
    [InlineData(0, 0, -1)]
    [InlineData(1, 50, -1)]
    [InlineData(1, 100, 0)]
    [InlineData(2, 0, 0)] // The title below it is not seen.
    [InlineData(5, 0, 1)]
    [InlineData(5, 300, 2)]
    [InlineData(90, 0, 2)]
    public void The_current_title_is_the_last_one_above_the_view(int page, double top, int row)
    {
        var tree = new PdfOutlineTree(
        [
            new("one", 0, 1, 100, false),
            new("hidden", 1, 2, null, false),
            new("two", 0, 4, null, false),
            new("three", 0, 5, 300, false),
            new("elsewhere", 0, null, null, false),
        ]);
        Assert.Equal(row, tree.RowAt(page, top));
    }

    [Fact]
    public void A_title_that_is_not_seen_counts_for_the_one_above_it()
    {
        PdfOutlineTree tree = Tree((0, 0, false), (1, 1, true), (2, 2, false), (0, 3, false));

        Assert.Equal([0, 0, 0, 1], Enumerable.Range(0, 4).Select(tree.RowOf));
    }

    private static PdfOutlineTree Tree(params (int Level, int Page, bool IsOpen)[] items)
        => new([.. items.Select(item => new PdfOutlineItem($"Page {item.Page}", item.Level, item.Page, null, item.IsOpen))]);
}
