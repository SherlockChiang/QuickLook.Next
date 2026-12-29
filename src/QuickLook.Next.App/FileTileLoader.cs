using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>What a file grid shows of one file. The size belongs to an image and is zero until it is known.</summary>
internal sealed record FileTile<TPicture>(TPicture Picture, int Width = 0, int Height = 0) where TPicture : class;

internal static class FileTiles
{
    public const int Edge = PreviewImageThumbnail.TileEdge;

    /// <summary>Whether a file of this name can have a picture of its own content.</summary>
    public static bool HasPicture(string name) => KindOf(name) is "image" or "pdf" or "video";

    public static string KindOf(string name)
        => ShellNavigationController.IsImagePath(name) ? "image" : FallbackFileProbe.KindFromName(name);
}

/// <summary>
/// UI dispatcher only. Pictures for the file grids: what Windows has stored, otherwise the image itself, a
/// frame of a video or the first page of a PDF. A grid asks for the files in view and cancels the others.
/// </summary>
internal sealed class FileTileLoader<TPicture>(
    Func<string, int, CancellationToken, Task<NativeRasterImage?>> loadStored,
    Func<CancellationToken, Task> startHost,
    Func<ThumbnailFileSnapshot, int, CancellationToken, Task<NeighborThumbnail?>> make,
    Func<string, CancellationToken, Task<NativeRasterImage>> readVideo,
    Func<NativeRasterImage, TPicture?> createPicture) where TPicture : class
{
    private const int MaxTiles = 128; // At most 32 MiB of pictures beside those in view.
    private static readonly TimeSpan RestartPause = TimeSpan.FromSeconds(30);

    private readonly ImageThumbnailCache<FileTile<TPicture>> _tiles = new(MaxTiles);
    private long _startAgainAt;

    public async Task<TPicture?> LoadPictureAsync(string path, CancellationToken token)
    {
        var files = await ThumbnailFileSnapshots.ReadAsync([path], token);
        return files.TryGetValue(path, out var file) ? (await LoadAsync(file, token))?.Picture : null;
    }

    public async Task<FileTile<TPicture>?> LoadAsync(ThumbnailFileSnapshot file, CancellationToken token)
    {
        if (!file.IsLocal)
            return null;
        if (_tiles.TryGet(file, FileTiles.Edge, out FileTile<TPicture>? known))
            return known;

        string kind = FileTiles.KindOf(file.Path);
        // For a PDF, Windows usually has nothing but the icon of its program.
        NativeRasterImage? picture = kind == "pdf" ? null : await loadStored(file.Path, FileTiles.Edge, token);
        NeighborThumbnail? made = null;
        if (picture is null && kind is "image" or "pdf")
            made = await MakeAsync(file, FileTiles.Edge, token);
        else if (picture is null && kind == "video")
            picture = await ReadVideoAsync(file.Path, token);
        picture ??= made?.Picture;
        if (picture is null && kind == "pdf")
            picture = await loadStored(file.Path, FileTiles.Edge, token);
        token.ThrowIfCancellationRequested();
        if (picture is null || createPicture(picture) is not { } source)
            return null;
        var tile = new FileTile<TPicture>(source, made?.SourceWidth ?? 0, made?.SourceHeight ?? 0);
        _tiles.Add(file, FileTiles.Edge, tile);
        return tile;
    }

    /// <summary>The size of an image. A picture that Windows had stored says nothing about it.</summary>
    public async Task<(int Width, int Height)?> MeasureAsync(ThumbnailFileSnapshot file, CancellationToken token)
    {
        if (!file.IsLocal || FileTiles.KindOf(file.Path) != "image")
            return null;
        _tiles.TryGet(file, FileTiles.Edge, out FileTile<TPicture>? tile);
        if (tile is { Width: > 0 })
            return (tile.Width, tile.Height);
        if (await MakeAsync(file, 0, token) is not { SourceWidth: > 0 } size)
            return null;
        if (tile is not null)
            _tiles.Add(file, FileTiles.Edge, tile with { Width = size.SourceWidth, Height = size.SourceHeight });
        return (size.SourceWidth, size.SourceHeight);
    }

    private async Task<NeighborThumbnail?> MakeAsync(ThumbnailFileSnapshot file, int edge, CancellationToken token)
    {
        if (Environment.TickCount64 < _startAgainAt)
            return null;
        try
        {
            // Scrolling on must not stop a starting host that the next tile will need.
            await startHost(CancellationToken.None).WaitAsync(token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Every tile in view would try it again.
            _startAgainAt = Environment.TickCount64 + (long)RestartPause.TotalMilliseconds;
            DiagLog.Write("App", $"no host for file tiles: {ex.HResult:X8}");
            return null;
        }
        return await make(file, edge, token);
    }

    private async Task<NativeRasterImage?> ReadVideoAsync(string path, CancellationToken token)
    {
        try
        {
            return await readVideo(path, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagLog.Write("App", $"no video frame for a file tile: {ex.HResult:X8}");
            return null;
        }
    }
}
