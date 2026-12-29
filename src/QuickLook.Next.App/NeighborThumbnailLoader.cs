using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal interface INeighborThumbnailHost
{
    bool NeighborThumbnailSupported { get; }

    // Owns the source handle from the call on. Null means the image is not worth another try. Throws
    // if no host received the image, for example because another one had just ended it.
    Task<NativeRasterImage?> MakeThumbnailAsync(
        string path, FileProbe probe, SafeFileHandle source, CancellationToken cancellationToken);
}

/// <summary>
/// UI dispatcher only. Windows keeps thumbnails only of files that Explorer has already drawn. The
/// running host makes the missing ones for the filmstrip.
/// </summary>
internal sealed class NeighborThumbnailLoader(
    INeighborThumbnailHost host, Func<string, Task<PreparedPreviewInput?>> openNeighbor,
    Func<CancellationToken, Task>? startHost = null)
{
    private const int MaxSkippedFiles = 1024;

    // Files without a thumbnail, including any that took the host down with them. An edited file is another one.
    private readonly HashSet<ThumbnailFileSnapshot> _skipped = [];

    public async Task<NativeRasterImage?> LoadAsync(ThumbnailFileSnapshot file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.IsLocal && !host.NeighborThumbnailSupported && startHost is not null)
            await startHost(CancellationToken.None).WaitAsync(token);
        if (!host.NeighborThumbnailSupported || !file.IsLocal)
            return null;
        if (_skipped.Count >= MaxSkippedFiles)
            _skipped.Clear();
        if (!_skipped.Add(file))
            return null;

        bool tryAgain = true;
        try
        {
            using PreparedPreviewInput? input = await openNeighbor(file.Path);
            token.ThrowIfCancellationRequested();
            NativeRasterImage? image = input is null
                ? null
                : await host.MakeThumbnailAsync(file.Path, input.Probe, input.TakeSource(), token);
            tryAgain = image is not null;
            return image;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The file may be in use or already gone. Opening it reports the real error.
            DiagLog.Write("App", "neighbor thumbnail skipped: " + ex.Message);
            return null;
        }
        finally
        {
            if (tryAgain || token.IsCancellationRequested)
                _skipped.Remove(file);
        }
    }
}
