using QuickLook.Next.App;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class PdfMatchExcerptTests
{
    private static PdfTextController Loaded(params string[] pages)
    {
        var controller = new PdfTextController((_, _, _, _) => throw new InvalidOperationException());
        controller.ApplyDocument(new PdfTextDocument("ready", pages.Length,
            pages.Select((text, index) => new PdfTextPage(index, text, false)).ToArray(), false, 0));
        return controller;
    }

    [Fact]
    public void Page_hits_follow_the_active_utf16_range_across_wrap_clear_and_file_switch()
    {
        var search = Loaded("😀Ab aB", "other", "ab");
        search.SetSearchQuery(" ab ");
        Assert.Equal([new PdfSearchHit(0, 2, 4), new PdfSearchHit(0, 5, 7)], search.HitsOnPage(0));
        Assert.Empty(search.HitsOnPage(1));
        search.MoveSearch(1);
        Assert.Equal(new PdfSearchHit(0, 5, 7), search.CurrentHit);
        search.MoveSearch(1);
        Assert.Equal(new PdfSearchHit(2, 0, 2), search.CurrentHit);
        search.MoveSearch(1);
        Assert.Equal(new PdfSearchHit(0, 2, 4), search.CurrentHit);
        search.ClearSearch();
        Assert.Empty(search.HitsOnPage(2));
        Assert.Null(search.CurrentHit);
        search.SetSearchQuery("other");
        search.Clear();
        Assert.Empty(search.HitsOnPage(1));
    }

    [Fact]
    public void Rotated_matches_use_their_own_character_widths()
    {
        var search = Loaded("abcabc");
        search.SetSearchQuery("bc");
        var lines = new PdfPageLines(new PdfPageText(0, 100, 100, "abcabc",
            [new PdfTextLine(0, 300, 100, 40, [10, 20, 30, 10, 20, 30], [0, 10000])], false, false));
        var hits = search.HitsOnPage(0).SelectMany(hit => lines.Boxes(hit.Start, hit.End)).ToArray();
        Assert.Equal((300d, 110d), hits[0][0]);
        Assert.Equal((260d, 220d), hits[1][2]);
        Assert.True(PdfSearchPosition.Corresponds("abc", lines.Text));
        Assert.False(PdfSearchPosition.Corresponds("zbcabc", lines.Text));
    }

    [Theory]
    [InlineData(200, 220, 100, 100)]
    [InlineData(110, 130, 100, 0)]
    [InlineData(800, 820, 100, 610)]
    [InlineData(390, 410, 100, 200)]
    [InlineData(1400, 1440, 100, 900)]
    [InlineData(200, 900, 100, 100)]
    public void Only_scroll_for_obscured_or_offscreen_matches(double start, double end, double offset, double expected)
        => Assert.Equal(expected, PdfSearchPosition.Offset(start, end, offset, 400, 900, 100));

    [Fact]
    public void Repeated_hits_keep_their_own_offset_case_and_page_ordinal()
    {
        var controller = Loaded("One needle then NEEDLE", "next Needle");
        controller.SetSearchQuery(" needle ");
        Assert.Equal(new PdfMatchExcerpt(0, 1, 4, "One ", "needle", " then NEEDLE"), controller.CurrentExcerpt());
        controller.MoveSearch(1);
        Assert.Equal(new PdfMatchExcerpt(0, 2, 16, "One needle then ", "NEEDLE", ""), controller.CurrentExcerpt());
        Assert.Equal(2, controller.SetSearchQuery("needle").Current);
        controller.MoveSearch(1);
        Assert.Equal(new PdfMatchExcerpt(1, 1, 5, "next ", "Needle", ""), controller.CurrentExcerpt());
        controller.MoveSearch(1);
        Assert.Equal(4, controller.CurrentExcerpt()?.Offset);
        controller.MoveSearch(-1);
        Assert.Equal(1, controller.CurrentExcerpt()?.PageIndex);
    }

    [Fact]
    public void Excerpts_are_bounded_and_do_not_split_utf16_pairs_or_change_page_copy()
    {
        string page = "before😀" + new string('A', 30) + "\t中\n" + new string('B', 30) + "😀after";
        var controller = Loaded(page);
        controller.SetSearchQuery("中");
        var excerpt = Assert.IsType<PdfMatchExcerpt>(controller.CurrentExcerpt());
        Assert.StartsWith("…😀", excerpt.Before);
        Assert.EndsWith("😀…", excerpt.After);
        Assert.EndsWith(" ", excerpt.Before);
        Assert.StartsWith(" ", excerpt.After);
        Assert.Equal(page, controller.GetPageText(0));
    }

    [Fact]
    public void No_result_clear_and_file_switch_discard_the_previous_excerpt()
    {
        var controller = Loaded("cat cat");
        controller.SetSearchQuery("cat");
        controller.MoveSearch(1);
        controller.SetSearchQuery("dog");
        Assert.Null(controller.CurrentExcerpt());
        controller.SetSearchQuery("cat");
        controller.ClearSearch();
        Assert.Null(controller.CurrentExcerpt());
        controller.SetSearchQuery("cat");
        controller.Clear();
        Assert.Null(controller.CurrentExcerpt());
    }

    [Fact]
    public void A_dense_page_has_a_bounded_final_match()
    {
        var controller = Loaded(new string('a', PdfTextController.MaxMatches + 200));
        controller.SetSearchQuery("a");
        controller.MoveSearch(-1);
        var excerpt = Assert.IsType<PdfMatchExcerpt>(controller.CurrentExcerpt());
        Assert.Equal(PdfTextController.MaxMatches, excerpt.PageOccurrence);
        Assert.Equal(PdfTextController.MaxMatches - 1, excerpt.Offset);
        Assert.Equal(33, excerpt.After.Length);
    }

    [Fact]
    public void Truncation_at_a_space_or_inside_an_emoji_keeps_the_matched_length()
    {
        var prefix = new string('a', PdfTextController.MaxQueryChars - 1);
        var controller = Loaded(prefix);
        controller.SetSearchQuery(prefix + " xx");
        Assert.Equal(prefix, controller.CurrentExcerpt()?.Match);
        controller.SetSearchQuery(prefix + "😀");
        Assert.Equal(prefix, controller.CurrentExcerpt()?.Match);
    }
}
