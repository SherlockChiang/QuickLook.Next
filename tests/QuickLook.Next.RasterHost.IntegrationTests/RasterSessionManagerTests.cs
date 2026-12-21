using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class RasterSessionManagerTests
{
    private static RasterOpen NewOpen() =>
        new("preview", "image.jpg", new FileProbe("image.jpg", ".jpg", []) { Kind = "image" }, 1, 1, false);

    [Fact]
    public void ReusedRequestIdCannotLetOldWorkerActivateOrFinishReplacement()
    {
        var sessions = new RasterSessionManager();
        var old = NewOpen();
        var next = old with { };
        var first = sessions.Begin(old, needsAdoption: true);
        Assert.Null(sessions.ActiveOpen);
        var second = sessions.Begin(next, needsAdoption: true);
        Assert.True(first.IsCancellationRequested);
        Assert.False(sessions.TryActivate(old));
        Assert.True(sessions.TryActivate(next));
        Assert.False(sessions.TryActivate(next));
        sessions.ReleaseSource(old);
        sessions.FinishOpen(old);
        Assert.Same(next, sessions.ActiveOpen);
        Assert.False(sessions.Close("unrelated"));
        Assert.False(second.IsCancellationRequested);
        Assert.True(sessions.Close(next.RequestId));
        Assert.True(second.IsCancellationRequested);
        Assert.Null(sessions.ActiveRequestId);
        Assert.False(sessions.Close(next.RequestId));
    }

    [Fact]
    public void SupersedingRetainedSourceCancelsRefreshButPreservesWorkerLease()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            var sessions = new RasterSessionManager();
            var open = NewOpen();
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
            using var source = new RasterPreviewSession(pinned.Handle, pinned.Length, open.Path, RetainedRasterOperations.StaticImage);
            sessions.Begin(open, needsAdoption: true);
            Assert.True(sessions.TryActivate(open, source));
            sessions.FinishOpen(open);
            Assert.Same(source, sessions.SourceFor(open.RequestId));
            using var refresh = source.TryBeginRefresh(1);
            Assert.NotNull(refresh);
            var next = open with { RequestId = "other" };
            sessions.Begin(next, needsAdoption: false);
            Assert.Same(next, sessions.ActiveOpen);
            Assert.Null(sessions.SourceFor(open.RequestId));
            Assert.True(source.Handle.IsClosed);
            Assert.True(refresh.Token.IsCancellationRequested);
            Assert.Equal(3, RandomAccess.GetLength(refresh.Source.Handle));
            Assert.True(sessions.Close(next.RequestId));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void CloseBeforeAdoptionRejectsLateActivation()
    {
        var sessions = new RasterSessionManager();
        var open = NewOpen();
        var token = sessions.Begin(open, needsAdoption: true);
        Assert.True(sessions.Close(open.RequestId));
        Assert.True(token.IsCancellationRequested);
        Assert.False(sessions.TryActivate(open));
        Assert.Null(sessions.ActiveOpen);
    }
}
