using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class FileTransferOfferTests
{
    private static PreviewSession Ready()
    {
        var session = new PreviewSession();
        session.SetSelection(["a.jpg", "b.pdf"]);
        session.Begin("a.jpg", PreviewNavigationSource.ExplorerOpen);
        session.CommitPath("a.jpg");
        return session;
    }

    [Fact]
    public void Original_and_tile_are_distinct_and_unavailable_entries_are_rejected()
    {
        var session = Ready();
        Assert.Equal(["a.jpg"], FileTransferOffer.Capture(session, false)!.Paths);
        Assert.Equal(["b.pdf"], FileTransferOffer.Capture(session, false, "b.pdf")!.Paths);
        Assert.Null(FileTransferOffer.Capture(session, false, "removed.pdf"));
        Assert.Null(FileTransferOffer.Capture(session, true));
        session.Begin("b.pdf", PreviewNavigationSource.WindowNavigation);
        Assert.Null(FileTransferOffer.Capture(session, false));
    }

    [Fact]
    public async Task Replacing_selection_or_reopening_same_path_invalidates_preparation()
    {
        var session = Ready();
        var offer = FileTransferOffer.Capture(session, false)!;
        Assert.Null(await offer.ResolveAsync((path, _) =>
        {
            session.SetSelection(["a.jpg", "c.pdf"]);
            return Task.FromResult(path);
        }, default));
        offer = FileTransferOffer.Capture(session, false)!;
        session.Begin("a.jpg", PreviewNavigationSource.ExplorerSwitch);
        session.CommitPath("a.jpg");
        Assert.False(offer.Current);
        Assert.True(offer.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task No_payload_after_cancellation_even_if_provider_completes()
    {
        using var stop = new CancellationTokenSource();
        var offer = FileTransferOffer.Capture(Ready(), false)!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => offer.ResolveAsync((path, _) =>
        {
            stop.Cancel();
            return Task.FromResult(path);
        }, stop.Token));
    }

    [Fact]
    public async Task Group_share_is_ordered_and_never_silently_shares_a_subset()
    {
        var session = Ready();
        var group = FileTransferOffer.Capture(session, false, group: true)!;
        Assert.Equal(session.Selection, await group.ResolveAsync((path, _) => Task.FromResult(path), default));
        await Assert.ThrowsAsync<IOException>(() => group.ResolveAsync((path, _) =>
            path == "b.pdf" ? throw new IOException() : Task.FromResult(path), default));
        foreach (var coverage in new[] { SelectionCoverage.Partial, SelectionCoverage.SameName, SelectionCoverage.OneOf })
        {
            session.SetSelection(["a.jpg", "b.pdf"], coverage);
            Assert.Null(FileTransferOffer.Capture(session, false, group: true));
            Assert.NotNull(FileTransferOffer.Capture(session, false));
        }
        Assert.False(group.Current);
    }

    [Fact]
    public async Task Group_lookup_stops_at_selection_change()
    {
        var session = Ready();
        var group = FileTransferOffer.Capture(session, false, group: true)!;
        int count = 0;
        Assert.Null(await group.ResolveAsync((path, _) =>
        {
            count++;
            session.SetSelection(["a.jpg", "c.jpg"]);
            return Task.FromResult(path);
        }, default));
        Assert.Equal(1, count);
    }

    [Fact]
    public void Vertical_drag_exports_once_without_scrolling_or_clicking()
    {
        var drag = new FilmstripDrag();
        drag.Begin(1, 20, 400, 80);
        Assert.False(drag.TryExport(2, 21, 100));
        Assert.False(drag.TryExport(1, 21, 85));
        Assert.True(drag.TryExport(1, 23, 71));
        Assert.Null(drag.Move(1, 45));
        Assert.False(drag.TryExport(1, 23, 70));
        Assert.True(drag.ConsumeClick());
        Assert.False(drag.ConsumeClick());
        drag.Begin(2, 20, 400, 80);
        Assert.False(drag.TryExport(2, 33, 89));
        Assert.Equal(387, drag.Move(2, 33));
        Assert.False(drag.TryExport(2, 34, 120));
    }
}
