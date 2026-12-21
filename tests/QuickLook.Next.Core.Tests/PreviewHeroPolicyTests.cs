using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewHeroPolicyTests
{
    [Theory]
    [InlineData(@"C:\data\app.sqlite")]
    [InlineData(@"C:\data\app.sqlite3")]
    [InlineData(@"C:\data\app.db")]
    [InlineData(@"C:\data\app.db-wal")]
    [InlineData(@"C:\data\app.db-shm")]
    [InlineData(@"C:\data\store.mdb")]
    [InlineData(@"C:\data\store.accdb")]
    public void DatabaseFilesAndSidecarsNeverLoadHero(string path)
    {
        var ready = new PreviewReady("req", "database", "db", 1, 1);

        Assert.Equal(PreviewHeroKind.None, PreviewHeroPolicy.Classify(ready, path));
        Assert.False(PreviewHeroPolicy.ShouldLoad(ready, path));
    }

    [Fact]
    public void OfficeLayoutPreviewsNeverLoadLegacyHero()
    {
        var ready = new PreviewReady("req", "office", "deck.pptx", 1, 1)
        {
            TextContent = "Images: 3",
            OfficeLayout = new OfficeLayout("slides"),
        };

        Assert.Equal(PreviewHeroKind.None, PreviewHeroPolicy.Classify(ready, @"C:\docs\deck.pptx"));
        Assert.False(PreviewHeroPolicy.ShouldLoad(ready, @"C:\docs\deck.pptx"));
    }

    [Theory]
    [InlineData("Slides: 4\r\nImages: 2", true)]
    [InlineData("Images: 1\rText: hello", true)]
    [InlineData("Slides: 4\nImages: 0", false)]
    [InlineData("Slides: 4\nWords: 120", false)]
    [InlineData("", false)]
    public void OfficeWithoutLayoutLoadsHeroOnlyWhenEmbeddedImagesExist(string textContent, bool expected)
    {
        var ready = new PreviewReady("req", "office", "doc.docx", 1, 1)
        {
            TextContent = textContent,
        };

        PreviewHeroKind kind = PreviewHeroPolicy.Classify(ready, @"C:\docs\doc.docx");
        Assert.Equal(expected ? PreviewHeroKind.Office : PreviewHeroKind.None, kind);
        Assert.Equal(expected, PreviewHeroPolicy.ShouldLoad(ready, @"C:\docs\doc.docx"));
        Assert.Equal(0, PreviewHeroPolicy.ThumbnailSizeFor(kind));
    }

    [Theory]
    [InlineData("package", @"C:\drop\app.bin", nameof(PreviewHeroKind.Package), 512)]
    [InlineData("archive", @"C:\drop\app.apk", nameof(PreviewHeroKind.Package), 512)]
    [InlineData("archive", @"C:\drop\bundle.msixbundle", nameof(PreviewHeroKind.Package), 512)]
    [InlineData("executable", @"C:\bin\tool.bin", nameof(PreviewHeroKind.Executable), 512)]
    [InlineData("binary", @"C:\bin\library.dll", nameof(PreviewHeroKind.Executable), 512)]
    [InlineData("certificate", @"C:\certs\root.cer", nameof(PreviewHeroKind.Certificate), 256)]
    [InlineData("text", @"C:\notes\readme.txt", nameof(PreviewHeroKind.None), 0)]
    [InlineData("package", "", nameof(PreviewHeroKind.None), 0)]
    public void ClassifyAndThumbnailSizeMatchExpectedHeroCategory(
        string kind,
        string path,
        string expectedKindName,
        int expectedSize)
    {
        var ready = new PreviewReady("req", kind, "title", 1, 1);

        PreviewHeroKind actual = PreviewHeroPolicy.Classify(ready, path);
        Assert.Equal(Enum.Parse<PreviewHeroKind>(expectedKindName), actual);
        Assert.Equal(expectedSize, PreviewHeroPolicy.ThumbnailSizeFor(actual));
    }
}
