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
