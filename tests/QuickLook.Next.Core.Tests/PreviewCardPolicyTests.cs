using System.Globalization;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewCardPolicyTests
{
    // Formats keep their values visible, and every other text is its own key.
    private readonly PreviewCardPolicy _policy = new(
        static key => key.EndsWith("Format", StringComparison.Ordinal)
            ? key + (key == "CardSubtitleFormat" ? " {0}, {1}" : " {0}")
            : key,
        static kind => "kind:" + kind,
        static bytes => bytes + " bytes");

    private FileCard Describe(
        string kind, string? path, PreviewFact[] facts, string? name = null, string? variant = null,
        PreviewFact[]? technical = null, bool letters = false)
        => _policy.Describe(
            new PreviewReady("request", kind, "title", 1, 1)
            {
                Card = new PreviewCard(name, variant, letters, facts, technical),
            },
            path);

    [Fact]
    public void ProgramShowsFewFactsInTheWordsOfTheApp()
    {
        FileCard card = Describe(
            "executable", @"C:\tools\paint.exe",
            [
                new("publisher", "Example Ltd."), new("version", "1.2"), new("architecture", "x64"),
                new("signature", "present"), new("size", "2048"), new("modified", "1700000000"),
            ],
            name: "Paint", variant: "application",
            technical: [new("signers", "Example Root"), new("Entry point", "0x1000")]);

        Assert.Equal(("Paint", "CardApplication"), (card.Name, card.Subtitle));
        Assert.Equal(
            [
                new("CardPublisher", "Example Ltd."), new("CardVersion", "1.2"),
                new("CardArchitecture", "Card64BitFormat x64"), new("CardSignature", "CardSignaturePresent"),
                new("PreviewDetailSize", "2048 bytes"),
                new(
                    "PreviewDetailModified",
                    DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).LocalDateTime.ToString("g", CultureInfo.CurrentCulture)),
            ],
            card.Facts);
        Assert.Equal([new PreviewDetail("CardSigners", "Example Root"), new("Entry point", "0x1000")], card.Technical);
        Assert.False(card.OffersPrograms);
        Assert.False(card.ShowsLetters);
    }

    [Theory]
    [InlineData("x86", "Card32BitFormat x86")]
    [InlineData("ARM64", "Card64BitFormat ARM64")]
    [InlineData("IA64", "IA64")]
    public void ArchitectureNamesItsWidthWhereItIsKnown(string machine, string expected)
        => Assert.Equal(expected, Assert.Single(Describe("executable", "a.exe", [new("architecture", machine)]).Facts).Value);

    [Fact]
    public void FactsTheAppDoesNotUnderstandAreLeftOut()
    {
        FileCard card = Describe(
            "executable", @"C:\tools\paint.exe",
            [
                new("trusted", "yes"), new("signature", "trusted"), new("size", "-4"), new("size", "many"),
                new("modified", "0"), new("modified", "99999999999999"), new("signature", "absent"),
            ],
            variant: "malware");

        Assert.Equal([new PreviewDetail("CardSignature", "CardSignatureAbsent")], card.Facts);
        Assert.Equal(("paint.exe", "kind:executable"), (card.Name, card.Subtitle));
    }

    [Fact]
    public void FontLeadsWithTheNameInItsOwnScript()
    {
        FileCard card = Describe(
            "font", @"C:\fonts\msyh.ttc",
            [new("style", "Regular"), new("localName", "微软雅黑"), new("fonts", "2")],
            name: "Microsoft YaHei", variant: "collection",
            technical: [new("glyphs", "30209")], letters: true);

        Assert.Equal("CardSubtitleFormat 微软雅黑, CardFontCollection", card.Subtitle);
        Assert.Equal([new PreviewDetail("CardFontStyle", "Regular"), new("CardFontCount", "2")], card.Facts);
        Assert.Equal(30_209.ToString("N0", CultureInfo.CurrentCulture), Assert.Single(card.Technical).Value);
        Assert.True(card.ShowsLetters);
        Assert.False(Describe("unknown", "a.bin", [], letters: true).ShowsLetters);
    }

    [Theory]
    [InlineData("unknown", @"C:\data\model.bin", "CardUnknownFileFormat BIN", true)]
    [InlineData("binary", @"C:\data\model", "CardUnknownFile", true)]
    [InlineData("unknown", @"C:\data\model.averylongextension", "CardUnknownFile", true)]
    [InlineData("disk-image", @"C:\data\setup.iso", "kind:disk-image", true)]
    [InlineData("torrent", @"C:\data\a.torrent", "kind:torrent", false)]
    public void UnknownFileSaysItsTypeAndOffersPrograms(string kind, string path, string subtitle, bool offers)
    {
        FileCard card = Describe(kind, path, [new("size", "12")]);

        Assert.Equal((System.IO.Path.GetFileName(path), subtitle), (card.Name, card.Subtitle));
        Assert.Equal(offers, card.OffersPrograms);
    }

    [Fact]
    public void WindowGrowsWithTheCardUpToTheScreen()
    {
        FileCard small = Describe("unknown", "a.bin", [new("size", "12")]);
        FileCard letters = Describe("font", "a.ttf", [new("size", "12")], technical: [new("a", "b")], letters: true);
        var room = (Width: 1_400d, Height: 1_000d);

        var (width, height) = FileCardLayout.Measure(small, room);
        var (widerBy, higherBy) = (FileCardLayout.Measure(letters, room).Width - width, FileCardLayout.Measure(letters, room).Height - height);
        Assert.InRange(width, 560, 700);
        Assert.InRange(height, 200, 400);
        Assert.True(widerBy > 0 && higherBy > 200);
        Assert.Equal((500d, 300d), FileCardLayout.Measure(letters, (500, 300)));
    }

    [Fact]
    public void LettersTakeTheColorOfTheTextAndEmojiKeepTheirs()
    {
        var sample = new NativeRasterImage(
            [0, 0, 0, 255, 0, 0, 0, 128, 0, 0, 0, 0, 10, 20, 30, 40, 9, 9, 9, 9], Width: 2, Height: 2);

        byte[] white = FontSamplePixels.Colored(sample, (255, 255, 255, 255));
        Assert.Equal([255, 255, 255, 255, 128, 128, 128, 128, 0, 0, 0, 0, 10, 20, 30, 40], white);

        byte[] faint = FontSamplePixels.Colored(sample, (0xE4, 0, 0, 0));
        Assert.Equal([0, 0, 0, 0xE4, 0, 0, 0, 114, 0, 0, 0, 0, 10, 20, 30, 40], faint);
        Assert.Equal(255, sample.Bgra[3]);
    }
}
