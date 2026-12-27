using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class RasterActivePreviewTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"quicklook-next-active-{Guid.NewGuid():N}.png");
    private readonly RasterActivePreview _active = new();

    public RasterActivePreviewTests() => File.WriteAllBytes(_path, [1, 2, 3]);

    public void Dispose()
    {
        _active.Clear();
        File.Delete(_path);
    }

    [Fact]
    public void Shown_image_goes_to_a_new_host_once_as_the_same_file()
    {
        SafeFileHandle source = Begin("image");
        _active.MarkShown("other");
        Assert.Null(_active.HandOver(_ => throw new InvalidOperationException("Not on screen yet.")));
        _active.MarkShown("image");

        // A host that ends before it has the file does not use up the only handover.
        Assert.Throws<IOException>(() => _active.HandOver(_ => throw new IOException("Host ended")));
        PreviewOpenHandle open = Assert.IsType<PreviewOpenHandle>(_active.HandOver(handle =>
        {
            Assert.Same(source, handle);
            return 77;
        }));
        Assert.Equal(("image", 77L, 3L, _path, 800u), (open.RequestId, open.SourceHandle, open.SourceLength, open.LogicalPath, open.TargetWidth));
        Assert.True(open.RetainOnly);
        Assert.True(Assert.IsType<PreviewOpenHandle>(ProtocolJson.Deserialize(ProtocolJson.Serialize(open))).RetainOnly);

        // This image may be what ends every host that gets it.
        Assert.Null(_active.HandOver(_ => throw new InvalidOperationException("Handed over twice.")));
        Assert.Equal(("image", _path), _active.Current);
        _active.End("image");
        Assert.True(source.IsClosed);
    }

    [Fact]
    public void Document_is_opened_again_and_survives_pages_that_take_too_long()
    {
        Begin("pdf", "pdf");
        _active.MarkShown("pdf");
        for (int page = 0; page < 8; page++)
        {
            PreviewOpenHandle open = Assert.IsType<PreviewOpenHandle>(_active.HandOver(_ => 77));
            Assert.False(open.RetainOnly);
            Assert.Null(_active.HandOver(_ => throw new InvalidOperationException("Handed over twice.")));
            _active.OnPageGivenUp("other");
            Assert.Null(_active.HandOver(_ => throw new InvalidOperationException("Not this document.")));
            _active.OnPageGivenUp("pdf");
        }
        Assert.NotNull(_active.HandOver(_ => 77));
        _active.OnPageGivenUp("pdf");
        Assert.Null(_active.HandOver(_ => throw new InvalidOperationException("Endless restarts.")));

        // Another preview starts with its own handover.
        Begin("image");
        _active.MarkShown("image");
        Assert.NotNull(_active.HandOver(_ => 77));
    }

    [Fact]
    public void Requests_wait_until_the_new_host_has_the_preview()
    {
        _active.OnHostStarting();
        Assert.True(_active.IsServed("pdf")); // Started for the first preview.
        Begin("pdf", "pdf");
        Assert.True(_active.IsServed("pdf"));
        Assert.False(_active.OnHostReady("pdf")); // The answer to the first open.

        _active.OnHostStarting();
        Assert.False(_active.IsServed("pdf"));
        Assert.True(_active.IsServed("other"));
        Assert.False(_active.OnHostReady("other"));
        Assert.True(_active.OnHostReady("pdf"));
        Assert.True(_active.IsServed("pdf"));
        Assert.False(_active.OnHostReady("pdf")); // Untrusted hosts may repeat themselves.

        _active.OnHostStarting();
        Begin("next");
        Assert.True(_active.IsServed("next"));
        _active.OnHostStarting();
        _active.End("next");
        Assert.True(_active.IsServed("next"));
        Assert.False(_active.OnHostReady("next"));
    }

    [Fact]
    public void File_is_released_when_the_preview_ends_or_is_replaced()
    {
        SafeFileHandle first = Begin("first");
        _active.End("other");
        Assert.False(first.IsClosed);
        SafeFileHandle second = Begin("second");
        Assert.True(first.IsClosed);
        _active.End("first"); // Late close of the replaced preview.
        Assert.False(second.IsClosed);
        _active.MarkShown("second");
        _active.End("second");
        Assert.True(second.IsClosed);
        Assert.Equal((null, null), _active.Current);
        Assert.Null(_active.HandOver(_ => throw new InvalidOperationException("Closed.")));

        SafeFileHandle third = Begin("third");
        _active.MarkShown("third");
        // A path-based compatibility preview is known, but never handed over by its path.
        _active.Begin("path", _path);
        Assert.True(third.IsClosed);
        _active.MarkShown("path");
        Assert.Null(_active.HandOver(_ => throw new InvalidOperationException("No exact file.")));
        Assert.Equal(("path", _path), _active.Current);
        File.Delete(_path);
    }

    private SafeFileHandle Begin(string requestId, string kind = "image")
    {
        (SafeFileHandle pinned, long length) = WindowsHandleTransfer.OpenPinnedReadOnlyFile(_path);
        SafeFileHandle source = WindowsHandleTransfer.ShareFile(pinned);
        pinned.Dispose();
        Assert.Equal(length, RandomAccess.GetLength(source));
        var probe = new FileProbe(_path, ".png", []) { Kind = kind, Size = length };
        _active.Begin(new PreviewOpenHandle(requestId, 1, length, _path, probe) { TargetWidth = 800, TargetHeight = 600 }, source);
        return source;
    }
}
