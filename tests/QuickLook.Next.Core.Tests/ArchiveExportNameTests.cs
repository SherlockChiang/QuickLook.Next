using Xunit;

namespace QuickLook.Next.App;

public sealed class ArchiveExportNameTests
{
    [Theory]
    [InlineData("photos/2026/海边 1.jpg", "海边 1.jpg")]
    [InlineData(@"a\b\c.txt", "c.txt")]
    [InlineData("../../evil.dll", "evil.dll")]
    [InlineData("C:/Windows/x.ini", "x.ini")]
    [InlineData("a:b.txt", "a_b.txt")]
    [InlineData("notes.txt:Zone.Identifier", "notes.txt_Zone.Identifier")]
    [InlineData("what?<1>|*\".md", "what__1____.md")]
    [InlineData("tab\there\u0007.txt", "tab_here_.txt")]
    [InlineData("photo\u202Egpj.exe", "photogpj.exe")]
    [InlineData("\u2067a\u2069\u200F.png", "a.png")]
    [InlineData("  name . ", "name")]
    [InlineData("report.pdf...", "report.pdf")]
    [InlineData(".gitignore", ".gitignore")]
    [InlineData("👨‍👩‍👧.png", "👨‍👩‍👧.png")]
    [InlineData("con", "_con")]
    [InlineData("NUL.txt", "_NUL.txt")]
    [InlineData("com1 .tar.gz", "_com1 .tar.gz")]
    [InlineData("LPT².log", "_LPT².log")]
    [InlineData("common.txt", "common.txt")]
    [InlineData("folder/", "file")]
    [InlineData("...", "file")]
    [InlineData("..", "file")]
    [InlineData("\u202E", "file")]
    public void NameIsSafe(string entry, string expected) => Assert.Equal(expected, ArchiveExportName.From(entry, 160));

    [Fact]
    public void WholePathFitsForOldPrograms()
    {
        string entry = new string('n', 300) + ".pdf";
        Assert.Equal(259, ArchiveExportName.PathIn(@"C:\" + new string('f', 150), entry).Length);
        Assert.Equal(164, ArchiveExportName.PathIn(@"C:\a", "x/" + entry)[1..].Length);
        Assert.EndsWith(".pdf", ArchiveExportName.PathIn(@"C:\" + new string('f', 400), entry));
    }

    [Fact]
    public void LongNameKeepsItsExtension()
    {
        string name = ArchiveExportName.From(new string('长', 300) + ".docx", 40);
        Assert.Equal(new string('长', 35) + ".docx", name);
        // Neither half a character nor a dot stays at the cut.
        Assert.Equal(new string('a', 15) + ".png", ArchiveExportName.From(new string('a', 15) + "😀😀😀.png", 20));
        Assert.Equal(new string('a', 14) + ".png", ArchiveExportName.From(new string('a', 14) + "... bbb.png", 20));
        // This is no extension that a program could know.
        Assert.Equal(new string('b', 20), ArchiveExportName.From(new string('b', 30) + "." + new string('c', 40), 20));
    }
}
