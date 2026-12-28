using System.Text.Json;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class PdfDocumentJsonTests
{
    private static readonly PdfPageText Page = new(
        3,
        612,
        792,
        "ab\nc",
        [new PdfTextLine(0, 1_000, 2_000, 1_200, [600, 500], null), new PdfTextLine(3, 0, 0, 1, [0], [0, 10_000])],
        false,
        false);

    [Fact]
    public void Pages_with_places_for_all_their_text_are_accepted()
    {
        Assert.True(PdfDocumentJson.AreValid([Page], 3, 1));
        Assert.True(PdfDocumentJson.AreValid([Page, Page with { PageIndex = 4 }], 3, 8));
        Assert.True(PdfDocumentJson.AreValid([], 3, 8));
        Assert.True(PdfDocumentJson.AreValid([Page with { Text = "", Lines = [] }], 3, 1));
        Assert.True(PdfDocumentJson.AreValid(
            [new PdfPageText(3, 0, 0, "", [], false, true)], 3, 1));
        Assert.True(PdfDocumentJson.AreValid(
            [Page with { Lines = [Page.Lines[0], Page.Lines[1] with { Direction = [7_071, -7_071] }] }], 3, 1));
    }

    [Fact]
    public void Pages_that_were_not_asked_for_are_rejected()
    {
        Assert.False(PdfDocumentJson.AreValid(null, 3, 1));
        Assert.False(PdfDocumentJson.AreValid([null!], 3, 1));
        Assert.False(PdfDocumentJson.AreValid([Page], 2, 1));
        Assert.False(PdfDocumentJson.AreValid([Page, Page], 3, 8));
        Assert.False(PdfDocumentJson.AreValid([Page, Page with { PageIndex = 4 }], 3, 1));
    }

    [Fact]
    public void Text_without_places_and_places_without_text_are_rejected()
    {
        PdfTextLine first = Page.Lines[0], second = Page.Lines[1];
        foreach (PdfPageText page in new[]
        {
            Page with { Text = null! },
            Page with { Lines = null! },
            Page with { Lines = [] },
            Page with { Lines = [first] },
            Page with { Lines = [second] },
            Page with { Lines = [first, null!] },
            Page with { Lines = [first, second, second] },
            Page with { Lines = [second, first] },
            Page with { Lines = [first with { Advances = [600] }, second] },
            Page with { Lines = [first with { Advances = [600, 500, 1] }, second] },
            Page with { Lines = [first with { Advances = [600, -1] }, second] },
            Page with { Lines = [first with { Advances = [int.MaxValue, 1] }, second] },
            Page with { Lines = [first with { Advances = [] }, second] },
            Page with { Lines = [first with { Advances = null! }, second] },
            Page with { Lines = [first with { Height = 0 }, second] },
            Page with { Lines = [first, second with { Advances = [0, 0] }] },
            Page with { Lines = [first with { Direction = [] }, second] },
            Page with { Lines = [first with { Direction = [5_000, 0] }, second] },
            Page with { Lines = [first with { Direction = [int.MinValue, 0] }, second] },
            Page with { Text = "abxc" },
            Page with { Text = "ab\nc\n" },
            Page with { Width = 0 },
            Page with { Height = double.NaN },
            Page with { Width = double.PositiveInfinity },
            Page with { Failed = true },
        })
        {
            Assert.False(PdfDocumentJson.AreValid([page], 3, 1));
        }
    }

    [Fact]
    public void Pages_have_limits()
    {
        string text = new('x', PdfTextJson.MaxPageTextBytes);
        PdfPageText Full(string content)
            => Page with { Text = content, Lines = [new PdfTextLine(0, 0, 0, 1, new int[content.Length], null)] };
        Assert.True(PdfDocumentJson.AreValid([Full(text)], 3, 1));
        Assert.False(PdfDocumentJson.AreValid([Full(text + "x")], 3, 1));

        PdfPageText Lines(int count) => Page with
        {
            Text = string.Join('\n', Enumerable.Repeat("x", count)),
            Lines = [.. Enumerable.Range(0, count).Select(index => new PdfTextLine(index * 2, 0, 0, 1, [1], null))],
        };
        Assert.True(PdfDocumentJson.AreValid([Lines(PdfDocumentJson.MaxLinesPerPage)], 3, 1));
        Assert.False(PdfDocumentJson.AreValid([Lines(PdfDocumentJson.MaxLinesPerPage + 1)], 3, 1));

        Assert.True(PdfDocumentJson.IsValidPageRequest(0, PdfDocumentJson.MaxPagesPerRequest));
        Assert.False(PdfDocumentJson.IsValidPageRequest(0, PdfDocumentJson.MaxPagesPerRequest + 1));
        Assert.False(PdfDocumentJson.IsValidPageRequest(-1, 1));
        Assert.False(PdfDocumentJson.IsValidPageRequest(0, 0));
    }

    [Fact]
    public void Outlines_are_checked()
    {
        PdfOutlineItem item = new("Title", 0, 1, 20, true);
        PdfDocumentInfo Info(params PdfOutlineItem[] items) => new(2, items, false);
        Assert.True(PdfDocumentJson.IsValid(Info()));
        Assert.True(PdfDocumentJson.IsValid(Info(
            item, item with { Level = 1 }, item with { Level = 2, PageIndex = null, Top = null }, item)));
        Assert.True(PdfDocumentJson.IsValid(Info([.. Enumerable.Repeat(item, PdfDocumentJson.MaxOutlineItems)])));

        Assert.False(PdfDocumentJson.IsValid(null));
        Assert.False(PdfDocumentJson.IsValid(new PdfDocumentInfo(2, null!, false)));
        Assert.False(PdfDocumentJson.IsValid(new PdfDocumentInfo(-1, [], false)));
        foreach (PdfOutlineItem[] items in new PdfOutlineItem[][]
        {
            [null!],
            [item with { Title = null! }],
            [item with { Title = new string('x', PdfDocumentJson.MaxTitleChars + 1) }],
            [item with { Level = -1 }],
            [item with { Level = 1 }],
            [item, item with { Level = 2 }],
            [item with { PageIndex = 2 }],
            [item with { PageIndex = -1 }],
            [item with { PageIndex = null }],
            [item with { Top = double.NaN }],
            [.. Enumerable.Repeat(item, PdfDocumentJson.MaxOutlineItems + 1)],
        })
        {
            Assert.False(PdfDocumentJson.IsValid(Info(items)));
        }
    }

    [Fact]
    public void Native_results_are_read_and_checked()
    {
        const string info = """
            {"pageCount":2,"outline":[{"title":"A","level":0,"pageIndex":1,"top":2.5,"isOpen":true},
             {"title":"B","level":1,"isOpen":false}],"isOutlineTruncated":true}
            """;
        Assert.True(PdfDocumentJson.TryParseInfo(info, out PdfDocumentInfo? document, out _));
        Assert.True(document.IsOutlineTruncated);
        Assert.Equal(
            [new PdfOutlineItem("A", 0, 1, 2.5, true), new PdfOutlineItem("B", 1, null, null, false)],
            document.Outline);

        const string page = """
            [{"pageIndex":0,"width":10.5,"height":20,"text":"a","lines":[{"start":0,"x":-5,"y":1,"height":9,
              "advances":[7]}],"truncated":true,"failed":false}]
            """;
        Assert.True(PdfDocumentJson.TryParsePages(page, 0, 1, out PdfPageText[]? pages, out _));
        Assert.Equal(-5, Assert.Single(Assert.Single(pages).Lines).X);
        Assert.False(PdfDocumentJson.TryParsePages(page, 1, 1, out _, out string? error));
        Assert.NotNull(error);
        foreach (string json in new[] { "", "null", "{}", "[1]", "[{}]", """{"pageCount":1}""" })
        {
            Assert.False(PdfDocumentJson.TryParseInfo(json, out _, out _));
            Assert.False(PdfDocumentJson.TryParsePages(json, 0, 1, out _, out _));
        }
    }

    [Fact]
    public void Messages_survive_the_pipe()
    {
        string request = new('a', 32), document = new('b', 32);
        foreach (ControlMessage message in new ControlMessage[]
        {
            new PdfDocumentOpenHandle(document, 42, 128, "report.pdf"),
            new PdfDocumentClose(document),
            new PdfPagesOpen(request, document, 5, 2),
        })
        {
            Assert.Equal(message, ProtocolJson.Deserialize(ProtocolJson.Serialize(message)));
        }

        var info = new PdfDocumentInfo(1, [new PdfOutlineItem("A", 0, null, null, false)], false);
        PdfDocumentReady ready = Assert.IsType<PdfDocumentReady>(
            ProtocolJson.Deserialize(ProtocolJson.Serialize(new PdfDocumentReady(document, info))));
        Assert.Equal(JsonSerializer.Serialize(info), JsonSerializer.Serialize(ready.Document));

        PdfPagesReady pages = Assert.IsType<PdfPagesReady>(
            ProtocolJson.Deserialize(ProtocolJson.Serialize(new PdfPagesReady(request, [Page]))));
        Assert.Equal(JsonSerializer.Serialize(Page), JsonSerializer.Serialize(Assert.Single(pages.Pages)));
    }
}
