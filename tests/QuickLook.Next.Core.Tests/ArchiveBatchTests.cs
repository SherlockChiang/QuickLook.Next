using QuickLook.Next.Contracts;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ArchiveBatchTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ql-batch-").FullName;
    private readonly string _root;
    private readonly string _target;
    private readonly List<string> _open = [];

    public ArchiveBatchTests()
        => (_root, _target) = (Path.Combine(_folder, "app-export"), Directory.CreateDirectory(Path.Combine(_folder, "target")).FullName);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly PreviewListingItem[] Items =
    [
        new("docs", "docs/", "", true), new("deep", "docs/deep/", "docs/", true), new("a.txt", "docs/a.txt", "docs/", false) { Size = 2 },
        new("b.txt", "docs/deep/b.txt", "docs/deep/", false) { Size = 2 }, new("c.txt", "c.txt", "", false) { Size = 2 },
    ];

    private ArchiveExtractPlan Plan(string folder) => ArchiveExtractPlan.Create(Items, ["docs/", "c.txt"], folder, Path.Exists);

    /// <summary>Each file holds the number of the call that read it.</summary>
    private ArchiveReader Reader(Func<string, bool>? readable = null, Action<int>? before = null, int length = 2)
    {
        int calls = 0;
        return (path, token) =>
        {
            before?.Invoke(++calls);
            token.ThrowIfCancellationRequested();
            if (readable?.Invoke(path) == false)
                return Task.FromResult<ArchiveEntryHandoff?>(null);
            string file = Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, "read", Guid.NewGuid().ToString("N"))).FullName, "x");
            var writer = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            writer.Write(new byte[length]);
            writer.Flush();
            var entry = new ArchiveEntryHandoff("id", file, writer, path, FileZoneMark.Internet);
            Assert.True(entry.SealReadOnly(length));
            _open.Add(file);
            return Task.FromResult<ArchiveEntryHandoff?>(entry);
        };
    }

    private string[] Left(string folder) => [.. Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path)).Order()];

    [Fact]
    public async Task FilesComeWithTheirFoldersAndTheirMark()
    {
        File.WriteAllText(Path.Combine(_target, "c.txt"), "mine");
        var done = new List<int>();
        var result = await ArchiveBatchWriter.WriteAsync(Plan(_target), Reader(), 6, done.Add, default);
        Assert.Equal((0, 6), result);
        Assert.Equal([1, 2, 3], done);
        Assert.Equal(["c (2).txt", "c.txt", "docs", @"docs\a.txt", @"docs\deep", @"docs\deep\b.txt"], Left(_target));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(_target, "c.txt")));
        Assert.Equal(new byte[2], File.ReadAllBytes(Path.Combine(_target, "docs", "deep", "b.txt")));
        Assert.Equal(FileZoneMark.Internet, FileZoneMark.Read(Path.Combine(_target, "docs", "a.txt")));
        Assert.All(_open, file => Assert.False(File.Exists(file)));
    }

    [Fact]
    public async Task UnreadableFilesAreCountedUnlessNoneIsLeft()
    {
        Assert.Equal((1, 4), await ArchiveBatchWriter.WriteAsync(Plan(_target), Reader(path => path != "docs/a.txt"), 100, null, default));
        Assert.Equal(["c.txt", "docs", @"docs\deep", @"docs\deep\b.txt"], Left(_target));
        string empty = Directory.CreateDirectory(Path.Combine(_folder, "empty")).FullName;
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveBatchWriter.WriteAsync(Plan(empty), Reader(_ => false), 100, null, default));
        Assert.Empty(Left(empty));
    }

    [Fact]
    public async Task NothingStaysOfWorkThatStops()
    {
        File.WriteAllText(Path.Combine(_target, "mine.txt"), "mine");
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveBatchWriter.WriteAsync(
            Plan(_target), Reader(before: call => { if (call == 3) stop.Cancel(); }), 100, null, stop.Token));
        Assert.Equal(["mine.txt"], Left(_target));
        // The archive holds more than it claimed.
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveBatchWriter.WriteAsync(Plan(_target), Reader(length: 5), 12, null, default));
        Assert.Equal(["mine.txt"], Left(_target));
        // Somebody else took a name after the plan was made.
        var plan = Plan(_target);
        File.WriteAllText(Path.Combine(_target, "c.txt"), "other");
        await Assert.ThrowsAsync<IOException>(() => ArchiveBatchWriter.WriteAsync(plan, Reader(), 100, null, default));
        Assert.Equal(["c.txt", "mine.txt"], Left(_target));
        Assert.Equal("other", File.ReadAllText(Path.Combine(_target, "c.txt")));
        // What came into a new folder meanwhile is not ours.
        await Assert.ThrowsAsync<IOException>(() => ArchiveBatchWriter.WriteAsync(Plan(_target), Reader(before: call =>
        {
            if (call != 3)
                return;
            File.WriteAllText(Path.Combine(_target, "docs", "theirs.txt"), "theirs");
            throw new IOException();
        }), 100, null, default));
        Assert.Equal(["c.txt", "docs", @"docs\theirs.txt", "mine.txt"], Left(_target));
    }

    [Fact]
    public async Task SeveralFilesForAnotherProgramStayAndGoTogether()
    {
        var exports = new ArchiveEntryExports(new Lazy<string>(_root), maxFiles: 2, maxBytes: 100);
        async Task<ArchiveEntryExport> MakeAsync(Func<string, bool>? readable = null) => await exports.CreateAsync(Plan, Reader(readable), default);
        var unused = await MakeAsync();
        Assert.Equal(["c.txt", "docs"], unused.Items.Select(Path.GetFileName).Order());
        Assert.All(unused.Items, item => Assert.Equal(unused.Path, Path.GetDirectoryName(item)));
        Assert.Equal((6, 0, true), (unused.Length, unused.Missing, unused.Exists));
        unused.Dispose();
        Assert.False(Directory.Exists(unused.Path));

        var first = await MakeAsync(path => path != "c.txt");
        Assert.Equal((1, 1), (first.Items.Count, first.Missing));
        first.HandOver();
        first.Dispose();
        // One place each, however many files they hold.
        var second = await MakeAsync();
        second.HandOver();
        Assert.True(first.Exists);
        var third = await MakeAsync();
        third.HandOver();
        Assert.False(Directory.Exists(first.Path));
        Assert.True(second.Exists);

        // The next run finds them as they are.
        var next = new ArchiveEntryExports(new Lazy<string>(_root), maxFiles: 1, maxBytes: 100);
        next.CleanUp();
        Assert.Single(Directory.GetDirectories(_root));
        string last = Directory.GetDirectories(_root)[0];
        Directory.SetLastWriteTimeUtc(last, DateTime.UtcNow.AddDays(-2));
        next.CleanUp();
        Assert.Empty(Directory.GetDirectories(_root));

        await Assert.ThrowsAsync<InvalidDataException>(() => MakeAsync(_ => false));
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task CleaningUpDoesNotFollowALink()
    {
        string batch = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(batch, "a"), "a");
        File.WriteAllText(Path.Combine(_target, "mine.txt"), "mine");
        using (var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", ["/c", "mklink", "/J", Path.Combine(batch, "link"), _target])
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!)
            await link.WaitForExitAsync();
        Assert.True(Directory.Exists(Path.Combine(batch, "link")));
        await TemporaryEntryCleanup.DeleteAsync(batch);
        Assert.False(Directory.Exists(batch));
        Assert.Equal(["mine.txt"], Left(_target));
    }

    [Fact]
    public async Task OfferOfSeveralEntriesGivesAllOfThem()
    {
        var session = new PreviewSession();
        session.Begin("a.zip", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("a.zip");
        var exports = new ArchiveEntryExports(new Lazy<string>(_root));
        using var shared = new SharedArchiveExport(() => exports.CreateAsync(Plan, Reader(path => path != "docs/a.txt"), default));
        var offer = FileTransferOffer.CaptureEntries(session, false, ["docs/", "c.txt"], shared.GetAsync)!;
        Assert.True(offer is { FromArchive: true, Many: true, Missing: 0 });
        Assert.True(FileTransferOffer.CaptureEntries(session, false, ["docs/"], shared.GetAsync)!.Many);
        Assert.False(FileTransferOffer.CaptureEntries(session, false, ["c.txt"], shared.GetAsync)!.Many);
        string[] files = (await offer.ResolveAsync((file, _) => Task.FromResult(file), default))!;
        Assert.Equal(["c.txt", "docs"], files.Select(Path.GetFileName).Order());
        Assert.Equal(1, offer.Missing);
        offer.HandOver();
        shared.Dispose();
        Assert.All(files, file => Assert.True(Path.Exists(file)));
    }
}
