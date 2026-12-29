using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;
using WinColor = Windows.UI.Color;
using WinSize = Windows.Foundation.Size;

namespace QuickLook.Next.RasterHost;

internal sealed class PdfPreviewSession : IAsyncDisposable
{
    private const double MaxRenderScale = 16.0;
    // Reading a page size takes a few microseconds, so only a damaged or remote file meets the time limit.
    private const int MaxPageGeometries = 20_000;
    private static readonly TimeSpan PageGeometryTimeLimit = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PageRenderTimeout = TimeSpan.FromSeconds(12);
    private const long MaxDiskCacheBytes = 256L * 1024 * 1024;
    private const long MaxPendingDiskCacheWriteBytes = 64L * 1024 * 1024;
    // Pages drawn for a zoomed view are seldom needed again and would push out many others.
    private const long MaxCachedPageBytes = 32L * 1024 * 1024;
    // Dead page pixels are large objects, which the runtime alone would collect far too late for the
    // memory limit of this process.
    private const long CollectAfterPageBytes = 48L * 1024 * 1024;
    private static readonly WinColor White = new() { A = 255, R = 255, G = 255, B = 255 };

    // Cross-session rendered-page cache: re-previewing the same PDF at the same zoom skips the
    // Windows.Data.Pdf render entirely (and the surface churn it drives). Keyed by path+mtime+page+dims,
    // bounded by total BGRA bytes with LRU eviction. HANDLE sessions use a Win32 file identity
    // instead of logical path metadata, so an untrusted logical name cannot alias cache authority.
    private const long MaxCacheBytes = 64L * 1024 * 1024;
    private static readonly object _cacheLock = new();
    private static readonly Dictionary<string, CachedPage> _pageCache = new();
    private static readonly LinkedList<string> _cacheLru = new();
    private static long _cacheBytes;
    private static readonly object _inflightLock = new();
    private static readonly Dictionary<string, Task<(byte[] Bgra, int Width, int Height)>> _inflightRenders = new();
    private static readonly SemaphoreSlim RenderWorkerPool = new(2, 2);
    private static readonly Channel<DiskCacheWrite> DiskCacheWrites = Channel.CreateBounded<DiskCacheWrite>(
        new BoundedChannelOptions(16)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
    private static readonly Task DiskCacheWriter = Task.Run(ProcessDiskCacheWritesAsync);
    private static readonly Channel<string> DiskCacheTouches = Channel.CreateBounded<string>(
        new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
    private static readonly Task DiskCacheToucher = Task.Run(ProcessDiskCacheTouchesAsync);
    private static bool _diskCacheInitialized;
    private static long _diskCacheBytes;
    private static long _pendingDiskCacheWriteBytes;
    private static long _uncollectedPageBytes;

    private sealed record DiskCacheWrite(string Key, byte[] Bgra, int Width, int Height);

    private sealed class CachedPage(byte[] bgra, int w, int h, LinkedListNode<string> node)
    {
        public byte[] Bgra { get; } = bgra;
        public int W { get; } = w;
        public int H { get; } = h;
        public LinkedListNode<string> Node { get; } = node;
    }

    private PdfDocument? _document;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _documentRenderLock = new(1, 1);
    private readonly object _lifetimeLock = new();
    private readonly object _pageSizeLock = new();
    private readonly object _renderTasksLock = new();
    private readonly Dictionary<int, WinSize> _pageSizes = new();
    private readonly HashSet<Task> _renderTasks = [];
    private readonly string _cacheIdentity;
    private FileStream? _inputFileStream;
    private IRandomAccessStream? _inputRandomAccessStream;
    private bool _disposed;
    private int _activeOperations;
    private TaskCompletionSource? _operationsDrained;

    private PdfPreviewSession(
        string path,
        PdfDocument document,
        WinSize firstPageSize,
        PdfPageGeometry[]? pageGeometries,
        string cacheIdentity,
        FileStream? inputFileStream = null,
        IRandomAccessStream? inputRandomAccessStream = null)
    {
        Path = path;
        _document = document;
        FirstPageSize = firstPageSize;
        PageGeometries = pageGeometries;
        _cacheIdentity = cacheIdentity;
        _inputFileStream = inputFileStream;
        _inputRandomAccessStream = inputRandomAccessStream;
        _pageSizes[0] = firstPageSize;
    }

    public string Path { get; }
    public uint PageCount => Document.PageCount;
    public WinSize FirstPageSize { get; }

    /// <summary>
    /// The sizes of the pages from the first one on, or null when they are all alike. Pages past the
    /// end of the list count as large as the first one.
    /// </summary>
    public PdfPageGeometry[]? PageGeometries { get; }

    private PdfDocument Document => _document ?? throw new ObjectDisposedException(nameof(PdfPreviewSession));

    public static async Task<PdfPreviewSession> OpenAsync(string path)
    {
        var watch = Stopwatch.StartNew();
        StorageFile file = await StorageFile.GetFileFromPathAsync(path);
        long mtime = 0;
        try { mtime = new FileInfo(path).LastWriteTimeUtc.Ticks; } catch { }
        PdfDocument document = await PdfDocument.LoadFromFileAsync(file);
        if (document.PageCount == 0)
            throw new InvalidOperationException("PDF contains no pages.");

        using PdfPage first = document.GetPage(0);
        PdfPageGeometry[]? geometries = ReadPageGeometries(document, first.Size);
        watch.Stop();
        DiagLog.Write("RasterHost", $"pdf open {watch.ElapsedMilliseconds}ms; pages={document.PageCount}; path={path}");
        return new PdfPreviewSession(path, document, first.Size, geometries, $"path:{path}:{mtime}");
    }

    private static PdfPageGeometry[]? ReadPageGeometries(PdfDocument document, WinSize firstPageSize)
    {
        var watch = Stopwatch.StartNew();
        int count = (int)Math.Min(document.PageCount, MaxPageGeometries);
        PdfPageGeometry first = ToGeometry(firstPageSize);
        var geometries = new List<PdfPageGeometry>(count) { first };
        bool alike = true;
        while (geometries.Count < count && watch.Elapsed < PageGeometryTimeLimit)
        {
            PdfPageGeometry geometry = first;
            try
            {
                using PdfPage page = document.GetPage((uint)geometries.Count);
                geometry = ToGeometry(page.Size);
            }
            catch
            {
                // The page fails again when it is drawn, and is reported then.
            }
            alike &= geometry == first;
            geometries.Add(geometry);
        }
        if (geometries.Count < document.PageCount)
            DiagLog.Write("RasterHost", $"pdf page sizes read {geometries.Count}/{document.PageCount} in {watch.ElapsedMilliseconds}ms");
        return alike ? null : [.. geometries];

        // Short numbers keep the message about a long document small.
        static PdfPageGeometry ToGeometry(WinSize size) => new(Math.Round(size.Width, 2), Math.Round(size.Height, 2));
    }

    public static async Task<PdfPreviewSession> OpenHandleAsync(
        SafeFileHandle sourceHandle,
        long sourceLength,
        string logicalName,
        bool firstPageOnly = false)
    {
        string name = System.IO.Path.GetFileName(logicalName);
        if (string.IsNullOrWhiteSpace(name) || sourceLength < 0)
            throw new InvalidDataException("Invalid PDF HANDLE input.");
        string cacheIdentity = "handle:" + WindowsHandleTransfer.GetFileIdentity(sourceHandle, sourceLength);
        SafeFileHandle? decodeHandle = WindowsHandleTransfer.ReopenReadOnlyFile(sourceHandle, sourceLength);
        FileStream? fileStream = null;
        IRandomAccessStream? randomAccessStream = null;
        try
        {
            fileStream = new FileStream(decodeHandle, FileAccess.Read, 64 * 1024, isAsync: false);
            decodeHandle = null;
            randomAccessStream = fileStream.AsRandomAccessStream();
            var watch = Stopwatch.StartNew();
            PdfDocument document = await PdfDocument.LoadFromStreamAsync(randomAccessStream);
            if (document.PageCount == 0)
                throw new InvalidOperationException("PDF contains no pages.");
            using PdfPage first = document.GetPage(0);
            PdfPageGeometry[]? geometries = firstPageOnly ? null : ReadPageGeometries(document, first.Size);
            watch.Stop();
            DiagLog.Write("RasterHost", $"pdf HANDLE open {watch.ElapsedMilliseconds}ms; pages={document.PageCount}; name={name}");
            return new PdfPreviewSession(
                name,
                document,
                first.Size,
                geometries,
                cacheIdentity,
                fileStream,
                randomAccessStream);
        }
        catch
        {
            randomAccessStream?.Dispose();
            fileStream?.Dispose();
            decodeHandle?.Dispose();
            throw;
        }
    }

    /// <summary>Drop all cached rendered pages (called on idle to return memory to the OS).</summary>
    public static void ClearCache()
    {
        lock (_cacheLock)
        {
            _pageCache.Clear();
            _cacheLru.Clear();
            _cacheBytes = 0;
        }
    }

    private static bool TryGetCached(string key, out (byte[] Bgra, int Width, int Height) result)
    {
        lock (_cacheLock)
        {
            if (_pageCache.TryGetValue(key, out var v))
            {
                _cacheLru.Remove(v.Node);
                _cacheLru.AddLast(v.Node);
                result = (v.Bgra, v.W, v.H);
                return true;
            }
        }
        result = default;
        return false;
    }

    private static bool TryGetDiskCached(string key, out (byte[] Bgra, int Width, int Height) result)
    {
        try
        {
            string path = DiskCachePath(key);
            if (!File.Exists(path))
            {
                result = default;
                return false;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[8];
            stream.ReadExactly(header);
            int width = BitConverter.ToInt32(header[..4]);
            int height = BitConverter.ToInt32(header[4..]);
            long expectedBytes = (long)width * height * 4;
            if (width <= 0 || height <= 0 || expectedBytes > int.MaxValue || stream.Length - 8 != expectedBytes)
            {
                result = default;
                return false;
            }

            var bgra = new byte[(int)expectedBytes];
            stream.ReadExactly(bgra);
            DiskCacheTouches.Writer.TryWrite(path);
            result = (bgra, width, height);
            return true;
        }
        catch
        {
            result = default;
            return false;
        }
    }

    private static void StoreCached(string key, byte[] bgra, int w, int h, bool writeDisk = true)
    {
        if (bgra.LongLength > MaxCachedPageBytes)
            return;
        lock (_cacheLock)
        {
            if (_pageCache.TryGetValue(key, out var existing))
            {
                _cacheLru.Remove(existing.Node);
                _cacheLru.AddLast(existing.Node);
                return;
            }

            var node = _cacheLru.AddLast(key);
            _pageCache.Add(key, new CachedPage(bgra, w, h, node));
            _cacheBytes += bgra.LongLength;
            while (_cacheBytes > MaxCacheBytes && _cacheLru.Count > 1)
            {
                LinkedListNode<string>? oldNode = _cacheLru.First;
                if (oldNode is null)
                    break;

                _cacheLru.RemoveFirst();
                if (_pageCache.Remove(oldNode.Value, out var evicted))
                    _cacheBytes -= evicted.Bgra.LongLength;
            }
        }
        if (writeDisk && TryReserveDiskCacheWrite(bgra.LongLength))
        {
            if (!DiskCacheWrites.Writer.TryWrite(new DiskCacheWrite(key, bgra, w, h)))
                Interlocked.Add(ref _pendingDiskCacheWriteBytes, -bgra.LongLength);
        }
    }

    private static bool TryReserveDiskCacheWrite(long bytes)
    {
        while (true)
        {
            long current = Volatile.Read(ref _pendingDiskCacheWriteBytes);
            if (bytes > MaxPendingDiskCacheWriteBytes - current)
                return false;
            if (Interlocked.CompareExchange(ref _pendingDiskCacheWriteBytes, current + bytes, current) == current)
                return true;
        }
    }

    private static async Task ProcessDiskCacheWritesAsync()
    {
        InitializeDiskCache();
        await foreach (DiskCacheWrite write in DiskCacheWrites.Reader.ReadAllAsync())
        {
            try { StoreDiskCached(write); }
            finally { Interlocked.Add(ref _pendingDiskCacheWriteBytes, -write.Bgra.LongLength); }
        }
    }

    private static async Task ProcessDiskCacheTouchesAsync()
    {
        await foreach (string path in DiskCacheTouches.Reader.ReadAllAsync())
        {
            try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); }
            catch { }
        }
    }

    private static void InitializeDiskCache()
    {
        if (_diskCacheInitialized)
            return;

        _diskCacheInitialized = true;
        try
        {
            var directory = new DirectoryInfo(DiskCacheDirectory);
            _diskCacheBytes = directory.Exists
                ? directory.GetFiles("*.bgra").Sum(file => file.Length)
                : 0;
            if (_diskCacheBytes > MaxDiskCacheBytes)
                TrimDiskCache();
        }
        catch
        {
            _diskCacheBytes = 0;
        }
    }

    private static void StoreDiskCached(DiskCacheWrite write)
    {
        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(DiskCacheDirectory);
            string path = DiskCachePath(write.Key);
            long previousLength = 0;
            try { previousLength = new FileInfo(path).Length; } catch { }
            temporaryPath = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            using var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.SequentialScan);
            Span<byte> header = stackalloc byte[8];
            BitConverter.TryWriteBytes(header[..4], write.Width);
            BitConverter.TryWriteBytes(header[4..], write.Height);
            stream.Write(header);
            stream.Write(write.Bgra);
            stream.Flush(flushToDisk: false);
            stream.Close();
            File.Move(temporaryPath, path, overwrite: true);
            temporaryPath = null;
            _diskCacheBytes = Math.Max(0, _diskCacheBytes - previousLength + 8L + write.Bgra.LongLength);
            if (_diskCacheBytes > MaxDiskCacheBytes)
                TrimDiskCache();
        }
        catch (Exception ex)
        {
            DiagLog.Write("RasterHost", "pdf disk cache write failed: " + ex.Message);
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); } catch { }
            }
        }
    }

    private static string DiskCacheDirectory => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "QuickLook.Next",
        "pdf-page-cache");

    private static string DiskCachePath(string key)
    {
        byte[] hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return System.IO.Path.Combine(DiskCacheDirectory, Convert.ToHexString(hash) + ".bgra");
    }

    private static void TrimDiskCache()
    {
        var directory = new DirectoryInfo(DiskCacheDirectory);
        FileInfo[] files = directory.Exists ? directory.GetFiles("*.bgra") : [];
        foreach (FileInfo file in files.OrderBy(file => file.LastAccessTimeUtc))
        {
            if (_diskCacheBytes <= MaxDiskCacheBytes)
                break;
            try
            {
                long length = file.Length;
                file.Delete();
                _diskCacheBytes = Math.Max(0, _diskCacheBytes - length);
            }
            catch { }
        }
    }

    private static Task<(byte[] Bgra, int Width, int Height)> GetOrStartInflight(
        string key,
        Func<Task<(byte[] Bgra, int Width, int Height)>> start)
    {
        lock (_inflightLock)
        {
            if (_inflightRenders.TryGetValue(key, out var existing))
                return existing;

            // Windows may draw a page before it returns. Under this lock that would hold up every other
            // page, and the finished one would remove itself before it is added here.
            Task<(byte[] Bgra, int Width, int Height)> task = Task.Run(() => CompleteInflightAsync(key, start));
            _inflightRenders[key] = task;
            return task;
        }
    }

    private static async Task<(byte[] Bgra, int Width, int Height)> CompleteInflightAsync(
        string key,
        Func<Task<(byte[] Bgra, int Width, int Height)>> start)
    {
        try
        {
            await RenderWorkerPool.WaitAsync();
            var rendered = await start();
            StoreCached(key, rendered.Bgra, rendered.Width, rendered.Height);
            return rendered;
        }
        finally
        {
            RenderWorkerPool.Release();
            lock (_inflightLock)
                _inflightRenders.Remove(key);
        }
    }

    /// <summary>
    /// Render one page directly to premultiplied BGRA. Uses BMP (uncompressed) as the intermediate
    /// format to eliminate the PNG compress/decompress round-trip — for a 2200×2800 page that's
    /// ~24MB of raw pixels vs CPU-expensive PNG codec that saves ~2-3MB we never persist.
    /// </summary>
    public Task<(byte[] Bgra, int Width, int Height)> RenderPageAsync(
        int pageIndex,
        double scale,
        CancellationToken cancellationToken)
    {
        EnterOperation();
        return RenderPageWithLifetimeAsync(pageIndex, scale, cancellationToken);
    }

    private async Task<(byte[] Bgra, int Width, int Height)> RenderPageWithLifetimeAsync(
        int pageIndex,
        double scale,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RenderPageOperationAsync(pageIndex, scale, cancellationToken);
        }
        finally
        {
            ExitOperation();
        }
    }

    private async Task<(byte[] Bgra, int Width, int Height)> RenderPageOperationAsync(
        int pageIndex,
        double scale,
        CancellationToken cancellationToken)
    {
        PdfDocument document = Document;
        if (pageIndex < 0 || pageIndex >= document.PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        CancellationToken token = linkedCts.Token;

        token.ThrowIfCancellationRequested();
        WinSize pageSize = GetPageSize(document, pageIndex);

        double targetScale = Math.Clamp(scale, 0, MaxRenderScale);
        (int width, int height) = PdfRenderBudget.Fit(pageSize.Width * targetScale, pageSize.Height * targetScale);
        uint targetW = (uint)width;
        uint targetH = (uint)height;

        string cacheKey = $"{_cacheIdentity}|{pageIndex}|{targetW}x{targetH}";
        if (TryGetCached(cacheKey, out var cached) && IsExpectedSize(cached, targetW, targetH))
            return cached;
        if (TryGetDiskCached(cacheKey, out cached) && IsExpectedSize(cached, targetW, targetH))
        {
            StoreCached(cacheKey, cached.Bgra, cached.Width, cached.Height, writeDisk: false);
            return cached;
        }

        var waitWatch = Stopwatch.StartNew();
        Task<(byte[] Bgra, int Width, int Height)> renderTask = GetOrStartInflight(
            cacheKey, () => RenderPageCoreAsync(pageIndex, targetW, targetH, _disposeCts.Token));
        TrackRenderTask(renderTask);
        var rendered = await renderTask.WaitAsync(PageRenderTimeout, token);
        waitWatch.Stop();
        DiagLog.Write("RasterHost", $"pdf page ready {waitWatch.ElapsedMilliseconds}ms; page={pageIndex}; size={rendered.Width}x{rendered.Height}; path={Path}");
        return rendered;
    }

    /// <summary>
    /// Draws a page small, for the list of pages. The caches do not get it: a look through a long list
    /// would push out the pages that are read.
    /// </summary>
    public async Task<NativeDecodedImage> DrawThumbnailAsync(
        int pageIndex, int maxWidth, int maxHeight, CancellationToken cancellationToken)
    {
        EnterOperation();
        try
        {
            PdfDocument document = Document;
            if (pageIndex < 0 || pageIndex >= document.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            linkedCts.Token.ThrowIfCancellationRequested();
            WinSize size = GetPageSize(document, pageIndex);
            (int width, int height) = PdfRenderBudget.FitThumbnail(size.Width, size.Height, maxWidth, maxHeight);
            Task<(byte[] Bgra, int Width, int Height)> render = Task.Run(
                () => RenderPageCoreAsync(pageIndex, (uint)width, (uint)height, _disposeCts.Token));
            TrackRenderTask(render);
            byte[] bgra = (await render.WaitAsync(PageRenderTimeout, linkedCts.Token)).Bgra;
            return new NativeDecodedImage(bgra, width, height, width, height);
        }
        finally
        {
            ExitOperation();
        }
    }

    private WinSize GetPageSize(PdfDocument document, int pageIndex)
    {
        lock (_pageSizeLock)
        {
            if (_pageSizes.TryGetValue(pageIndex, out WinSize size))
                return size;

            using PdfPage page = document.GetPage((uint)pageIndex);
            size = page.Size;
            _pageSizes[pageIndex] = size;
            return size;
        }
    }

    private static bool IsExpectedSize((byte[] Bgra, int Width, int Height) raster, uint width, uint height)
        => raster.Width == width
            && raster.Height == height
            && raster.Bgra.Length == checked((long)width * height * 4);

    private async Task<(byte[] Bgra, int Width, int Height)> RenderPageCoreAsync(
        int pageIndex,
        uint targetW,
        uint targetH,
        CancellationToken cancellationToken)
    {
        await _documentRenderLock.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using PdfPage page = Document.GetPage((uint)pageIndex);
            using var stream = new InMemoryRandomAccessStream();
            var renderWatch = Stopwatch.StartNew();
            await page.RenderToStreamAsync(stream, new PdfPageRenderOptions
            {
                DestinationWidth = targetW,
                DestinationHeight = targetH,
                BackgroundColor = White,
                BitmapEncoderId = BitmapEncoder.BmpEncoderId,
            });
            renderWatch.Stop();
            DiagLog.Write("RasterHost", $"pdf page render {renderWatch.ElapsedMilliseconds}ms; page={pageIndex}; target={targetW}x{targetH}; path={Path}");

            CollectDeadPages((long)targetW * targetH * 4);
            var decodeWatch = Stopwatch.StartNew();
            if (TryReadBitmap(stream, checked((int)targetW), checked((int)targetH)) is { } direct)
            {
                decodeWatch.Stop();
                DiagLog.Write("RasterHost", $"pdf page bitmap read {decodeWatch.ElapsedMilliseconds}ms; page={pageIndex}; bytes={direct.Length}; path={Path}");
                return (direct, checked((int)targetW), checked((int)targetH));
            }

            // A scaled display may get a bitmap of another size than the one asked for.
            stream.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            PixelDataProvider pixels = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform
                {
                    ScaledWidth = targetW,
                    ScaledHeight = targetH,
                    InterpolationMode = BitmapInterpolationMode.Fant,
                },
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            byte[] bgra = pixels.DetachPixelData();
            decodeWatch.Stop();
            DiagLog.Write("RasterHost", $"pdf page bitmap decode {decodeWatch.ElapsedMilliseconds}ms; page={pageIndex}; bytes={bgra.Length}; path={Path}");
            return (bgra, checked((int)targetW), checked((int)targetH));
        }
        finally
        {
            _documentRenderLock.Release();
        }
    }

    private static void CollectDeadPages(long pageBytes)
    {
        if (Interlocked.Add(ref _uncollectedPageBytes, pageBytes) <= CollectAfterPageBytes)
            return;
        Interlocked.Exchange(ref _uncollectedPageBytes, 0);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive);
    }

    /// <summary>
    /// Copies the pixels of a plain 32-bit bitmap of exactly this size. The system decoder would hold
    /// two more copies of the page until their wrappers are finalized.
    /// </summary>
    private static byte[]? TryReadBitmap(IRandomAccessStream stream, int width, int height)
    {
        const int HeaderBytes = 54;
        // Small on purpose: the runtime keeps the memory it hands to a system stream pinned until a later
        // collection. The page itself must not be, or it would outlive its use.
        const int BufferBytes = 64 * 1024;
        int stride = checked(width * 4);
        if (stream.Size != (ulong)(HeaderBytes + (long)stride * height))
            return null;

        using Stream input = stream.GetInputStreamAt(0).AsStreamForRead(BufferBytes);
        Span<byte> header = stackalloc byte[HeaderBytes];
        input.ReadExactly(header);
        int rows = BitConverter.ToInt32(header[22..]);
        if (header[0] != 'B' || header[1] != 'M'
            || BitConverter.ToInt32(header[10..]) != HeaderBytes
            || BitConverter.ToInt32(header[18..]) != width
            || (rows != height && rows != -height)
            || BitConverter.ToInt16(header[28..]) != 32
            || BitConverter.ToInt32(header[30..]) != 0)
        {
            return null;
        }

        byte[] bgra = GC.AllocateUninitializedArray<byte>(checked(stride * height));
        for (int row = 0; row < height; row++)
        {
            Span<byte> line = bgra.AsSpan((rows > 0 ? height - 1 - row : row) * stride, stride);
            input.ReadExactly(line);
            // The fourth byte has no meaning in this format; the page lies on opaque white.
            foreach (ref uint pixel in MemoryMarshal.Cast<byte, uint>(line))
                pixel |= 0xFF000000;
        }
        return bgra;
    }

    private void EnterOperation()
    {
        lock (_lifetimeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeOperations++;
        }
    }

    private void ExitOperation()
    {
        TaskCompletionSource? drained = null;
        lock (_lifetimeLock)
        {
            _activeOperations--;
            if (_disposed && _activeOperations == 0)
                drained = _operationsDrained;
        }
        drained?.TrySetResult();
    }

    private void TrackRenderTask(Task renderTask)
    {
        lock (_renderTasksLock)
            _renderTasks.Add(renderTask);
        _ = renderTask.ContinueWith(
            static (completed, state) => ((PdfPreviewSession)state!).ForgetRenderTask(completed),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ForgetRenderTask(Task renderTask)
    {
        lock (_renderTasksLock)
            _renderTasks.Remove(renderTask);
    }

    public async ValueTask DisposeAsync()
    {
        Task? waitForOperations = null;
        lock (_lifetimeLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_activeOperations > 0)
            {
                _operationsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitForOperations = _operationsDrained.Task;
            }
        }

        try { _disposeCts.Cancel(); } catch { }
        if (waitForOperations is not null)
            await waitForOperations.ConfigureAwait(false);

        Task[] renderTasks;
        lock (_renderTasksLock)
            renderTasks = _renderTasks.ToArray();
        if (renderTasks.Length > 0)
        {
            try { await Task.WhenAll(renderTasks).WaitAsync(PageRenderTimeout).ConfigureAwait(false); }
            catch (TimeoutException) { throw; }
            catch { }
        }

        _document = null;
        _inputRandomAccessStream?.Dispose();
        _inputRandomAccessStream = null;
        _inputFileStream?.Dispose();
        _inputFileStream = null;
        _documentRenderLock.Dispose();
        _disposeCts.Dispose();
    }
}
