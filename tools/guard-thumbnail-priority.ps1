param(
    [string]$Root = (Split-Path $PSScriptRoot -Parent)
)

$ErrorActionPreference = "Stop"

$failures = New-Object System.Collections.Generic.List[string]

function Add-Failure([string]$message) {
    $script:failures.Add($message)
}

Write-Host "== thumbnail priority guard ==" -ForegroundColor Cyan
Write-Host "root: $Root"

$appRoot = Join-Path $Root "src/QuickLook.Next.App"
$mainWindowPath = Join-Path $appRoot "MainWindow.xaml.cs"
$heroPresenterPath = Join-Path $appRoot "PreviewHeroPresenter.cs"
$heroPolicyPath = Join-Path $appRoot "PreviewHeroPolicy.cs"
$childLoaderPath = Join-Path $appRoot "PreviewChildResourceLoader.cs"
$surfaceReceiverPath = Join-Path $appRoot "PreviewSurfaceReceiver.cs"
$sidecarPath = Join-Path $appRoot "ImageSidecarController.cs"
$schedulerPath = Join-Path $appRoot "NativeThumbnailScheduler.cs"
$nativeFfiPath = Join-Path $Root "native/quicklook_next_native/src/ffi/thumbnail.rs"
$nativeShellPath = Join-Path (
    $Root) "native/quicklook_next_native/src/win32/shell_thumbnail.rs"

foreach ($path in @(
        $mainWindowPath,
        $heroPresenterPath,
        $heroPolicyPath,
        $childLoaderPath,
        $surfaceReceiverPath,
        $sidecarPath,
        $schedulerPath,
        $nativeFfiPath,
        $nativeShellPath)) {
    if (-not (Test-Path $path)) {
        Add-Failure "Missing thumbnail priority source: $path"
    }
}

if (Test-Path $mainWindowPath) {
    $mainWindowText = Get-Content -LiteralPath $mainWindowPath -Raw
    $childLoaderText = if (Test-Path $childLoaderPath) { Get-Content -LiteralPath $childLoaderPath -Raw } else { "" }
    $heroPresenterText = if (Test-Path $heroPresenterPath) { Get-Content -LiteralPath $heroPresenterPath -Raw } else { "" }
    if ($mainWindowText -match '_native\.TryGetThumbnail\(' -or
        $childLoaderText -match '_native\.TryGetThumbnail\(') {
        Add-Failure "MainWindow must route native thumbnails through NativeThumbnailScheduler"
    }
    if ($childLoaderText -notmatch 'NativeThumbnailPriority\.Foreground' -or
        $heroPresenterText -notmatch 'NativeThumbnailPriority\.Foreground') {
        Add-Failure "Current-preview listing icons and hero thumbnails must use foreground priority"
    }
    if ($mainWindowText -notmatch 'NativeThumbnailPriority\.Background') {
        Add-Failure "MainWindow does not mark filmstrip thumbnails as background"
    }
    if ($mainWindowText -notmatch 'NativeThumbnailPriority\.Background, cacheOnly: true') {
        Add-Failure "Automatic filmstrip thumbnails must use the Shell cache only"
    }
    if ($mainWindowText -notmatch 'new\s+ListingPreviewPresenter\([\s\S]{0,600}childResources\.LoadListingIconAsync\)' -or
        $childLoaderText -notmatch '(?s)LoadAsync\(\s*path,\s*32,\s*NativeThumbnailPriority\.Foreground,\s*cacheOnly:\s*true') {
        Add-Failure "Automatic listing thumbnails must use the Shell cache only"
    }
    $heroPresenterText = if (Test-Path $heroPresenterPath) { Get-Content -LiteralPath $heroPresenterPath -Raw } else { "" }
    $heroPolicyText = if (Test-Path $heroPolicyPath) { Get-Content -LiteralPath $heroPolicyPath -Raw } else { "" }
    if ($mainWindowText -notmatch 'CreateHeroPresenter\(thumbnailScheduler\),[\s\S]{0,800}CreateHeroPresenter\(NativeThumbnailScheduler thumbnailScheduler\)\s*=> new PreviewHeroPresenter\([\s\S]{0,200}thumbnailScheduler' -or
        $heroPresenterText -match '_native\.TryGetThumbnail\(' -or
        $heroPresenterText -notmatch 'case\s+PreviewHeroKind\.Package:[\s\S]{0,600}NativeThumbnailPriority\.Foreground,\s*cacheOnly:\s*false' -or
        $heroPresenterText -notmatch 'case\s+PreviewHeroKind\.Certificate:[\s\S]{0,200}NativeThumbnailPriority\.Foreground,\s*cacheOnly:\s*false' -or
        $heroPolicyText -notmatch 'PreviewHeroKind\.Package\s*=>\s*512' -or
        $heroPolicyText -notmatch 'PreviewHeroKind\.Certificate\s*=>\s*256') {
        Add-Failure "Explicit package and certificate heroes must retain foreground thumbnail generation"
    }
    $cardPresenterText = Get-Content -LiteralPath (Join-Path $appRoot "FileCardPresenter.cs") -Raw
    $nativeBridgeText = Get-Content -LiteralPath (Join-Path $appRoot "NativeBridge.cs") -Raw
    if ($cardPresenterText -notmatch '!isCloudOrigin\(\)\)\s*_ = LoadIconAsync\(' -or
        $cardPresenterText -notmatch 'thumbnails\.LoadIconAsync\(' -or
        $cardPresenterText -match 'thumbnails\.LoadAsync\(|TryGetThumbnail' -or
        $nativeBridgeText -notmatch 'TryGetIcon\([^)]*\)\s*=> TryGetShellPicture\(path, size, 2u \| 4u, token\)') {
        Add-Failure "Cards of files must only ask the Shell for an icon, so that no thumbnail handler reads an unknown file"
    }
}

if (Test-Path $sidecarPath) {
    $sidecarText = Get-Content -LiteralPath $sidecarPath -Raw
    if ($sidecarText -notmatch 'Task<NativeRasterImage\?>') {
        Add-Failure "ImageSidecarController thumbnail loader must stay async so background work can yield to foreground"
    }
    if ($sidecarText -match 'CloudFileStatus\.MayRequireHydration|new\s+FileInfo') {
        Add-Failure "Filmstrip metadata and cloud state must be collected off the UI thread."
    }
    if ($sidecarText -notmatch 'await\s+ThumbnailFileSnapshots\.ReadAsync') {
        Add-Failure "Filmstrip thumbnails must use bounded asynchronous file snapshots."
    }
    if ($sidecarText -notmatch 'ContainerContentChanging \+= OnContainerContentChanging' -or
        $sidecarText -notmatch 'OnContainerContentChanging\([\s\S]{0,500}DispatcherQueuePriority\.Low[\s\S]{0,120}_thumbnails\.Continue\(\)') {
        Add-Failure "Images that scroll into the filmstrip must get thumbnails after the list is laid out."
    }
    $filmstripLoaderText = Get-Content -LiteralPath (Join-Path $appRoot "FilmstripThumbnailLoader.cs") -Raw
    if ($filmstripLoaderText -notmatch 'NearbyRadius = 20;' -or $filmstripLoaderText -notmatch 'BatchSize = 12;' -or
        $filmstripLoaderText -notmatch 'await ThumbnailFileSnapshots\.ReadAsync\(' -or
        $filmstripLoaderText -match 'CloudFileStatus|new\s+FileInfo|Task\.WhenAll') {
        Add-Failure "The filmstrip must load a bounded part of the folder, one thumbnail at a time, from file snapshots."
    }
    if ((Get-Content -LiteralPath (Join-Path $appRoot "MainWindow.xaml") -Raw) -notmatch
        'x:Name="ImageFilmstripList"[\s\S]{0,1200}<ItemsStackPanel Orientation="Horizontal" CacheLength="2" />') {
        Add-Failure "The filmstrip must bound the items, and so the thumbnails, that it keeps ready."
    }
}

$cacheText = Get-Content -LiteralPath (Join-Path $appRoot "ImageThumbnailCache.cs") -Raw
if ($cacheText -match 'FileInfo|\bFile\.(Get|Open|Read|Exists)|Directory\.|CloudFileStatus') {
    Add-Failure "UI thumbnail-cache lookups must not perform filesystem I/O."
}

if (Test-Path $schedulerPath) {
    $schedulerText = Get-Content -LiteralPath $schedulerPath -Raw
    if ($schedulerText -notmatch 'LinkedList<Work> _foreground' -or $schedulerText -notmatch 'LinkedList<Work> _background') {
        Add-Failure "NativeThumbnailScheduler must keep separate foreground/background queues"
    }
    if ($schedulerText -notmatch 'MaxQueuedRequests' -or $schedulerText -notmatch '_foreground\.Count \+ _background\.Count >= MaxQueuedRequests') {
        Add-Failure "NativeThumbnailScheduler must bound total queued thumbnail work"
    }
    if ($schedulerText -notmatch 'ForegroundBurstLimit' -or $schedulerText -notmatch '_foregroundBurst < ForegroundBurstLimit') {
        Add-Failure "NativeThumbnailScheduler must cap foreground bursts so background work cannot starve"
    }
    if ($schedulerText -notmatch '_foregroundBurst = 0') {
        Add-Failure "NativeThumbnailScheduler must reset foreground fairness after background work"
    }
    if (($schedulerText -notmatch 'LoadIconAsync\([\s\S]{0,120}IconOnly = true \}, NativeThumbnailPriority\.Foreground') -or
        ($schedulerText -notmatch '&& IconOnly == other\.IconOnly') -or
        ($schedulerText -notmatch 'work\.Key\.IconOnly\s*\? _native\.TryGetIcon\(')) {
        Add-Failure "NativeThumbnailScheduler must keep icon requests apart from thumbnails"
    }
    if (($schedulerText -notmatch 'WorkKey\(string Path, int Size, bool CacheOnly\)') -or
        ($schedulerText -notmatch 'work\.Key\.CacheOnly')) {
        Add-Failure "NativeThumbnailScheduler must preserve the cache-only policy on each request"
    }
    if (($schedulerText -notmatch 'Dictionary<WorkKey, Work> _pending') -or
        ($schedulerText -notmatch '_pending\.TryGetValue\(key')) {
        Add-Failure "NativeThumbnailScheduler must deduplicate pending thumbnail work by key"
    }
    if (($schedulerText -notmatch 'class Subscriber') -or
        ($schedulerText -notmatch 'work\.RemoveSubscriber\(subscriber\)')) {
        Add-Failure "NativeThumbnailScheduler must preserve independent caller cancellation"
    }
}

if ((Test-Path $nativeFfiPath) -and (Test-Path $nativeShellPath)) {
    $nativeFfiText = Get-Content -LiteralPath $nativeFfiPath -Raw
    $nativeShellText = Get-Content -LiteralPath $nativeShellPath -Raw
    if ($nativeFfiText -notmatch 'ql_get_thumbnail_cancelable_with_flags' -or
        $nativeShellText -notmatch 'SIIGBF_INCACHEONLY' -or
        $nativeShellText -notmatch 'if icon_only\(flags\) \{\s*shell_flags \|= SIIGBF_ICONONLY;') {
        Add-Failure "Native thumbnail ABI must expose and apply cache-only and icon-only requests"
    }
    if ($nativeFfiText -notmatch 'ql_get_thumbnail_cancelable_with_flags\(path_utf8, path_len, size, 0, out, out_cap, None\)') {
        Add-Failure "Legacy thumbnail ABI must preserve non-cache-only behavior"
    }
    if ($nativeFfiText -notmatch 'win32::shell_thumbnail::request\(') {
        Add-Failure "Native thumbnail exports must delegate to the bounded Win32 module"
    }
}

$protocolText = Get-Content -LiteralPath (Join-Path $Root 'src/QuickLook.Next.Core/Protocol.cs') -Raw
$builderText = Get-Content -LiteralPath (Join-Path $Root 'src/QuickLook.Next.RasterHost/ImageThumbnailBuilder.cs') -Raw
$rasterText = Get-Content -LiteralPath (Join-Path $Root 'src/QuickLook.Next.RasterHost/RasterImagePublisher.cs') -Raw
if ($protocolText -notmatch 'MaxEdge = 96' -or
    $protocolText -notmatch 'Bgra.Length == Width \* Height \* 4' -or
    $builderText -notmatch 'cancellationToken.ThrowIfCancellationRequested\(\)' -or
    $builderText -match '\bFile\.|\bDirectory\.|TryDecode') {
    Add-Failure 'Current-image thumbnails must sample bounded existing pixels without opening or decoding another file.'
}
$hostServicesText = Get-Content -LiteralPath (Join-Path $appRoot "PreviewHostServices.cs") -Raw
$surfaceReceiverText = if (Test-Path $surfaceReceiverPath) { Get-Content -LiteralPath $surfaceReceiverPath -Raw } else { "" }
if ($rasterText -notmatch '(?s)surfacePublishGate.Release\(\);.*ImageThumbnailBuilder.Create.*sessions\.IsCurrent\(parent\).*SendAsync\(thumbnail, cancellationToken\)' -or
    $mainWindowText -notmatch '_hosts\.Attach\(surfaceReceiver, _imageRefresh, _imageDetail\);' -or
    $hostServicesText -notmatch 'Raster\.ImageThumbnailReceived\s*\+=\s*receiver\.OnImageThumbnailReceived' -or
    $surfaceReceiverText -notmatch 'void OnImageThumbnailReceived[\s\S]{0,240}?IsCurrentRequest\(message\.RequestId\)[\s\S]{0,180}?HasValidPixels\(\)') {
    Add-Failure 'Thumbnail sidecars must follow surface publication and retain cancellation/current-request validation.'
}
if ($sidecarText -notmatch '(?s)void Clear\(\).*?_previewThumbnail = null' -or
    $sidecarText -notmatch 'PreviewThumbnailFor\(path\) \?\? source') {
    Add-Failure 'Active surface thumbnails must clear on reset and take precedence over Shell cache batches.'
}

# Misses go to the host as an exact HANDLE. The App must not let the Shell generate them in-process.
$dispatcherText = Get-Content -LiteralPath (Join-Path $Root 'src/QuickLook.Next.RasterHost/RasterControlDispatcher.cs') -Raw
$neighborText = Get-Content -LiteralPath (Join-Path $appRoot 'NeighborThumbnailLoader.cs') -Raw
if ($mainWindowText -notmatch 'new NeighborThumbnailLoader\(\s*_hosts\.Raster, path => Task\.Run\(\(\) => ImagePrefetchController\.OpenNeighbor\(' -or
    $neighborText -notmatch '!file\.IsLocal\)\s*return null;[\s\S]*!_skipped\.Add\(\(file, edge\)\)[\s\S]*await _turn\.WaitAsync\(token\)[\s\S]*host\.MakeThumbnailAsync\(' -or
    $neighborText -match 'EnsureStarted' -or
    $dispatcherText -notmatch 'case PreviewNeighborThumbnail neighbor:\s*if \(TryAdoptSource\([\s\S]*MakeThumbnailAsync\([\s\S]*IsValidNeighbor\([\s\S]*thumbnails\.RunAsync\([\s\S]*PreviewNeighborThumbnailReady' -or
    $dispatcherText -notmatch 'Task BeginAsync\([^)]*\)\s*\{\s*thumbnails\.Cancel\(\);') {
    Add-Failure 'Missing filmstrip thumbnails must be made by RasterHost from local HANDLEs, once per file, and yield to an open.'
}

# Only a file grid may start the host for pictures, and only for files that are on this computer.
$tilesText = Get-Content -LiteralPath (Join-Path $appRoot 'FileTileLoader.cs') -Raw
if ($tilesText -notmatch 'MaxTiles = 128;' -or
    $tilesText -notmatch 'LoadAsync\(ThumbnailFileSnapshot file, CancellationToken token\)\s*\{\s*if \(!file\.IsLocal\)\s*return null;' -or
    $tilesText -match '\bFile\.(Open|Read|Exists|Get)|new\s+FileInfo|CloudFileStatus' -or
    $mainWindowText -notmatch 'NativeThumbnailPriority\.Background, cacheOnly: true, token\);\s*var fileTiles = new FileTileLoader<' -or
    $protocolText -notmatch 'TileEdge = 256' -or
    $dispatcherText -notmatch 'neighbor\.Edge is 0 or \(>= 16 and <= PreviewImageThumbnail\.TileEdge\)') {
    Add-Failure 'Pictures for file grids must stay bounded, use the Shell cache only, and never read a cloud placeholder.'
}

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "Thumbnail priority guard failed:" -ForegroundColor Red
    foreach ($failure in $failures) {
        Write-Host " - $failure" -ForegroundColor Red
    }
    exit 1
}

Write-Host "thumbnail priority guard passed" -ForegroundColor Green
