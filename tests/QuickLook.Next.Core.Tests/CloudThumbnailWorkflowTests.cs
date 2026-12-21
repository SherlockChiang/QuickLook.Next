using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class CloudThumbnailWorkflowTests
{
    private readonly PreviewCoordinator _coordinator = new();
    private static readonly NativeRasterImage Pixel = new([1, 2, 3, 255], 1, 1);

    [Theory]
    [InlineData("photo.png", true)]
    [InlineData("photo.GIF", false)]
    public async Task Current_thumbnail_attaches_before_reveal_and_skips_waveform_for_gif(string path, bool expectWaveform)
    {
        var session = Begin(path);
        var events = new List<string>();
        PreviewReady? attached = null;
        ImageWaveform? result = null;
        var workflow = new CloudThumbnailWorkflow(_coordinator.Session,
            (snapshot, id) =>
            {
                events.Add($"fetch:{snapshot.Path}:{id}");
                return Task.FromResult<NativeRasterImage?>(Pixel);
            },
            (ready, image) =>
            {
                events.Add("attach");
                attached = ready;
                return image == Pixel;
            },
            (ready, waveform) =>
            {
                events.Add($"reveal:{ready.RequestId}");
                result = waveform;
            });

        Assert.True(await workflow.TryShowAsync(session, "raster"));
        Assert.Equal([$"fetch:{path}:raster", "attach", "reveal:raster"], events);
        Assert.Equal(new PreviewReady("raster", "thumbnail", path, 1, 1), attached);
        if (expectWaveform)
            Assert.True(ImageWaveformBuilder.IsValid(result));
        else
            Assert.Null(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_broker_completion_cannot_attach_after_close_or_request_change(bool close)
    {
        var session = Begin();
        var fetch = new TaskCompletionSource<NativeRasterImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        var workflow = new CloudThumbnailWorkflow(_coordinator.Session, (_, _) => fetch.Task,
            (_, _) => ++writes > 0, (_, _) => writes++);

        Task<bool> pending = workflow.TryShowAsync(session, "raster");
        Assert.False(pending.IsCompleted);
        if (close)
            await _coordinator.ClosePreviewAsync(() => { }, () => { });
        else
            _coordinator.Session.SetRequestId("replacement");
        fetch.SetResult(Pixel);

        Assert.False(await pending);
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_waveform_cannot_reveal_after_same_path_reopen_or_request_change(bool reopen)
    {
        var session = Begin();
        var waveform = new TaskCompletionSource<ImageWaveform>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool attached = false;
        bool revealed = false;
        var workflow = new CloudThumbnailWorkflow(_coordinator.Session,
            (_, _) => Task.FromResult<NativeRasterImage?>(Pixel),
            (_, _) => attached = true, (_, _) => revealed = true,
            (_, _) => waveform.Task);

        Task<bool> pending = workflow.TryShowAsync(session, "raster");
        Assert.True(attached);
        Assert.False(pending.IsCompleted);
        if (reopen)
        {
            await _coordinator.CloseCurrentAsync();
            Begin();
        }
        else
            _coordinator.Session.SetRequestId("replacement");
        waveform.SetResult(new ImageWaveform(1, 1, []));

        Assert.False(await pending);
        Assert.False(revealed);
    }

    [Fact]
    public async Task Missing_invalid_or_failed_thumbnail_keeps_original_error_and_cancellation_propagates()
    {
        var session = Begin();
        int attachments = 0;
        bool revealed = false;
        Task<bool> Run(Task<NativeRasterImage?> response)
            => new CloudThumbnailWorkflow(_coordinator.Session, (_, _) => response,
                (_, _) => { attachments++; return false; }, (_, _) => revealed = true)
                .TryShowAsync(session, "raster");

        Assert.False(await Run(Task.FromResult<NativeRasterImage?>(null)));
        Assert.False(await Run(Task.FromException<NativeRasterImage?>(new TimeoutException())));
        Assert.False(await Run(Task.FromResult<NativeRasterImage?>(Pixel)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Run(Task.FromCanceled<NativeRasterImage?>(new CancellationToken(true))));
        Assert.Equal(1, attachments);
        Assert.False(revealed);
    }

    private PreviewSessionSnapshot Begin(string path = "photo.png")
    {
        var session = _coordinator.Session.Begin(path, PreviewNavigationSource.ExplorerOpen);
        _coordinator.Session.CommitPath(path);
        _coordinator.RegisterRaster("raster", _ => Task.CompletedTask);
        return session;
    }
}
