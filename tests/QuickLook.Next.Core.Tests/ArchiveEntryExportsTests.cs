using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ArchiveEntryExportsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ql-export-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;

    public ArchiveEntryExportsTests() => _root = Path.Combine(_folder, "app-export");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private ArchiveEntryExports Exports(int maxFiles = 32, long maxBytes = 1 << 20) => new(new Lazy<string>(_root), maxFiles, maxBytes);

    private string Source(byte[] content)
    {
        string path = Path.Combine(Directory.CreateDirectory(_folder).FullName, Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, content);
        return path;
    }

    private async Task<ArchiveEntryExport> CreateAsync(
        ArchiveEntryExports exports, byte[] content, string name = "a/b.txt", int? zone = null, CancellationToken token = default)
    {
        using var source = File.OpenHandle(Source(content));
        return await exports.CreateAsync(source, content.Length, name, zone, token);
    }

    private static bool Gone(ArchiveEntryExport export) => !Directory.Exists(Path.GetDirectoryName(export.Path));

    [Fact]
    public async Task CopyHasTheContentTheNameAndTheMark()
    {
        var content = new byte[2_500_000];
        Random.Shared.NextBytes(content);
        using var export = await CreateAsync(Exports(), content, "docs/报告 \u202Efdp.docm", FileZoneMark.Internet);
        Assert.Equal("报告 fdp.docm", Path.GetFileName(export.Path));
        Assert.Equal(_root, Path.GetDirectoryName(Path.GetDirectoryName(export.Path)));
        Assert.Equal(content, File.ReadAllBytes(export.Path));
        Assert.Equal(FileZoneMark.Internet, FileZoneMark.Read(export.Path));

        // Explorer and "Extract to" copy the mark with the file.
        string target = Path.Combine(_folder, "saved.docm");
        File.Copy(export.Path, target);
        Assert.Equal(FileZoneMark.Internet, FileZoneMark.Read(target));

        using var plain = await CreateAsync(Exports(), [], "empty");
        Assert.Equal(0, new FileInfo(plain.Path).Length);
        Assert.Null(FileZoneMark.Read(plain.Path));
    }

    [Fact]
    public async Task FileThatNobodyTookIsDeleted()
    {
        var exports = Exports();
        var unused = await CreateAsync(exports, [1]);
        var taken = await CreateAsync(exports, [2]);
        taken.HandOver();
        unused.Dispose();
        taken.Dispose();
        Assert.True(Gone(unused));
        Assert.True(File.Exists(taken.Path));
    }

    [Fact]
    public async Task OnlyTheLatestFilesStay()
    {
        var exports = Exports(maxFiles: 3, maxBytes: 100);
        var files = new List<ArchiveEntryExport>();
        foreach (int size in new[] { 1, 1, 1, 1, 99, 500 })
        {
            files.Add(await CreateAsync(exports, new byte[size]));
            files[^1].HandOver();
            files[^1].HandOver();
        }
        // The fourth pushed out the first, the fifth left room for one more byte, and the last is alone.
        Assert.All(files[..5], file => Assert.True(Gone(file)));
        Assert.True(File.Exists(files[5].Path));
    }

    [Fact]
    public async Task NothingStaysOfAFailedCopy()
    {
        using var source = File.OpenHandle(Source([1, 2, 3]));
        await Assert.ThrowsAsync<EndOfStreamException>(() => Exports().CreateAsync(source, 9, "a.txt", null, default));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Exports().CreateAsync(source, 3, "a.txt", null, stop.Token));
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task OldFilesGoWhateverTheirName()
    {
        var exports = Exports();
        var old = await CreateAsync(exports, [1], "旧.txt");
        old.HandOver();
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(old.Path)!, DateTime.UtcNow.AddDays(-2));
        string foreign = Directory.CreateDirectory(Path.Combine(_root, "mine")).FullName;
        Directory.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddDays(-2));
        var recent = await CreateAsync(exports, [1]);
        Assert.True(Gone(old));
        Assert.True(Directory.Exists(foreign));
        Assert.True(File.Exists(recent.Path));
    }

    [Fact]
    public async Task ShownEntrySharesOneCopyThatEndsWithIt()
    {
        var exports = Exports();
        var entry = Entry("中/图.png", [7, 8, 9], FileZoneMark.Internet);
        var first = await entry.ExportAsync(exports, default);
        Assert.Same(first, await entry.ExportAsync(exports, default));
        Assert.Equal("图.png", Path.GetFileName(first.Path));
        Assert.Equal([7, 8, 9], File.ReadAllBytes(first.Path));
        Assert.Equal(FileZoneMark.Internet, FileZoneMark.Read(first.Path));
        // Another program moved it away. The next use needs a new one.
        File.Delete(first.Path);
        var second = await entry.ExportAsync(exports, default);
        Assert.True(File.Exists(second.Path));
        entry.Dispose();
        await WaitAsync(() => Gone(second));

        var dragged = Entry("a.png", [1], null);
        var kept = await dragged.ExportAsync(exports, default);
        kept.HandOver();
        dragged.Dispose();
        await Task.Delay(50);
        Assert.True(File.Exists(kept.Path));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Entry("b.png", [1], null, dispose: true).ExportAsync(exports, default));
    }

    [Fact]
    public async Task OfferNamesTheEntryAndHandsOverItsCopy()
    {
        var session = new PreviewSession();
        session.SetSelection(["a.zip", "b.zip"]);
        session.Begin("a.zip", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("a.zip");
        var exports = Exports();
        Assert.Null(FileTransferOffer.CaptureEntry(session, blocked: true, "in/x.txt", _ => throw new InvalidOperationException()));
        var offer = FileTransferOffer.CaptureEntry(session, blocked: false, "in/x.txt", token => CreateAsync(exports, [5], "in/x.txt", null, token))!;
        Assert.True(offer.FromArchive);
        offer.HandOver(); // Nothing was made yet.
        string path = (await offer.ResolveAsync((file, _) => Task.FromResult(file), default))![0];
        Assert.Equal("x.txt", Path.GetFileName(path));
        offer.HandOver();
        Assert.True(File.Exists(path));

        var failing = FileTransferOffer.CaptureEntry(session, false, "x", _ => Task.FromException<ArchiveEntryExport>(new IOException()))!;
        await Assert.ThrowsAsync<IOException>(() => failing.ResolveAsync((file, _) => Task.FromResult(file), default));
        var late = FileTransferOffer.CaptureEntry(session, false, "x", async token =>
        {
            var made = await CreateAsync(exports, [5]);
            session.Begin("b.zip", PreviewNavigationSource.ExplorerSwitch);
            return made;
        })!;
        Assert.Null(await late.ResolveAsync((file, _) => Task.FromResult(file), default));
        Assert.False(FileTransferOffer.Capture(session, false)?.FromArchive ?? false);
    }

    [Fact]
    public void RowOfAShownFolderNeedsNoPlaceInTheSelection()
    {
        var session = new PreviewSession();
        session.SetSelection([@"C:\folder", @"C:\b.txt"]);
        session.Begin(@"C:\folder", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath(@"C:\folder");
        Assert.Null(FileTransferOffer.Capture(session, false, @"C:\folder\a.txt"));
        Assert.Equal([@"C:\folder\a.txt"], FileTransferOffer.Capture(session, false, @"C:\folder\a.txt", listed: true)!.Paths);
    }

    private ArchiveEntryHandoff Entry(string name, byte[] content, int? zone, bool dispose = false)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("N"))).FullName, "entry.png");
        var writer = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        writer.Write(content);
        writer.Flush();
        FileZoneMark.TryWrite(path, zone);
        var entry = new ArchiveEntryHandoff("id", path, writer, name, zone);
        Assert.False(entry.SealReadOnly(content.Length + 1));
        Assert.False(entry.SealReadOnly(NativeAbi.MaxArchiveEntryOutputBytes + 1));
        Assert.True(entry.SealReadOnly(content.Length));
        if (dispose)
            entry.Dispose();
        return entry;
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        for (int i = 0; i < 100 && !done(); i++)
            await Task.Delay(50);
        Assert.True(done());
    }
}
