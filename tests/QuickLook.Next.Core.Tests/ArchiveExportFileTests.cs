using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ArchiveExportFileTests
{
    [Theory]
    [InlineData("文档 (1).pdf", true)]
    [InlineData("photo.2026.jpg", true)]
    [InlineData(".gitignore", true)]
    [InlineData("../report.pdf", false)]
    [InlineData(@"..\report.pdf", false)]
    [InlineData(@"C:\absolute.pdf", false)]
    [InlineData("file:stream", false)]
    [InlineData("report. ", false)]
    [InlineData("...", false)]
    [InlineData("nul.txt", false)]
    [InlineData("COM1.log", false)]
    [InlineData("LPT²", false)]
    public void Only_leaf_names_can_be_published(string name, bool safe)
        => Assert.Equal(safe, ArchiveExportFile.IsSafeName(name));

    [Fact]
    public void Copy_uses_anchored_bytes_and_never_overwrites_or_leaves_a_partial_file()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(root.FullName, "entry.bin");
            byte[] data = new byte[131073];
            Random.Shared.NextBytes(data);
            File.WriteAllBytes(source, data);
            using var input = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            string target = ArchiveExportFile.Copy(input, root.FullName, "导出.bin", default);
            Assert.Equal(data, File.ReadAllBytes(target));
            File.WriteAllText(target, "keep");
            Assert.Throws<IOException>(() => ArchiveExportFile.Copy(input, root.FullName, "导出.bin", default));
            Assert.Equal("keep", File.ReadAllText(target));
            Assert.Throws<OperationCanceledException>(() => ArchiveExportFile.Copy(input, root.FullName, "stop", new(true)));
            Assert.Throws<InvalidDataException>(() => ArchiveExportFile.Copy(input, root.FullName, "../escape", default));
            Assert.Equal(2, root.GetFiles().Length);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Output_is_bounded_even_when_a_listing_misreports_its_size()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var source = File.Create(Path.Combine(root.FullName, "large"));
            source.SetLength(NativeAbi.MaxArchiveEntryOutputBytes + 1);
            Assert.Throws<InvalidDataException>(() => ArchiveExportFile.Copy(source.SafeFileHandle, root.FullName, "out", default));
            Assert.Single(root.GetFiles());
        }
        finally { root.Delete(recursive: true); }
    }
}
