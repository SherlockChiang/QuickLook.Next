using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ImageTextSelectorTests
{
    // Two lines of three words, 40 x 20 pixels each, 10 apart: at y 50 and y 100.
    private static ImageTextSelector Create(double angle = 0)
    {
        ImageTextLine Line(double y, params string[] words) => new(angle, words.Select((word, i) =>
        {
            (double sin, double cos) = Math.SinCos(angle * Math.PI / 180);
            double x = 100 + i * 50;
            return new ImageTextWord(word, x * cos - y * sin, x * sin + y * cos, 40, 20, Space: i > 0);
        }).ToList());
        return new ImageTextSelector(new ImageText(400, 400, [Line(50, "one", "two", "three"), Line(100, "four", "five", "six")]));
    }

    [Fact]
    public void Everything_is_the_text_until_something_is_selected()
    {
        ImageTextSelector selector = Create();
        Assert.Equal("one two three\r\nfour five six", selector.Text);
        Assert.False(selector.HasSelection);
        Assert.Empty(selector.Boxes(selected: true));
        Assert.Equal(2, selector.Boxes(selected: false).Count());
        selector.SelectAll();
        Assert.Equal(2, selector.Boxes(selected: true).Count());
    }

    [Fact]
    public void Drag_selects_in_reading_order_in_both_directions()
    {
        ImageTextSelector selector = Create();
        selector.Press(150, 50, extend: false);
        Assert.Equal("two", selector.Text);
        selector.Drag(105, 100);
        Assert.Equal("two three\r\nfour", selector.Text);
        selector.Drag(100, 50);
        Assert.Equal("one two", selector.Text);
        selector.Press(200, 100, extend: true);
        Assert.Equal("two three\r\nfour five six", selector.Text);
    }

    [Fact]
    public void Press_beside_the_text_clears_and_a_drag_from_there_takes_the_nearest_words()
    {
        ImageTextSelector selector = Create();
        selector.SelectAll();
        selector.Press(350, 200, extend: false);
        Assert.False(selector.HasSelection);
        selector.Drag(150, 102);
        Assert.Equal("five six", selector.Text);
        // Beyond the end of a line the drag still means that line.
        selector.Press(100, 50, extend: false);
        selector.Drag(290, 52);
        Assert.Equal("one two three", selector.Text);
    }

    [Fact]
    public void Text_below_the_buttons_is_noticed()
    {
        ImageTextSelector selector = Create();
        Assert.True(selector.Touches(0, 0, 400, 41));
        Assert.True(selector.Touches(215, 90, 400, 95));
        Assert.False(selector.Touches(0, 0, 400, 39));
        Assert.False(selector.Touches(225, 0, 400, 400));
        Assert.False(selector.Touches(0, 61, 400, 89));
    }

    [Fact]
    public void Double_click_takes_the_line()
    {
        ImageTextSelector selector = Create();
        selector.SelectLine(150, 100);
        Assert.Equal("four five six", selector.Text);
        selector.SelectLine(150, 300);
        Assert.Equal("four five six", selector.Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public void Boxes_surround_the_words_as_they_are_tilted(double angle)
    {
        ImageTextSelector selector = Create(angle);
        (double sin, double cos) = Math.SinCos(angle * Math.PI / 180);
        (double X, double Y) At(double x, double y) => (x * cos - y * sin, x * sin + y * cos);
        (double x, double y) = At(150, 50);
        Assert.True(selector.IsOver(x, y));
        (x, y) = At(150, 75);
        Assert.False(selector.IsOver(x, y));
        (double X, double Y)[] box = selector.Boxes(selected: false).First();
        // Two pixels of room around 80..220 and 40..60.
        Assert.Equal([At(78, 38), At(222, 38), At(222, 62), At(78, 62)], box, (a, b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) < 0.01);
    }
}
