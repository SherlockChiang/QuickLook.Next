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
