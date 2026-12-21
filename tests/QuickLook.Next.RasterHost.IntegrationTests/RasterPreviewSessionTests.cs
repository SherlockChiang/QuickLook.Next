using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class RasterPreviewSessionTests
{
    [Fact]
    public void OnlyTheNewestRefreshCanBeCanceledByGeneration()
    {
        WithSession(session =>
        {
            using var first = session.TryBeginRefresh(1);
            Assert.NotNull(first);
            Assert.Null(session.TryBeginRefresh(1));
            Assert.False(first.Token.IsCancellationRequested);
            using var second = session.TryBeginRefresh(3);
            Assert.NotNull(second);
            Assert.True(first.Token.IsCancellationRequested);
            first.Dispose();
            session.CancelRefresh(1);
            Assert.Null(session.TryBeginRefresh(2));
            Assert.False(second.Token.IsCancellationRequested);
            session.CancelRefresh(3);
            Assert.True(second.Token.IsCancellationRequested);
            second.Dispose();
            Assert.Null(session.TryBeginRefresh(3));
        });
    }

    [Fact]
    public void ClosingSessionCancelsDecodeButWorkerKeepsItsOwnFileHandle()
    {
        WithSession(session =>
        {
            using var refresh = session.TryBeginRefresh(1);
            Assert.NotNull(refresh);
            session.Dispose();
            Assert.True(session.Handle.IsClosed);
            Assert.True(refresh.Token.IsCancellationRequested);
            Assert.Null(session.TryBeginRefresh(2));
            Assert.False(session.TryAcquire(RetainedRasterOperations.Metadata, out _));
            Assert.Equal(3, RandomAccess.GetLength(refresh.Source.Handle));
            refresh.Dispose();
            Assert.True(refresh.Source.Handle.IsClosed);
        });
    }

    private static void WithSession(Action<RasterPreviewSession> check)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
            using var session = new RasterPreviewSession(
                pinned.Handle, pinned.Length, "image.png",
                RetainedRasterOperations.StaticImage | RetainedRasterOperations.Metadata);
            check(session);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
