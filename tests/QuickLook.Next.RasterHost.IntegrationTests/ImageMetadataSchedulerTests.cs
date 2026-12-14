using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class ImageMetadataSchedulerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseOrShutdownWaitsForReaderAndDropsLateResults(bool shutdown)
    {
        var started = new TaskCompletionSource<RetainedRasterSourceLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new List<ControlMessage>();
        var scheduler = new ImageMetadataScheduler(
            (message, _) =>
            {
                messages.Add(message);
                return Task.CompletedTask;
            },
            async (lease, _) =>
            {
                started.SetResult(lease);
                await finish.Task;
                return new NativeImageMetadataResult(0, new ImageMetadata());
            });
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
            using var parent = new RasterPreviewSession(pinned.Handle, pinned.Length, "a.jpg", RetainedRasterOperations.Metadata);
            var open = new PreviewImageMetadataOpen("child", "parent");
            await scheduler.OpenAsync(open, parent);
            var lease = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await scheduler.OpenAsync(open, parent);
            Assert.IsType<PreviewError>(Assert.Single(messages));
            parent.Dispose();
            Assert.Equal(3, RandomAccess.GetLength(lease.Handle));
            Task closing = shutdown ? scheduler.CancelAndDrainAsync() : scheduler.CloseAsync(open.RequestId);
            Assert.False(closing.IsCompleted);
            finish.SetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(lease.Handle.IsClosed);
            Assert.Single(messages);
            await scheduler.CancelAndDrainAsync();
        }
        finally
        {
            finish.TrySetResult();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MissingParentCannotStartAReader()
    {
        ControlMessage? response = null;
        bool read = false;
        var scheduler = new ImageMetadataScheduler(
            (message, _) =>
            {
                response = message;
                return Task.CompletedTask;
            },
            (_, _) =>
            {
                read = true;
                return Task.FromResult(default(NativeImageMetadataResult));
            });
        await scheduler.OpenAsync(new PreviewImageMetadataOpen("child", "missing"), null);
        await scheduler.CancelAndDrainAsync();
        Assert.Equal("child", Assert.IsType<PreviewError>(response).RequestId);
        Assert.False(read);
    }
}
