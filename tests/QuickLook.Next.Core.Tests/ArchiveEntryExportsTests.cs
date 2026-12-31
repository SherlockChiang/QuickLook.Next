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
    public async Task FilesOfEarlierRunsCountAsWell()
    {
        var earlier = new List<ArchiveEntryExport>();
        for (int i = 0; i < 4; i++)
        {
            // Another limit then, or a run that was ended before it could clean up.
            earlier.Add(await CreateAsync(Exports(), new byte[10]));
            earlier[i].HandOver();
            Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(earlier[i].Path)!, DateTime.UtcNow.AddHours(i - 5));
        }
        string foreign = Directory.CreateDirectory(Path.Combine(_root, "mine")).FullName;
        File.WriteAllText(Path.Combine(foreign, "x"), "x");

        var exports = Exports(maxFiles: 3);
        exports.CleanUp();
        Assert.Equal([true, false, false, false], earlier.Select(Gone));
        var next = await CreateAsync(exports, new byte[10]);
        Assert.False(Gone(earlier[1])); // Nobody took the new one yet.
        next.HandOver();
        Assert.Equal([true, true, false, false], earlier.Select(Gone));

        var small = Exports(maxBytes: 25);
        small.CleanUp();
        Assert.Equal([true, true, true, false], earlier.Select(Gone));
        Assert.False(Gone(next));
        Assert.True(File.Exists(Path.Combine(foreign, "x")));
    }

    [Fact]
    public async Task FilesThatAreGoneNeedNoRoom()
    {
        var exports = Exports(maxFiles: 2);
        var moved = await CreateAsync(exports, [1]);
        var first = await CreateAsync(exports, [1]);
        moved.HandOver();
        File.Delete(moved.Path);
        first.HandOver();
        var second = await CreateAsync(exports, [1]);
        second.HandOver();
        Assert.True(File.Exists(first.Path));
        Assert.True(File.Exists(second.Path));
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
        // Whoever got it may change it, so the next one needs the content of the archive again.
        second.HandOver();
        File.WriteAllText(second.Path, "changed");
        var third = await entry.ExportAsync(exports, default);
        Assert.NotEqual(second.Path, third.Path);
        Assert.Equal([7, 8, 9], File.ReadAllBytes(third.Path));
        Assert.Equal(FileZoneMark.Internet, FileZoneMark.Read(third.Path));
        entry.Dispose();
        await WaitAsync(() => Gone(third));
        Assert.Equal("changed", File.ReadAllText(second.Path));

        var dragged = Entry("a.png", [1], null);
        var kept = await dragged.ExportAsync(exports, default);
        kept.HandOver();
        dragged.Dispose();
        await Task.Delay(50);
        Assert.True(File.Exists(kept.Path));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Entry("b.png", [1], null, dispose: true).ExportAsync(exports, default));
    }

    [Fact]
    public async Task CopyToSaveOutlastsThePreviewButNotItsUse()
    {
        var exports = Exports(maxFiles: 1);
        var entry = Entry("a.txt", [1, 2], null);
        var copy = await entry.ExportAsync(exports, default);
        var use = copy.Claim();
        Assert.True(copy.Taken);
        var other = await entry.ExportAsync(exports, default);
        Assert.NotEqual(copy.Path, other.Path);
        // Neither the end of the preview nor the limit for the others takes it away while a place is chosen.
        entry.Dispose();
        await WaitAsync(() => Gone(other));
        for (int i = 0; i < 3; i++)
            (await CreateAsync(exports, [1])).HandOver();
        Assert.Equal([1, 2], File.ReadAllBytes(copy.Path));
        use.Dispose();
        Assert.True(Gone(copy));
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task OfferNeedsAnotherFileOnceItsOwnWasTaken()
    {
        var session = new PreviewSession();
        session.SetSelection(["a.zip"]);
        session.Begin("a.zip", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("a.zip");
        var exports = Exports();
        using var shared = new SharedArchiveExport(() => CreateAsync(exports, [5], "x.txt"));
        var drag = FileTransferOffer.CaptureEntry(session, false, "x.txt", shared.GetAsync)!;
        var copy = FileTransferOffer.CaptureEntry(session, false, "x.txt", shared.GetAsync)!;
        Task<string[]?> Resolve(FileTransferOffer offer) => offer.ResolveAsync((file, _) => Task.FromResult(file), default);
        string first = (await Resolve(drag))![0];
        Assert.Equal(first, (await Resolve(copy))![0]);
        Assert.False(drag.Taken);
        copy.HandOver();
        Assert.True(drag.Taken);
        string next = (await Resolve(drag))![0];
        Assert.False(drag.Taken);
        Assert.NotEqual(first, next);
        Assert.Null(FileTransferOffer.Capture(session, false)?.Claim());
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
        Assert.Equal([@"C:\folder\a.txt"], FileTransferOffer.CaptureListed(session, false, [@"C:\folder\a.txt"])!.Paths);
        string[] several = [@"C:\folder\a.txt", @"C:\folder\sub"];
        Assert.Equal(several, FileTransferOffer.CaptureListed(session, false, several)!.Paths);
        Assert.Null(FileTransferOffer.CaptureListed(session, temporary: true, several));
        Assert.Null(FileTransferOffer.CaptureListed(session, false, []));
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
