using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class FileTileLoaderTests
{
    private static readonly NativeRasterImage Stored = new(new byte[4], 1, 1);
    private static readonly NativeRasterImage Made = new(new byte[4], 1, 1);
    private static readonly NativeRasterImage Frame = new(new byte[4], 1, 1);

    private readonly List<string> _calls = [];
    private readonly FileTileLoader<object> _loader;
    private NativeRasterImage? _stored = Stored;
    private Func<int, NeighborThumbnail?> _make = edge => new(edge > 0 ? Made : null, 40, 30);
    private bool _hostStarts = true;

    public FileTileLoaderTests()
        => _loader = new FileTileLoader<object>(
            (path, size, _) => { Note($"stored {size}"); return Task.FromResult<NativeRasterImage?>(_stored); },
            _ => { Note("start"); return _hostStarts ? Task.CompletedTask : Task.FromException(new IOException()); },
            (file, edge, _) => { Note($"make {edge}"); return Task.FromResult<NeighborThumbnail?>(_make(edge)); },
            (path, _) => { Note("frame"); return path.Contains("bad") ? Task.FromException<NativeRasterImage>(new IOException()) : Task.FromResult(Frame); },
            image => image);

    private void Note(string call) => _calls.Add(call);

    [Fact]
    public async Task StoredPictureOfAnImageIsMeasuredOnce()
    {
        var file = Snapshot("a.jpg");
        Assert.Same(Stored, (await _loader.LoadAsync(file, default))!.Picture);
        Assert.Equal(["stored 256"], _calls);
        Assert.Equal((40, 30), await _loader.MeasureAsync(file, default));
        Assert.Equal((40, 30), await _loader.MeasureAsync(file, default));
        Assert.Equal(new FileTile<object>(Stored, 40, 30), await _loader.LoadAsync(file, default));
        Assert.Equal(["stored 256", "start", "make 0"], _calls);
    }

    [Fact]
    public async Task MissingPictureOfAnImageBringsItsSize()
    {
        _stored = null;
        var file = Snapshot("a.png");
        Assert.Equal(new FileTile<object>(Made, 40, 30), await _loader.LoadAsync(file, default));
        Assert.Equal((40, 30), await _loader.MeasureAsync(file, default));
        Assert.Equal(["stored 256", "start", "make 256"], _calls);
        // An edited file is another one.
        await _loader.LoadAsync(file with { ModifiedTicks = 2 }, default);
        Assert.Equal(6, _calls.Count);
    }

    [Fact]
    public async Task PdfShowsItsFirstPageInsteadOfTheIconOfItsProgram()
    {
        _make = _ => new(Made);
        Assert.Same(Made, (await _loader.LoadAsync(Snapshot("a.pdf"), default))!.Picture);
        Assert.Equal(["start", "make 256"], _calls);
        Assert.Null(await _loader.MeasureAsync(Snapshot("a.pdf"), default));
        _make = _ => null;
        Assert.Same(Stored, (await _loader.LoadAsync(Snapshot("locked.pdf"), default))!.Picture);
    }

    [Fact]
    public async Task VideoFrameIsReadOnlyIfWindowsHasNone()
    {
        Assert.Same(Stored, (await _loader.LoadAsync(Snapshot("a.mp4"), default))!.Picture);
        _stored = null;
        Assert.Same(Frame, (await _loader.LoadAsync(Snapshot("b.mp4"), default))!.Picture);
        Assert.Null(await _loader.LoadAsync(Snapshot("bad.mp4"), default));
        Assert.DoesNotContain("start", _calls);
    }

    [Fact]
    public async Task OtherFilesNeverStartTheHost()
    {
        Assert.Same(Stored, (await _loader.LoadAsync(Snapshot("a.docx"), default))!.Picture);
        _stored = null;
        Assert.Null(await _loader.LoadAsync(Snapshot("b.txt"), default));
        Assert.Null(await _loader.MeasureAsync(Snapshot("b.txt"), default));
        Assert.Null(await _loader.LoadAsync(Snapshot("a.jpg") with { IsLocal = false }, default));
        Assert.Equal(["stored 256", "stored 256"], _calls);
    }

    [Fact]
    public async Task HostThatDoesNotStartIsNotTriedForEveryTile()
    {
        _stored = null;
        _hostStarts = false;
        Assert.Null(await _loader.LoadAsync(Snapshot("a.jpg"), default));
        Assert.Null(await _loader.LoadAsync(Snapshot("b.jpg"), default));
        Assert.Single(_calls, "start");
        Assert.DoesNotContain("make 256", _calls);
    }

    [Theory]
    [InlineData("a.jpg", true)]
    [InlineData("a.PDF", true)]
    [InlineData("a.mkv", true)]
    [InlineData("a.docx", false)]
    [InlineData("a.mp3", false)]
    [InlineData("folder", false)]
    public void PicturesBelongToImagesPagesAndVideos(string name, bool expected)
        => Assert.Equal(expected, FileTiles.HasPicture(name));

    private static ThumbnailFileSnapshot Snapshot(string name) => new(@"C:\files\" + name, 1, 9, IsLocal: true);
}
