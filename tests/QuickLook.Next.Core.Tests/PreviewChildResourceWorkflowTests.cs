using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewChildResourceWorkflowTests
{
    [Theory]
    [InlineData("", "archive", false, "parser-1", "parser-1")]
    [InlineData(null, "ebook", false, "parser-2", "parser-2")]
    [InlineData("", "archive", true, "parser-1", null)]
    [InlineData(@"C:\drop\bundle.zip", "archive", false, "parser-1", null)]
    [InlineData("", "folder", false, "parser-1", null)]
    public void ResolveArchiveParentRequestIdTargetsOnlyNonCloudDirectArchiveOrEbookListings(
        string? rootPath,
        string probeKind,
        bool wasCloudPlaceholder,
        string parserRequestId,
        string? expected)
    {
        var listing = new PreviewListing("archive", rootPath ?? "", "archive");

        string? actual = PreviewChildResourceWorkflow.ResolveArchiveParentRequestId(
            listing,
            probeKind,
            wasCloudPlaceholder,
            parserRequestId);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task LoadOfficeImageAsyncValidatesArgumentsDiscardsStaleSwitchAndHandlesErrors()
    {
        var session = new PreviewSession();
        session.SetRequestId("office-1");
        int hostStarts = 0;
        Exception? loggedError = null;

        Assert.Null(await PreviewChildResourceWorkflow.LoadOfficeImageAsync<string>(
            session,
            "office-1",
            "img-1",
            0,
            100,
            _ => { hostStarts++; return Task.CompletedTask; },
            (_, _, _, _, _) => Task.FromResult<string?>("ok"),
            ex => loggedError = ex,
            CancellationToken.None));

        Assert.Null(await PreviewChildResourceWorkflow.LoadOfficeImageAsync<string>(
            session,
            "office-1",
            "img-1",
            NativeAbi.MaxOfficeImageDimension + 1,
            100,
            _ => { hostStarts++; return Task.CompletedTask; },
            (_, _, _, _, _) => Task.FromResult<string?>("ok"),
            ex => loggedError = ex,
            CancellationToken.None));

        Assert.Equal(0, hostStarts);

        // Request changes while ParserHost starts -> extraction is skipped.
        bool extracted = false;
        Assert.Null(await PreviewChildResourceWorkflow.LoadOfficeImageAsync<string>(
            session,
            "office-1",
            "img-1",
            100,
            100,
            _ =>
            {
                session.SetRequestId("office-2");
                return Task.CompletedTask;
            },
            (_, _, _, _, _) => { extracted = true; return Task.FromResult<string?>("ok"); },
            ex => loggedError = ex,
            CancellationToken.None));
        Assert.False(extracted);

        // Exceptions are forwarded without throwing.
        Assert.Null(await PreviewChildResourceWorkflow.LoadOfficeImageAsync<string>(
            session,
            "office-2",
            "img-1",
            100,
            100,
            _ => Task.CompletedTask,
            (_, _, _, _, _) => Task.FromException<string?>(new IOException("pipe broken")),
            ex => loggedError = ex,
            CancellationToken.None));
        Assert.IsType<IOException>(loggedError);
    }

    [Fact]
    public async Task LoadOfficePagesAsyncDiscardsStaleSwitchesAndHandlesErrors()
    {
        var session = new PreviewSession();
        session.SetRequestId("office-1");
        var pages = new OfficeLayout("document");
        int hostStarts = 0;
        int requests = 0;
        Exception? loggedError = null;
        Task<OfficeLayout?> Load(
            string parent,
            int firstPage,
            Func<Task>? startHost = null,
            Func<Task<OfficeLayout?>>? answer = null,
            CancellationToken token = default)
            => PreviewChildResourceWorkflow.LoadOfficePagesAsync(
                session,
                parent,
                firstPage,
                16,
                _ => { hostStarts++; return startHost?.Invoke() ?? Task.CompletedTask; },
                (_, _, _, _) => { requests++; return answer?.Invoke() ?? Task.FromResult<OfficeLayout?>(pages); },
                ex => loggedError = ex,
                token);

        Assert.Null(await Load("office-1", firstPage: 0));
        Assert.Null(await Load("office-0", firstPage: 1));
        Assert.Equal(0, hostStarts);
        Assert.Same(pages, await Load("office-1", firstPage: 17));
        Assert.Equal(1, requests);

        // Another file opens while the host starts, and while it lays the pages out.
        Assert.Null(await Load("office-1", 17, startHost: () => { session.SetRequestId("office-2"); return Task.CompletedTask; }));
        Assert.Equal(1, requests);
        Assert.Null(await Load("office-2", 17, answer: () => { session.SetRequestId("office-3"); return Task.FromResult<OfficeLayout?>(pages); }));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Null(await Load("office-3", 17, token: cancelled.Token));
        Assert.Null(loggedError);
        Assert.Null(await Load("office-3", 17, answer: () => Task.FromException<OfficeLayout?>(new IOException("pipe broken"))));
        Assert.IsType<IOException>(loggedError);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExtractionFailureOnlyReportsForTheCurrentArchive(bool throws, bool switched)
    {
        var session = new PreviewSession();
        session.CommitPath(session.Begin("pack.zip", PreviewNavigationSource.ExplorerOpen).Path);
        session.SetRequestId("arch");
        int failures = 0;
        await PreviewChildResourceWorkflow.OpenListingItemAsync<FakeHandoff>(
            session, "archive", false, "arch", new PreviewListing("pack.zip", "", "archive"),
            null, "entry.txt", () => Task.CompletedTask,
            (_, _, _, _) =>
            {
                if (switched)
                    session.Begin("next.png", PreviewNavigationSource.ExplorerSwitch);
                if (throws)
                    throw new IOException();
                return Task.FromResult<FakeHandoff?>(null);
            },
            h => h.Path, _ => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
            () => failures++);
        Assert.Equal(switched ? 0 : 1, failures);
    }

    [Fact]
    public async Task OpenListingItemAsyncReleasesStaleArchiveHandoffWhenSessionSwitches()
    {
        var session = new PreviewSession();
        session.CommitPath(session.Begin(@"C:\archives\pack.zip", PreviewNavigationSource.ExplorerOpen).Path);
        session.SetRequestId("arch-1");
        var listing = new PreviewListing("pack.zip", "", "archive");

        var released = new List<string>();
        var previewed = new List<string>();
        string? capturedParentId = null;

        await PreviewChildResourceWorkflow.OpenListingItemAsync<FakeHandoff>(
            session,
            "archive",
            wasCloudPlaceholder: false,
            parserRequestId: "arch-1",
            listing,
            rowNativePath: null,
            rowPath: "docs/readme.txt",
            ensureParserHost: () => Task.CompletedTask,
            extractArchiveEntry: (_, _, parentId, _) =>
            {
                capturedParentId = parentId;
                session.Begin(@"C:\archives\other.zip", PreviewNavigationSource.ExplorerSwitch);
                return Task.FromResult<FakeHandoff?>(new FakeHandoff(@"C:\temp\readme.txt"));
            },
            getHandoffPath: h => h.Path,
            releaseArchiveEntry: h =>
            {
                released.Add(h.Path);
                return Task.CompletedTask;
            },
            previewPath: (path, _) =>
            {
                previewed.Add(path);
                return Task.CompletedTask;
            });

        Assert.Equal("arch-1", capturedParentId);
        Assert.Equal([@"C:\temp\readme.txt"], released);
        Assert.Empty(previewed);
    }

    [Fact]
    public async Task OpenListingItemAsyncPreviewsExtractedHandoffAndDirectNativePathWhenCurrent()
    {
        var session = new PreviewSession();
        session.CommitPath(session.Begin(@"C:\archives\pack.zip", PreviewNavigationSource.ExplorerOpen).Path);
        session.SetRequestId("arch-1");
        var listing = new PreviewListing("pack.zip", "", "archive");

        var released = new List<string>();
        var previewed = new List<(string Path, FakeHandoff? Handoff)>();

        await PreviewChildResourceWorkflow.OpenListingItemAsync<FakeHandoff>(
            session,
            "archive",
            wasCloudPlaceholder: false,
            parserRequestId: "arch-1",
            listing,
            rowNativePath: null,
            rowPath: "docs/readme.txt",
            ensureParserHost: () => Task.CompletedTask,
            extractArchiveEntry: (_, _, _, _) => Task.FromResult<FakeHandoff?>(new FakeHandoff(@"C:\temp\readme.txt")),
            getHandoffPath: h => h.Path,
            releaseArchiveEntry: h => { released.Add(h.Path); return Task.CompletedTask; },
            previewPath: (path, handoff) => { previewed.Add((path, handoff)); return Task.CompletedTask; });

        Assert.Empty(released);
        Assert.Single(previewed);
        Assert.Equal(@"C:\temp\readme.txt", previewed[0].Path);
        Assert.NotNull(previewed[0].Handoff);

        // Direct native path skips archive extraction.
        bool extractorCalled = false;
        await PreviewChildResourceWorkflow.OpenListingItemAsync<FakeHandoff>(
            session,
            "folder",
            wasCloudPlaceholder: false,
            parserRequestId: null,
            new PreviewListing("folder", @"C:\folder", "folder"),
            rowNativePath: @"C:\folder\child.txt",
            rowPath: "child.txt",
            ensureParserHost: () => Task.CompletedTask,
            extractArchiveEntry: (_, _, _, _) => { extractorCalled = true; return Task.FromResult<FakeHandoff?>(null); },
            getHandoffPath: h => h.Path,
            releaseArchiveEntry: _ => Task.CompletedTask,
            previewPath: (path, handoff) => { previewed.Add((path, handoff)); return Task.CompletedTask; });

        Assert.False(extractorCalled);
        Assert.Equal(2, previewed.Count);
        Assert.Equal(@"C:\folder\child.txt", previewed[1].Path);
        Assert.Null(previewed[1].Handoff);
    }

    private sealed record FakeHandoff(string Path);
}
