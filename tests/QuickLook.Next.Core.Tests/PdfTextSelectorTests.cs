using System.Text;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PdfTextSelectorTests
{
    // Two columns of three lines under a heading that is as wide as both.
    // Characters are 100 wide and 200 high, lines 250 apart.
    private static readonly PdfPageLines Columns = Page(0,
        ("A wide heading of page", 0, 0),
        ("left one", 0, 1_000), ("left two", 0, 1_250), ("left", 0, 1_500),
        ("right one", 1_400, 1_000), ("right two", 1_400, 1_250), ("right", 1_400, 1_500));

    [Theory]
    [InlineData(449, 1_100, "left")] // Nearer to the end of "left" than to the end of the space.
    [InlineData(451, 1_100, "left ")]
    [InlineData(-900, 1_100, "")] // Beside a line it is the start and the end of that line.
    [InlineData(1_050, 1_100, "left one")]
    [InlineData(-900, 1_340, "left one\n")]
    [InlineData(700, 1_600, "left one\nleft two\nleft")]
    public void A_point_means_the_nearest_place_of_its_column(double x, double y, string before)
        => Assert.EndsWith("page\n" + before, Columns.Text[..Columns.OffsetAt(x, y)]);

    [Fact]
    public void Above_and_below_a_column_are_its_ends()
    {
        Assert.Equal(Columns.Text.IndexOf("right one", StringComparison.Ordinal), Columns.OffsetAt(1_800, 900));
        Assert.Equal(Columns.Text.IndexOf("\nright one", StringComparison.Ordinal), Columns.OffsetAt(200, 9_000));
        Assert.Equal(Columns.Text.Length, Columns.OffsetAt(1_800, 9_000));
        Assert.Equal(0, Columns.OffsetAt(1_800, -500));
    }

    [Fact]
    public void Only_text_is_under_the_pointer()
    {
        Assert.True(Columns.IsOver(100, 1_100));
        Assert.True(Columns.IsOver(100, 1_225)); // Between two lines of the column.
        Assert.False(Columns.IsOver(1_100, 1_100)); // Between the columns.
        Assert.False(Columns.IsOver(100, 600)); // Between the heading and the column.
        Assert.Equal(-1, Columns.CharacterAt(1_100, 1_100));
        Assert.Equal('e', Columns.Text[Columns.CharacterAt(140, 1_100)]);
    }

    [Fact]
    public void Dragging_down_a_column_does_not_select_its_neighbor()
    {
        PdfTextSelector selector = Selector(Columns);
        selector.Press(0, 0, 1_100, extend: false);
        Assert.False(selector.HasSelection);
        selector.Drag(0, 2_300, 1_350);
        Assert.Equal("left one\nleft two\nleft\nright one\nright two", Selected(selector, Columns));
        selector.Drag(0, 900, 1_350);
        Assert.Equal("left one\nleft two", Selected(selector, Columns));
        selector.Press(0, 300, 1_600, extend: true);
        Assert.Equal("left one\nleft two\nlef", Selected(selector, Columns));
        selector.Press(0, 300, 1_600, extend: false);
        Assert.False(selector.HasSelection);
    }

    [Fact]
    public void Words_and_lines_are_selected_only_when_pressed_on()
    {
        PdfTextSelector selector = Selector(Columns);
        selector.SelectWord(0, 1_100, 1_100);
        Assert.False(selector.HasSelection);
        selector.SelectWord(0, 1_450, 1_350);
        Assert.Equal("right", Selected(selector, Columns));
        selector.SelectLine(0, 1_450, 1_350);
        Assert.Equal("right two", Selected(selector, Columns));
    }

    [Fact]
    public void Selections_cross_pages_that_are_not_known()
    {
        PdfPageLines last = Page(9, ("the last page", 0, 0));
        var selector = new PdfTextSelector(10, page => page switch { 0 => Columns, 9 => last, _ => null }, Word);
        selector.Press(0, 1_400, 1_600, extend: false);
        selector.Drag(9, 300, 100);

        Assert.Equal("right", OnPage(selector, 0, Columns));
        Assert.Equal((0, 77), OnPage(selector, 5, 77));
        Assert.Equal("the", OnPage(selector, 9, last));

        // Upwards it is the same, and a page that is not known is taken as a whole.
        selector.Press(9, 300, 100, extend: false);
        selector.Drag(4, 0, 0);
        Assert.Equal((0, 0), OnPage(selector, 3, 77));
        Assert.Equal((0, 77), OnPage(selector, 4, 77));
        Assert.Equal("the", OnPage(selector, 9, last));

        selector.SelectAll();
        Assert.Equal(last.Text, OnPage(selector, 9, last));
        Assert.Equal((0, 77), OnPage(selector, 3, 77));
        selector.Clear();
        Assert.False(selector.HasSelection);
        Assert.Equal((0, 0), OnPage(selector, 3, 77));
    }

    [Fact]
    public void Characters_of_two_units_stay_together()
    {
        // The second unit has no width of its own.
        var page = new PdfPageLines(new PdfPageText(
            0, 100, 100, "a😀b", [new PdfTextLine(0, 0, 0, 200, [100, 200, 0, 100], null)], false, false));
        Assert.Equal(1, page.OffsetAt(190, 100));
        Assert.Equal(3, page.OffsetAt(210, 100));
        Assert.Equal(1, page.CharacterAt(250, 100));
        Assert.Equal(3, page.CharacterAt(350, 100));
    }

    [Fact]
    public void Turned_lines_have_turned_boxes()
    {
        // Reads from the bottom to the top.
        var page = new PdfPageLines(new PdfPageText(
            0, 100, 100, "up", [new PdfTextLine(0, 1_000, 5_000, 200, [100, 100], [0, -PdfDocumentJson.DirectionUnits])], false, false));
        Assert.Equal(1, page.OffsetAt(1_100, 4_900));
        Assert.True(page.IsOver(1_100, 4_850));
        Assert.False(page.IsOver(1_300, 4_850));
        Assert.Equal([(1_000, 4_900), (1_000, 4_800), (1_200, 4_800), (1_200, 4_900)], Assert.Single(page.Boxes(1, 2)));
    }

    [Fact]
    public void Boxes_cover_the_selected_part_of_each_line()
    {
        int start = Columns.Text.IndexOf("one", StringComparison.Ordinal);
        (double X, double Y)[][] boxes = Columns.Boxes(start, start + "one\nleft".Length).ToArray();
        Assert.Equal(2, boxes.Length);
        Assert.Equal([(500, 1_000), (800, 1_000), (800, 1_200), (500, 1_200)], boxes[0]);
        Assert.Equal([(0, 1_250), (400, 1_250), (400, 1_450), (0, 1_450)], boxes[1]);
        Assert.Empty(Columns.Boxes(3, 3));
        Assert.Empty(new PdfPageLines(new PdfPageText(0, 1, 1, "", [], false, true)).Boxes(0, 1));
        Assert.Equal(0, new PdfPageLines(new PdfPageText(0, 1, 1, "", [], false, true)).OffsetAt(5, 5));
    }

    [Fact]
    public void Copied_lines_end_like_those_of_Windows()
    {
        var copied = new StringBuilder();
        PdfTextSelector.Append(copied, "one  \ntwo");
        PdfTextSelector.Append(copied, "");
        PdfTextSelector.Append(copied, "  next page ");
        Assert.Equal("one\r\ntwo\r\n  next page", copied.ToString());
    }

    private static string Selected(PdfTextSelector selector, PdfPageLines page) => OnPage(selector, 0, page);

    private static (int Start, int End) OnPage(PdfTextSelector selector, int index, int length)
        => PdfTextSelector.OnPage(selector.Range, index, length);

    private static string OnPage(PdfTextSelector selector, int index, PdfPageLines page)
    {
        (int start, int end) = OnPage(selector, index, page.Text.Length);
        return page.Text[start..end];
    }

    private static PdfTextSelector Selector(PdfPageLines page) => new(1, _ => page, Word);

    private static (int Start, int End) Word(string text, int character)
    {
        int start = text.LastIndexOfAny([' ', '\n'], character) + 1;
        int end = text.IndexOfAny([' ', '\n'], character);
        return (start, end < 0 ? text.Length : end);
    }

    private static PdfPageLines Page(int index, params (string Text, int X, int Y)[] lines)
    {
        var text = new StringBuilder();
        var places = new List<PdfTextLine>();
        foreach ((string line, int x, int y) in lines)
        {
            if (text.Length > 0)
                text.Append('\n');
            places.Add(new PdfTextLine(text.Length, x, y, 200, Enumerable.Repeat(100, line.Length).ToArray(), null));
            text.Append(line);
        }
        return new PdfPageLines(new PdfPageText(index, 600, 800, text.ToString(), [.. places], false, false));
    }
}
