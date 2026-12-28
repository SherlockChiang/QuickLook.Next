using System.Text.Json;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class ImageTextTests
{
    // Words of 20 pixels height side by side. A blank is a gap of half that height, two are one of 40 pixels.
    private static ImageTextLine Line(double y, params string[] words)
    {
        double x = 100;
        var line = new List<ImageTextWord>();
        foreach (string word in words)
        {
            string text = word.TrimStart(' ');
            x += (word.Length - text.Length) switch { 0 => 1, 1 => 10, _ => 40 };
            double width = text.Sum(c => c < 0x2000 ? 10 : 20);
            line.Add(new ImageTextWord(text, x + width / 2, y, width, 20));
            x += width;
        }
        return new ImageTextLine(0, line);
    }

    private static string Merge(ImageTextLine[] ideographic, params ImageTextLine[] alphabetic)
        => ImageTextMerger.Join(ImageTextMerger.Merge(ideographic, alphabetic));

    /// <summary>What the other recognizer read at the same place as some words of a line.</summary>
    private static ImageTextWord Over(ImageTextLine line, int first, int last, string text)
    {
        double left = line.Words[first].X - line.Words[first].Width / 2;
        double right = line.Words[last].X + line.Words[last].Width / 2;
        return new ImageTextWord(text, (left + right) / 2, line.Words[first].Y, right - left, 18);
    }

    [Fact]
    public void Characters_come_from_one_recognizer_and_numbers_from_the_other()
    {
        ImageTextLine line = Line(50, "订", "单", "号", " A20261228", "一", "004", "乙", "，", " 合", "计", " $", "1", "，", "280", "．", "50", " 元");
        Assert.Equal(
            "订单号 A20261228-0042, 合计 $1,280.50 元",
            Merge([line], new ImageTextLine(0, [
                Over(line, 0, 1, "iTÄ"), Over(line, 3, 7, "A20261228-0042,"), Over(line, 10, 15, "$1,280.50")])));
    }

    [Fact]
    public void Single_character_among_words_was_a_word()
    {
        ImageTextLine line = Line(50, "Press", " Space", " 地", " close");
        Assert.Equal("Press Space to close", Merge([line], new ImageTextLine(0, [
            Over(line, 0, 0, "Press"), Over(line, 1, 1, "Space"), Over(line, 2, 2, "to"), Over(line, 3, 3, "close")])));

        // Beside other characters it was one.
        line = Line(50, "Press", " 按", "钮");
        Assert.Equal("Press 按钮", Merge([line], new ImageTextLine(0, [Over(line, 0, 0, "Press"), Over(line, 1, 1, "it")])));
    }

    [Fact]
    public void What_only_one_recognizer_saw_is_kept()
    {
        ImageTextLine line = Line(50, "the", "  dog");
        var lazy = new ImageTextWord("lazy", 150, 50, 24, 20);
        ImageTextLine other = Line(150, "Second", " line");
        Assert.Equal("the lazy dog\r\nSecond line\r\n第三", Merge([line, Line(250, "第", "三")], new ImageTextLine(0, [
            Over(line, 0, 0, "the"), lazy, Over(line, 1, 1, "dog")]), other));
        Assert.Equal("Second line", Merge([], other));
        Assert.Equal("", Merge([]));
    }

    [Theory]
    [InlineData("2026-12-28", "2026", "一", "12", "一", "28")]
    [InlineData("1,280.50", "1", "，", "280", "．", "50")]
    [InlineData("共一件", "共", "一", "件")]
    [InlineData("你好，world", "你", "好", "，", " world")]
    [InlineData("用 git 推送", "用", " git", " 推", "送")]
    [InlineData("第3页", "第", "3", "页")]
    [InlineData("甲 乙", "甲", "  乙")]
    public void Spaces_and_marks_are_right_without_a_second_recognizer(string expected, params string[] words)
        => Assert.Equal(expected, Merge([Line(50, words)]));

    [Fact]
    public void Lines_that_are_not_level_are_joined_too()
    {
        ImageTextLine line = Line(0, "日", "期", " 2026", "一", "12");
        (double sin, double cos) = Math.SinCos(20 * Math.PI / 180);
        ImageTextLine Tilt(ImageTextLine level) => new(20, level.Words.Select(word =>
            word with { X = word.X * cos - word.Y * sin, Y = word.X * sin + word.Y * cos }).ToList());
        Assert.Equal("日期 2026-12", Merge([Tilt(line)], Tilt(new ImageTextLine(0, [Over(line, 2, 4, "2026-12")]))));
    }

    [Theory]
    [InlineData(1920, 1080, 1920, 1080, 1)]
    [InlineData(8000, 6000, 4096, 3072, 1)] // A photo is large enough at the size of one decode.
    [InlineData(1080, 20000, 1080, 20000, 3)] // A long screenshot is not made smaller.
    [InlineData(20000, 1080, 20000, 1080, 3)]
    [InlineData(5000, 60000, 2000, 24000, 4)]
    public void Images_are_read_at_a_size_that_keeps_text_readable(
        int width, int height, int regionWidth, int regionHeight, int pieces)
    {
        ImageRegion region = ImageTextBudget.Region(width, height, 0, 0, width, height);
        Assert.Equal((regionWidth, regionHeight), (region.Width, region.Height));
        Assert.True(region.IsValidCopy());
        Assert.True(region.Matches(width, height, copy: true));

        var split = ImageTextBudget.Split(region).ToList();
        Assert.Equal(pieces, split.Count);
        Assert.All(split, piece => Assert.True(piece.Piece.IsValid()));
        // Everything belongs to exactly one piece, which shows it with room around.
        Assert.Equal(0, split[0].OwnedFrom);
        Assert.Equal(Math.Max(region.Width, region.Height), split[^1].OwnedTo);
        for (int i = 1; i < split.Count; i++)
        {
            Assert.Equal(split[i - 1].OwnedTo, split[i].OwnedFrom);
            int start = region.Height >= region.Width ? split[i].Piece.Y : split[i].Piece.X;
            Assert.Equal(128, split[i].OwnedFrom - start);
        }
    }

    [Fact]
    public void Text_from_the_host_is_bounded()
    {
        ImageText With(ImageTextWord word, double angle = 0) => new(100, 50, [new ImageTextLine(angle, [word])]);
        var word = new ImageTextWord("word", 50, 25, 20, 10);
        Assert.True(With(word).IsValid());
        Assert.True(new ImageText(100, 50, []).IsValid());
        Assert.False(new ImageText(0, 50, []).IsValid());
        Assert.False(new ImageText(100, 50, null!).IsValid());
        Assert.False(new ImageText(100, 50, [null!]).IsValid());
        Assert.False(new ImageText(100, 50, [new ImageTextLine(0, [])]).IsValid());
        Assert.False(With(word, angle: double.NaN).IsValid());
        Assert.False(With(word with { X = 101 }).IsValid());
        Assert.False(With(word with { Y = double.NaN }).IsValid());
        Assert.False(With(word with { Width = 0 }).IsValid());
        Assert.False(With(word with { Height = double.PositiveInfinity }).IsValid());
        Assert.False(With(word with { Text = "" }).IsValid());
        Assert.False(With(word with { Text = new string('x', ImageText.MaxWordLength + 1) }).IsValid());
        Assert.False(new ImageText(100, 50, Enumerable.Repeat(new ImageTextLine(0, [word]), ImageText.MaxLines + 1).ToList()).IsValid());
        Assert.False(new ImageText(100, 50, [new ImageTextLine(0, Enumerable.Repeat(word, ImageText.MaxWords + 1).ToList())]).IsValid());
    }

    [Fact]
    public void Longest_text_fits_in_one_message()
    {
        var word = new ImageTextWord("文字文字文字", 12345.6, 12345.6, 1234.5, 1234.5, true);
        var text = new ImageText(20_000, 2_000, Enumerable.Range(0, ImageText.MaxLines).Select(_ =>
            new ImageTextLine(-12.345, Enumerable.Repeat(word, ImageText.MaxWords / ImageText.MaxLines).ToList())).ToList());
        string json = JsonSerializer.Serialize<ControlMessage>(new PreviewImageTextReady("id", "preview", text));
        Assert.InRange(json.Length, 1, PipeChannel.MaxControlLineChars);
        var read = Assert.IsType<PreviewImageTextReady>(JsonSerializer.Deserialize<ControlMessage>(json));
        Assert.Equal(ImageText.MaxLines, read.Text!.Lines.Count);
        Assert.Equal(word, read.Text.Lines[^1].Words[^1]);
    }
}
