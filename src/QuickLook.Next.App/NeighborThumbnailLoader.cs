using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>There is no picture if only the size was asked for, and the size of a page is zero.</summary>
internal sealed record NeighborThumbnail(NativeRasterImage? Picture, int SourceWidth = 0, int SourceHeight = 0)
{
    // No codec of Windows opens an image with a longer side.
    private const int MaxSourceEdge = 1 << 20;

    /// <summary>What a host replied, or null if it has nothing for the request.</summary>
    public static NeighborThumbnail? From(PreviewNeighborThumbnailReady ready, int edge)
    {
        NativeRasterImage? picture = edge > 0 && ready.Thumbnail is { } sent && sent.HasValidPixels(edge)
            ? new NativeRasterImage(sent.Bgra, sent.Width, sent.Height)
            : null;
        bool sized = ready is { SourceWidth: > 0 and <= MaxSourceEdge, SourceHeight: > 0 and <= MaxSourceEdge };
        if (edge > 0 ? picture is null : !sized)
            return null;
        return sized ? new(picture, ready.SourceWidth, ready.SourceHeight) : new(picture);
    }
}

internal interface INeighborThumbnailHost
{
    bool NeighborThumbnailSupported { get; }

    // Owns the source handle from the call on. Null means the image is not worth another try. Throws
    // if no host received the image, for example because another one had just ended it.
    Task<NeighborThumbnail?> MakeThumbnailAsync(
        string path, FileProbe probe, SafeFileHandle source, int edge, CancellationToken cancellationToken);
}

/// <summary>
/// UI dispatcher only. Windows keeps thumbnails only of files that Explorer has already drawn. The
/// running host makes the missing ones for the filmstrip and the file grids.
/// </summary>
internal sealed class NeighborThumbnailLoader(
    INeighborThumbnailHost host, Func<string, Task<PreparedPreviewInput?>> openNeighbor)
{
    private const int MaxSkippedFiles = 1024;

    // Files without a thumbnail, including any that took the host down with them. An edited file is another one.
    private readonly HashSet<(ThumbnailFileSnapshot File, int Edge)> _skipped = [];

    // The host gives up a thumbnail as soon as it is asked for the next one.
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>A small picture for the filmstrip.</summary>
    public async Task<NativeRasterImage?> LoadAsync(ThumbnailFileSnapshot file, CancellationToken token)
        => (await LoadAsync(file, PreviewImageThumbnail.MaxEdge, token))?.Picture;

    /// <param name="edge">The longer side of the picture, or zero for only the size of the image.</param>
    public async Task<NeighborThumbnail?> LoadAsync(ThumbnailFileSnapshot file, int edge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!host.NeighborThumbnailSupported || !file.IsLocal)
            return null;
        if (_skipped.Count >= MaxSkippedFiles)
            _skipped.Clear();
        if (!_skipped.Add((file, edge)))
            return null;

        bool tryAgain = true;
        bool turn = false;
        try
        {
            await _turn.WaitAsync(token);
            turn = true;
            using PreparedPreviewInput? input = await openNeighbor(file.Path);
            token.ThrowIfCancellationRequested();
            NeighborThumbnail? made = input is null
                ? null
                : await host.MakeThumbnailAsync(file.Path, input.Probe, input.TakeSource(), edge, token);
            tryAgain = made is not null;
            return made;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The file may be in use or already gone. Opening it reports the real error.
            DiagLog.Write("App", "neighbor thumbnail skipped: " + ex.Message);
            return null;
        }
        finally
        {
            if (turn)
                _turn.Release();
            if (tryAgain || token.IsCancellationRequested)
                _skipped.Remove((file, edge));
        }
    }
}
