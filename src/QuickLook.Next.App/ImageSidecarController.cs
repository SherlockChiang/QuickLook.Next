using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class ImageSidecarController : IFilmstripNavigation
{
    private const int MaxImageThumbnailCacheItems = 256;
    private const int MaxImageFilmstripItems = 600;
    private const int ImmediateFilmstripThumbnailRadius = 20;
    private const int FilmstripThumbnailBatchSize = 12;
    private const int AdjacentImagePrefetchRadius = 2;

    private readonly ListView _filmstripList;
    private readonly FrameworkElement _filmstrip;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Func<string, PreviewListing?> _loadFolderListing;
    private readonly Func<string, bool> _isImagePath;
    private readonly Func<string, int, CancellationToken, bool> _isPathCurrent;
    private readonly Func<string, int, CancellationToken, Task<NativeRasterImage?>> _loadThumbnail;
    private readonly Func<ThumbnailFileSnapshot, CancellationToken, Task<NativeRasterImage?>> _makeThumbnail;
    private readonly Func<NativeRasterImage, ImageSource?> _createBitmapSource;
    private readonly ImageThumbnailCache<ImageSource> _thumbnailCache = new(MaxImageThumbnailCacheItems);
    private Dictionary<string, ImageFilmstripItem> _itemsByPath = new(StringComparer.OrdinalIgnoreCase);
    private string[] _siblingPaths = [];
    private string? _previewThumbnailPath;
    private ImageSource? _previewThumbnail;

    public ImageSidecarController(
        ListView filmstripList,
        FrameworkElement filmstrip,
        DispatcherQueue dispatcherQueue,
        Func<string, PreviewListing?> loadFolderListing,
        Func<string, bool> isImagePath,
        Func<string, int, CancellationToken, bool> isPathCurrent,
        Func<string, int, CancellationToken, Task<NativeRasterImage?>> loadThumbnail,
        Func<ThumbnailFileSnapshot, CancellationToken, Task<NativeRasterImage?>> makeThumbnail,
        Func<NativeRasterImage, ImageSource?> createBitmapSource)
    {
        _filmstripList = filmstripList;
        _filmstrip = filmstrip;
        _dispatcherQueue = dispatcherQueue;
        _loadFolderListing = loadFolderListing;
        _isImagePath = isImagePath;
        _isPathCurrent = isPathCurrent;
        _loadThumbnail = loadThumbnail;
        _makeThumbnail = makeThumbnail;
        _createBitmapSource = createBitmapSource;
        _filmstripList.ItemsSource = Items;
    }

    public IReadOnlyList<string> Selection { get; set; } = [];

    /// <summary>The image shown beside the preview, if there is one. The strip marks it instead of the preview.</summary>
    public Func<string?> ComparedPath { get; set; } = static () => null;

    public ObservableCollection<ImageFilmstripItem> Items { get; private set; } = [];

    private bool _slideshow;

    public void SetSlideshow(bool active)
    {
        _slideshow = active;
        UpdateStripVisibility();
    }

    private void UpdateStripVisibility()
        => _filmstrip.Visibility = !_slideshow && _siblingPaths.Length > 1 ? Visibility.Visible : Visibility.Collapsed;

    public void Clear()
    {
        _previewThumbnailPath = null;
        _previewThumbnail = null;
        _siblingPaths = [];
        _itemsByPath.Clear();
        Items.Clear();
        _filmstripList.SelectedItem = null;
        _filmstrip.Visibility = Visibility.Collapsed;
    }

    public async Task<ImageSource?> SelectionThumbnailAsync(string path, CancellationToken token)
    {
        var snapshots = await ThumbnailFileSnapshots.ReadAsync([path], token);
        if (!snapshots.TryGetValue(path, out var file) || !file.IsLocal)
            return null;
        if (_thumbnailCache.TryGet(file, 96, out ImageSource? cached))
            return cached;
        NativeRasterImage? raster = await _loadThumbnail(path, 96, token);
        if (raster is null && _isImagePath(path))
            raster = await _makeThumbnail(file, token);
        else if (raster is null && FallbackFileProbe.CreateMetadataOnlyProbe(path).Kind == "video")
            raster = await new VideoFrameReader(path).ReadThumbnailAsync(96, token);
        token.ThrowIfCancellationRequested();
        if (raster is null || _createBitmapSource(raster) is not { } image)
            return null;
        _thumbnailCache.Add(file, 96, image);
        return image;
    }

    public void SetPreviewThumbnail(string path, ImageSource source)
    {
        // Retain only the active request's surface thumbnail. Do not cache it under a fresh path
        // snapshot: the path could have been renamed/replaced since the host adopted its HANDLE.
        _previewThumbnailPath = path;
        _previewThumbnail = source;
        if (_itemsByPath.TryGetValue(path, out ImageFilmstripItem? item))
            item.Thumbnail = source;
    }

    private ImageSource? PreviewThumbnailFor(string path)
        => string.Equals(path, _previewThumbnailPath, StringComparison.OrdinalIgnoreCase)
            ? _previewThumbnail : null;

    public async Task LoadFilmstripAsync(string path, int generation, CancellationToken token)
    {
        try
        {
            using var trace = DiagLog.TraceScope("App", $"image filmstrip load gen={generation}; path={path}", 500);
            string? folder = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(folder))
                return;

            string[] siblings = Selection.Count > 0
                ? Selection.Where(_isImagePath).ToArray()
                : await Task.Run(() =>
            {
                var listing = _loadFolderListing(folder);
                return listing is null
                    ? []
                    : ImageFilmstripPlanner.BuildSiblingPaths(listing, _isImagePath, MaxImageFilmstripItems);
            }, token);
            token.ThrowIfCancellationRequested();
            DiagLog.Write("App", $"image filmstrip listing gen={generation}; siblings={siblings.Length}");
            ImageFilmstripItem[] siblingItems = siblings
                .Select(sibling => new ImageFilmstripItem
                {
                    Path = sibling,
                    Name = Path.GetFileName(sibling),
                })
                .ToArray();

            if (!_isPathCurrent(path, generation, token))
                return;

            _dispatcherQueue.TryEnqueue(() =>
            {
                if (!_isPathCurrent(path, generation, token))
                    return;

                _siblingPaths = siblings;
                Items = new ObservableCollection<ImageFilmstripItem>(siblingItems);
                _itemsByPath = siblingItems.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
                foreach (ImageFilmstripItem item in siblingItems)
                    item.Thumbnail = PreviewThumbnailFor(item.Path);
                _filmstripList.ItemsSource = Items;
                SelectCurrent(ComparedPath() ?? path);
                UpdateStripVisibility();
            });
            string[] thumbnailPaths = ImageFilmstripPlanner.PrioritizeWithDistance(siblings, path)
                .TakeWhile(item => item.Distance <= ImmediateFilmstripThumbnailRadius)
                .Select(item => item.Path).ToArray();
            string[] adjacentPaths = ImageFilmstripPlanner.AdjacentPaths(siblings, path, AdjacentImagePrefetchRadius).ToArray();
            var snapshots = await ThumbnailFileSnapshots.ReadAsync(thumbnailPaths.Concat(adjacentPaths), token);
            if (!_isPathCurrent(path, generation, token)) return;
            _ = PrefetchAdjacentImagesAsync(path, adjacentPaths, snapshots, generation, token);

            var thumbnailBatch = new List<(string Path, ImageSource Source)>(FilmstripThumbnailBatchSize);
            var missing = new List<ThumbnailFileSnapshot>();
            int thumbnailAttempts = 0;
            foreach (string sibling in thumbnailPaths)
            {
                token.ThrowIfCancellationRequested();
                if (!_isPathCurrent(path, generation, token))
                    return;

                thumbnailAttempts++;
                if (!snapshots.TryGetValue(sibling, out var snapshot) || !snapshot.IsLocal) continue;
                if (_thumbnailCache.TryGet(snapshot, 96, out ImageSource? cachedSource) && cachedSource is not null)
                {
                    thumbnailBatch.Add((sibling, cachedSource));
                    FlushThumbnailBatchIfNeeded(path, generation, token, thumbnailBatch);
                    continue;
                }
                NativeRasterImage? raster = await _loadThumbnail(sibling, 96, token);
                if (!_isPathCurrent(path, generation, token))
                    return;

                if (raster is null)
                {
                    missing.Add(snapshot);
                    continue;
                }
                ImageSource? source = _createBitmapSource(raster);
                if (source is null)
                    continue;
                _thumbnailCache.Add(snapshot, 96, source);

                thumbnailBatch.Add((sibling, source));
                FlushThumbnailBatchIfNeeded(path, generation, token, thumbnailBatch);
            }
            FlushThumbnailBatch(path, generation, token, thumbnailBatch);

            // Explorer has not drawn these yet. Decoding takes time, so show each one as it arrives.
            // The current image has its own until the user leaves it, so it comes last.
            int made = 0;
            foreach (ThumbnailFileSnapshot file in missing.OrderBy(file => PreviewThumbnailFor(file.Path) is not null))
            {
                NativeRasterImage? raster = await _makeThumbnail(file, token);
                if (!_isPathCurrent(path, generation, token))
                    return;
                if (raster is null || _createBitmapSource(raster) is not { } source)
                    continue;
                _thumbnailCache.Add(file, 96, source);
                thumbnailBatch.Add((file.Path, source));
                FlushThumbnailBatch(path, generation, token, thumbnailBatch);
                made++;
            }
            DiagLog.Write("App", $"image filmstrip thumbnails done gen={generation}; siblings={siblings.Length}; attempted={thumbnailAttempts}; missing={missing.Count}; made={made}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "image filmstrip load failed: " + ex.Message);
        }
    }

    public string? GetRelativePath(string currentPath, int delta)
        => ImageFilmstripPlanner.GetRelativePath(_siblingPaths, currentPath, delta);

    public string? NextPathAfterDelete(string currentPath)
    {
        if (_siblingPaths.Length == 0)
            return null;

        int index = Array.FindIndex(_siblingPaths, p => string.Equals(p, currentPath, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return null;

        for (int i = index + 1; i < _siblingPaths.Length; i++)
        {
            if (File.Exists(_siblingPaths[i]))
                return _siblingPaths[i];
        }

        for (int i = index - 1; i >= 0; i--)
        {
            if (File.Exists(_siblingPaths[i]))
                return _siblingPaths[i];
        }

        return null;
    }

    public void RemovePath(string path)
    {
        _thumbnailCache.Remove(path);
        _siblingPaths = _siblingPaths
            .Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (_itemsByPath.Remove(path, out ImageFilmstripItem? item))
            Items.Remove(item);

        UpdateStripVisibility();
    }

    private void FlushThumbnailBatchIfNeeded(
        string currentPath,
        int generation,
        CancellationToken token,
        List<(string Path, ImageSource Source)> batch)
    {
        if (batch.Count >= FilmstripThumbnailBatchSize)
            FlushThumbnailBatch(currentPath, generation, token, batch);
    }

    private void FlushThumbnailBatch(
        string currentPath,
        int generation,
        CancellationToken token,
        List<(string Path, ImageSource Source)> batch)
    {
        if (batch.Count == 0)
            return;

        (string Path, ImageSource Source)[] updates = batch.ToArray();
        batch.Clear();
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (!_isPathCurrent(currentPath, generation, token))
                return;
            foreach ((string path, ImageSource source) in updates)
            {
                if (_itemsByPath.TryGetValue(path, out ImageFilmstripItem? item))
                    item.Thumbnail = PreviewThumbnailFor(path) ?? source;
            }
        });
    }

    private async Task PrefetchAdjacentImagesAsync(
        string currentPath, string[] adjacentPaths, IReadOnlyDictionary<string, ThumbnailFileSnapshot> snapshots,
        int generation, CancellationToken token)
    {
        try
        {
            string[] targets = adjacentPaths
                .Where(path => snapshots.TryGetValue(path, out var file) && file.IsLocal && !_thumbnailCache.Contains(file, 128))
                .ToArray();
            if (targets.Length == 0)
                return;

            DiagLog.Write("App", $"image adjacent prefetch gen={generation}; count={targets.Length}");
            foreach (string target in targets)
            {
                token.ThrowIfCancellationRequested();
                if (!_isPathCurrent(currentPath, generation, token))
                    return;

                NativeRasterImage? raster = await Task.Run(async () =>
                {
                    if (token.IsCancellationRequested || !_isPathCurrent(currentPath, generation, token))
                        return null;

                    return await _loadThumbnail(target, 128, token);
                }, token);
                if (!_isPathCurrent(currentPath, generation, token))
                    return;

                if (raster is null)
                    continue;

                _dispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isPathCurrent(currentPath, generation, token))
                        return;
                    ImageSource? source = _createBitmapSource(raster);
                    if (source is null)
                        return;
                    _thumbnailCache.Add(snapshots[target], 128, source);
                    if (_itemsByPath.TryGetValue(target, out ImageFilmstripItem? item)
                        && item.Thumbnail is null)
                        item.Thumbnail = source;
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "image adjacent prefetch failed: " + ex.Message);
        }
    }

    public void SelectCurrent(string path)
    {
        if (!_itemsByPath.TryGetValue(path, out ImageFilmstripItem? current))
            return;
        _filmstripList.SelectedItem = current;
        _filmstripList.ScrollIntoView(current);
    }
}
