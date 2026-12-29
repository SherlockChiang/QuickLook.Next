using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class ImageSidecarController : IFilmstripNavigation, IFilmstripThumbnails
{
    private const int MaxImageThumbnailCacheItems = 256;
    private const int MaxImageFilmstripItems = 600;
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
    private readonly FilmstripThumbnailLoader _thumbnails;
    private bool _continueQueued;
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
        _thumbnails = new FilmstripThumbnailLoader(this);
        _filmstripList.ItemsSource = Items;
        _filmstripList.ContainerContentChanging += OnContainerContentChanging;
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
        _thumbnails.Clear();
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
        return await SelectionThumbnailAsync(file, token);
    }

    public async Task<ImageSource?> SelectionThumbnailAsync(ThumbnailFileSnapshot file, CancellationToken token)
    {
        if (!file.IsLocal)
            return null;
        string path = file.Path;
        if (_thumbnailCache.TryGet(file, 96, out ImageSource? cached))
            return cached;
        NativeRasterImage? raster = await _loadThumbnail(path, 96, token);
        if (raster is null && (_isImagePath(path) || path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)))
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
                _thumbnails.Start(siblings, path, () => _isPathCurrent(path, generation, token), token);
            });
            string[] adjacentPaths = ImageFilmstripPlanner.AdjacentPaths(siblings, path, AdjacentImagePrefetchRadius).ToArray();
            var snapshots = await ThumbnailFileSnapshots.ReadAsync(adjacentPaths, token);
            if (_isPathCurrent(path, generation, token))
                _ = PrefetchAdjacentImagesAsync(path, adjacentPaths, snapshots, generation, token);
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
        _thumbnails.Remove(path);
        _siblingPaths = _siblingPaths
            .Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (_itemsByPath.Remove(path, out ImageFilmstripItem? item))
            Items.Remove(item);

        UpdateStripVisibility();
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        // The list is still laying out its items. It knows which ones are on screen after that.
        if (args.InRecycleQueue || _continueQueued)
            return;
        _continueQueued = _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _continueQueued = false;
            _thumbnails.Continue();
        });
    }

    FilmstripRange IFilmstripThumbnails.Range => _filmstripList.ItemsPanelRoot is ItemsStackPanel panel
        ? new(panel.FirstVisibleIndex, panel.LastVisibleIndex, panel.FirstCacheIndex, panel.LastCacheIndex)
        : FilmstripRange.None;

    bool IFilmstripThumbnails.HasPreviewThumbnail(string path) => PreviewThumbnailFor(path) is not null;

    async Task<bool> IFilmstripThumbnails.TryShowStoredAsync(ThumbnailFileSnapshot file, CancellationToken token)
    {
        if (!_thumbnailCache.TryGet(file, 96, out ImageSource? cached) || cached is null)
            return ShowThumbnail(file, await _loadThumbnail(file.Path, 96, token), token);
        ShowThumbnail(file.Path, cached);
        return true;
    }

    async Task<bool> IFilmstripThumbnails.TryMakeAsync(ThumbnailFileSnapshot file, CancellationToken token)
        => ShowThumbnail(file, await _makeThumbnail(file, token), token);

    private bool ShowThumbnail(ThumbnailFileSnapshot file, NativeRasterImage? raster, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (raster is null || _createBitmapSource(raster) is not { } source)
            return false;
        _thumbnailCache.Add(file, 96, source);
        ShowThumbnail(file.Path, source);
        return true;
    }

    private void ShowThumbnail(string path, ImageSource source)
    {
        if (_itemsByPath.TryGetValue(path, out ImageFilmstripItem? item))
            item.Thumbnail = PreviewThumbnailFor(path) ?? source;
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
