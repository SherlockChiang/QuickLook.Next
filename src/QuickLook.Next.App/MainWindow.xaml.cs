using System.Diagnostics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

public sealed partial class MainWindow : Window, IPreviewNavigationTarget
{
    private readonly PreviewCleanup _reset;
    private readonly PreviewContentView _contentView;
    private readonly PreviewChromePresenter _chrome;
    private readonly PreviewNavigationWorkflow _navigation;
    private readonly CloudPreviewController _cloudPreview;
    private readonly CloudThumbnailWorkflow _cloudThumbnail;
    private readonly PreviewErrorPresenter _errorPresenter;
    private readonly PreviewPresentationController _presentation;

    private readonly NativeBridge _native = new();
    private readonly PreviewContentLoader _contentLoader;
    private readonly PreviewInputPreparer _inputs;
    private readonly PreviewWindowController _windowController;
    private readonly PreviewDisplayTracker _previewDisplayTracker;
    private readonly TitleBarInsetController _titleBarInsetController;
    private readonly TextPreviewPresenter _textPresenter;
    private readonly ListingPreviewPresenter _listingPresenter;
    private readonly RasterPreviewPresenter _rasterPresenter;
    private readonly AnimatedImagePreviewPresenter _animatedImagePresenter;
    private readonly ImageWaveformPresenter _imageWaveformPresenter;
    private readonly PreviewInfoRailPresenter _infoRail;
    private readonly ImageSidecarController _imageSidecarController;
    private readonly ExifPreviewPresenter _exifPresenter;
    private readonly PreviewPagerBar _pagerBar;
    private readonly PdfPreviewPresenter _pdfPresenter;
    private readonly PdfViewInput _pdfInput;
    private readonly PdfTextSelection _pdfText;
    private readonly PdfSidePanel _pdfSide;
    private readonly PdfThumbnailController _pdfThumbnails;
    private readonly PdfOutlineController _pdfOutline;
    private readonly OfficePreviewPresenter _officePresenter;
    private readonly MediaPreviewPresenter _mediaPresenter;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _statusTimer;
    private Compositor? _compositor;
    private readonly PreviewHostServices _hosts;
    private readonly PreviewCoordinator _previewCoordinator = new();
    private PreviewKeyboardHook? _previewKeyboardHook;
    private readonly ShellNavigationController _shellNavigation;
    private UiThreadWatchdog? _uiWatchdog;
    private readonly PreviewSession _previewSession;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private FileProbe? _currentProbe => _previewCoordinator.CurrentProbe;
    private bool _currentPreviewWasCloudPlaceholder => _previewCoordinator.MayRequireHydration;
    private readonly PreviewPanelController _panelController;
    private bool _isStarted;
    private readonly PreviewShutdown _shutdown;
    private readonly PreviewSearchController _search;
    private readonly PreviewWindowLayout _layout;
    private readonly PreviewImageInput _imageInput;
    private readonly ImageCompareController _compare;
    private readonly ImageCopyController _imageCopy;
    private readonly ImageSaveCommand _imageSave;
    private readonly PreviewDialogs _dialogs;
    private readonly PreviewFileActions _files;
    private readonly PreviewFileTransfer _transfer;
    private readonly ArchiveEntryExports _archiveExports = new(new Lazy<string>(ArchiveExportFolder.Find));
    private readonly ArchiveExtractCommand _extract;
    private readonly ListingRowTransfer _listingRows;
    private readonly PreviewShare _share;
    private readonly PreviewErrorController _errors;
    private readonly PreviewAppearanceController _appearance;
    private readonly PreviewRevealView _revealView;
    private readonly PreviewRevealController _reveal;
    private readonly PreviewKeyboardRouter _keyboard;
    private readonly PreviewTrayShellController _trayShell;
    private readonly HdrDisplayCapabilityTracker _hdrDisplayCapability = new();
    private bool _hdrDisplayTrackingAttached;
    private readonly ImageRefreshController _imageRefresh;
    private readonly ImageDetailController _imageDetail;

    // Show the top status text (file name / errors) only while debugging; normal use is chromeless.
    private const bool ShowStatusBar = false;

    public MainWindow()
    {
        _previewSession = _previewCoordinator.Session;
        _inputs = new PreviewInputPreparer(_native);
        InitializeComponent();
        _navigation = new PreviewNavigationWorkflow(
            _previewCoordinator, this, action => DispatcherQueue.TryEnqueue(() => action()));
        _windowController = new PreviewWindowController(
            this,
            () => WinRT.Interop.WindowNative.GetWindowHandle(this),
            () => _trayShell is null || !_trayShell.IsSettingsWindowOpen
                ? PreviewWindowPolicy.ParseLevel(AppSettings.Current.PreviewWindowLevel, _navigation.IsPinned)
                : PreviewWindowLevel.Standard);
        _layout = new PreviewWindowLayout(
            this, RootGrid, AppTitleBar, _windowController, () => _reveal?.IsVisible == true, () => _reveal?.IsRevealPending == true,
            () => SelectedFiles.RowHeight);
        _hosts = new PreviewHostServices(DispatcherQueue, _previewCoordinator, _layout.GetRasterDecodeTargetSize);
        var pdfTextController = new PdfTextController(_hosts.LoadPdfTextDocumentAsync);
        var pdfDocument = new PdfDocumentSource(_hosts);
        _presentation = new PreviewPresentationController(_previewCoordinator, pdfTextController, pdfDocument);
        _errors = new PreviewErrorController(_previewCoordinator);
        _dialogs = new PreviewDialogs(RootGrid);
        _transfer = new PreviewFileTransfer(_previewSession,
            () => _dialogs.IsOpen || Slideshow.Active || _reveal?.IsVisible != true,
            () => _previewCoordinator.ArchiveEntry as ArchiveEntryHandoff, _archiveExports, ShowStatus);
        _extract = new ArchiveExtractCommand(_transfer, () => WinRT.Interop.WindowNative.GetWindowHandle(this), ShowStatus);
        FileCommands.Extract = _extract;
        _share = new PreviewShare(this, _transfer, ShowStatus);
        FileCommands.Share = _share;
        _transfer.Lift = new FileDragLift(
            DragLift, DragGhost, scale => MouseMotion.Position(_layout.WindowHandle, scale), () => PrefersReducedMotion);
        ShareTray.Attach(_layout, AppTitleBar, () => PrefersReducedMotion);
        _transfer.ShareTray = ShareTray;
        _transfer.ShareRequested = offer => _ = _share.ShowAsync(offer);
        _transfer.Attach(FileGrip);
        ToolTipService.SetToolTip(FileGrip, UiStrings.Get("DragOriginal"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FileGrip, UiStrings.Get("DragOriginal"));
        new PreviewFileDrop(_navigation, _previewSession, _dialogs, _transfer).Attach(RootGrid);
        ConfigureControlLabels();
        var thumbnailScheduler = new NativeThumbnailScheduler(_native);
        var folderCache = new FolderListingCache(_native.TryPreviewFolderListing);
        _panelController = CreatePreviewPanelController();
        _infoRail = CreatePreviewInfoRailPresenter();

        _appearance = new PreviewAppearanceController(
            this,
            RootGrid,
            _layout,
            DispatcherQueue,
            () => AppSettings.Current.Animation,
            () => _contentView?.RefreshPalette(),
            () =>
            {
                _trayShell?.ApplyWindowIcon();
                _trayShell?.RefreshTrayIcon();
            });
        var childResources = new PreviewChildResourceLoader(
            _previewCoordinator, thumbnailScheduler, _hosts.EnsureParserStartedAsync,
            () => _hosts.Parser, OpenListingChildAsync,
            status => { if (_listingPresenter?.History.SkipsUnreadable != true) ShowStatus(status); });
        _previewDisplayTracker = new PreviewDisplayTracker(
            DispatcherQueue, _layout.GetAppWindow, () => _layout.IsFullscreen, OnPreviewDisplayChanged);

        _textPresenter = CreateTextPreviewPresenter();
        _rasterPresenter = new RasterPreviewPresenter(PreviewRoot, RasterFallbackImage, ImageZoomText)
        {
            ZoomPresetChanged = ApplyZoomPreset,
        };
        _imageRefresh = new ImageRefreshController(
            _previewSession, _lifetimeCts.Token, () => _hosts.Raster,
            () => _reveal?.IsVisible == true && _reveal?.IsRevealPending != true && PreviewRoot.Visibility == Visibility.Visible
                && _rasterPresenter.HasSurface && string.Equals(_currentProbe?.Kind, "image", StringComparison.OrdinalIgnoreCase),
            () => _imageDetail?.Handles(_previewSession.CurrentRequestId) == true
                ? null
                : _rasterPresenter.LargerDecodeTarget());
        _imageDetail = new ImageDetailController(
            _previewSession, _lifetimeCts.Token, () => _hosts.Raster, _rasterPresenter);
        _imageDetail.Unavailable += () => _ = _imageRefresh.ScheduleZoomAsync();
        _rasterPresenter.ViewChanged += () =>
        {
            _ = _imageDetail.ScheduleAsync();
            _ = _imageRefresh.ScheduleZoomAsync();
        };
        _imageWaveformPresenter = new ImageWaveformPresenter(ImageWaveformPanel, ImageWaveformImage);
        _animatedImagePresenter = new AnimatedImagePreviewPresenter(
            AnimatedImagePreviewRoot,
            AnimatedImagePreviewImage,
            AnimatedImageBackdrop,
            ImageZoomText)
        {
            WaveformChanged = waveform => _imageWaveformPresenter.Show(waveform),
            ZoomPresetChanged = ApplyZoomPreset,
        };
        ComparedImage.Attach(
            _hosts.Comparison, _inputs, _layout.GetRasterDecodeTargetSize,
            () =>
            {
                EnsureCompositor();
                return _compositor;
            },
            _lifetimeCts.Token);
        _imageInput = new PreviewImageInput(
            RootGrid, PreviewContentHost, PreviewRoot, AnimatedImagePreviewRoot, ImageFilmstrip, ImageFilmstripList,
            _rasterPresenter, _animatedImagePresenter, ComparedImage, _layout, PreviewInfoRail);
        ShownImagePixels? CaptureImage()
            => ShownImagePixels.Capture(_previewSession, _imageInput, _animatedImagePresenter, () => _hosts.Raster);
        _imageCopy = new ImageCopyController(
            _previewSession, _lifetimeCts.Token, CaptureImage, () => WinRT.Interop.WindowNative.GetWindowHandle(this), ShowStatus);
        _imageSave = new ImageSaveCommand(
            _lifetimeCts.Token, _transfer, CaptureImage, () => WinRT.Interop.WindowNative.GetWindowHandle(this), ShowStatus);
        // A thumbnail shows the first frame, so animated images are welcome here.
        var neighborThumbnails = new NeighborThumbnailLoader(
            _hosts.Raster, path => Task.Run(() => ImagePrefetchController.OpenNeighbor(_native, path, reducedMotion: true, allowPdf: true)));
        Task<NativeRasterImage?> LoadStoredThumbnail(string path, int size, CancellationToken token)
            => thumbnailScheduler.LoadAsync(path, size, NativeThumbnailPriority.Background, cacheOnly: true, token);
        var fileTiles = new FileTileLoader<Microsoft.UI.Xaml.Media.ImageSource>(
            LoadStoredThumbnail, _hosts.Raster.EnsureStartedAsync, neighborThumbnails.LoadAsync,
            (path, token) => new VideoFrameReader(path).ReadThumbnailAsync(FileTiles.Edge, token), PreviewHeroPresenter.CreateBitmapSource);
        _imageSidecarController = new ImageSidecarController(
            ImageFilmstripList,
            ImageFilmstrip,
            DispatcherQueue,
            folderCache.Get,
            ShellNavigationController.IsImagePath,
            _previewSession.IsCurrentContent,
            LoadStoredThumbnail,
            neighborThumbnails.LoadAsync,
            PreviewHeroPresenter.CreateBitmapSource);
        _files = new PreviewFileActions(
            _previewSession, _dialogs, _imageSidecarController,
            path => _navigation.OpenWindowAsync(path), _navigation.CloseAsync, ShowStatus,
            () => WinRT.Interop.WindowNative.GetWindowHandle(this), () => _previewCoordinator.HasArchiveEntry, _transfer);
        _shellNavigation = new ShellNavigationController(
            _previewCoordinator, _native, folderCache.Get, _imageSidecarController,
            () => WinRT.Interop.WindowNative.GetWindowHandle(this),
            path => _navigation.OpenWindowAsync(path));
        SelectedFiles.Attach(_previewSession, _layout, _shellNavigation, _imageSidecarController, FileIndex);
        _exifPresenter = CreateExifPreviewPresenter();

        _pagerBar = new PreviewPagerBar(
            PagerBar, PageTurnGroup, PreviousPageButton, NextPageButton, PageIndicatorText, PageZoomGroup, PageZoomResetButton);
        _pdfPresenter = CreatePdfPreviewPresenter();
        _pdfText = new PdfTextSelection(
            pdfDocument, _pdfPresenter, PdfScrollViewer, PdfPagesView, PdfSelectionMark, DispatcherQueue, ShowStatus);
        _pdfInput = new PdfViewInput(PdfScrollViewer, PdfPagesPanel, _pdfPresenter, _pdfText);
        _pdfSide = new PdfSidePanel(_pdfPresenter, PdfSideBorder, PreviewContentHost, PdfScrollViewer, PagerBar, _pagerBar);
        _pdfThumbnails = new PdfThumbnailController(
            _pdfPresenter, _pdfSide, PdfPages, PdfPagesButton,
            _hosts.Raster.CanDrawPageThumbnails, _hosts.Raster.DrawPageThumbnailAsync);
        _pdfOutline = new PdfOutlineController(
            pdfDocument, _pdfPresenter, _pdfSide, PdfOutline, PdfOutlineButton, ShowStatus);
        PagerBar.PointerMoved += (_, _) => _pdfText.Prepare();
        _officePresenter = CreateOfficePreviewPresenter(childResources);
        _revealView = new PreviewRevealView(
            _previewSession, _appearance, PreviewContentHost, ErrorPanel, ErrorText, LoadingRing, StatusText);
        _search = new PreviewSearchController(
            _previewSession, pdfTextController, _textPresenter, _pdfPresenter,
            _revealView.AnnounceLifecycle,
            new(TextSearchBar, TextSearchBox, TextSearchCountText, TextSearchPreviousButton, TextSearchNextButton),
            new(PdfSearchBar, PdfSearchBox, PdfSearchCountText, PdfSearchPreviousButton, PdfSearchNextButton),
            PdfSearchProgressRing, PdfSearchStatusText, PdfCopyPageTextButton, PdfMatchContext,
            new PdfSearchHighlights(pdfTextController, _pdfPresenter, _pdfText, PdfSearchMarks, PdfCurrentMark));
        _mediaPresenter = new MediaPreviewPresenter(
            MediaPreviewPanel, MediaBar, AudioWaveform, _hosts.Raster, ShowStatus, _layout.ToggleFullscreen);
        var frameCopy = new VideoFrameCopyController(
            _previewSession, () => WinRT.Interop.WindowNative.GetWindowHandle(this), ShowStatus);
        MediaBar.CopyRequested += (reader, position, facts) => _ = frameCopy.CopyAsync(reader, position, facts);
        _compare = new ImageCompareController(
            _previewCoordinator, _rasterPresenter,
            new(ImagePanes, ComparedImage, CompareCaptionRow, CompareCaption, ImagePreviewToolbar, CompareImagesButton),
            _shellNavigation, _imageSidecarController, _layout, _infoRail, ShowStatus, _revealView.AnnounceLifecycle);
        FileIndex.Attach(fileTiles, _shellNavigation, _compare, _transfer, _layout, _mediaPresenter.PauseCovered);
        _imageSidecarController.ComparedPath = () => _compare.OtherPath;
        _imageInput.CompareRequested = () => _ = _compare.ToggleAsync();
        _imageInput.Selection = new ImageSelectionController(
            ImageSelection, PreviewContentHost, _imageInput, _rasterPresenter, _animatedImagePresenter,
            _imageCopy.CopyAsync, _imageSave.RunAsync, UpdateImageAnimationPlaybackButton, _revealView.AnnounceLifecycle);
        _imageInput.Selection.AttachDrag(PreviewRoot);
        _imageInput.Selection.AttachDrag(AnimatedImagePreviewRoot);
        _imageInput.Text = new ImageTextController(
            RecognizedText, PreviewContentHost, _imageInput, _rasterPresenter, _animatedImagePresenter,
            _previewSession, _lifetimeCts.Token, () => _hosts.Raster, ShowStatus, _revealView.AnnounceLifecycle);
        _imageInput.CopyRequested = () =>
        {
            if (!_imageInput.Text.TryCopy())
                _ = _imageInput.Selection.CopyAsync();
        };
        FileCommands.Backgrounds = new ImageBackgroundController(
            [_rasterPresenter, _animatedImagePresenter, ComparedImage.Image],
            ImageBackgroundButton, ImageToolbarActions, ImagePreviewToolbar, _hosts.Raster, _lifetimeCts.Token,
            name =>
            {
                ShowStatus(name);
                _revealView.AnnounceLifecycle(
                    PreviewContentHost, name, AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent);
            });
        _imageInput.BackgroundRequested = FileCommands.Backgrounds.ShowNext;
        FileCommands.Attach(
            _files, _dialogs, _imageInput, _compare, _mediaPresenter, _pdfText, _imageInput.CopyRequested,
            keep => _rasterPresenter.KeepView = _animatedImagePresenter.KeepView = keep, AppTitleBar,
            PreviewContentHost, ListingPanel, [PreviewRoot, AnimatedImagePreviewRoot, ImageSelection, RecognizedText, PdfScrollViewer, OfficeScrollViewer,
                TextPreviewContainer, FileCard, TablePreviewContainer, MediaPreviewPanel, AudioWaveform]);
        FileCard.OpenWithRequested += () => _ = _files.OpenAsync(_previewSession.CurrentPath, chooseApp: true);
        _contentLoader = new PreviewContentLoader(_native, _mediaPresenter.PrepareAsync);
        _listingPresenter = CreateListingPreviewPresenter(folderCache, childResources);
        _listingPresenter.AttachBrowser(
            new ListingHistory(_previewSession, _listingPresenter, _navigation.OpenWindowAsync, () => _previewCoordinator.HasArchiveEntry),
            ListingBack, ListingForward, ListingTiles, ListingDetails,
            (listing, row, token) => childResources.LoadTileAsync(listing, row, fileTiles, token),
            () => _contentView!.RevealPassedListing());
        _shellNavigation.Listing = _listingPresenter.History;
        _listingRows = new ListingRowTransfer(
            _previewSession, _transfer, _extract, _archiveExports, _listingPresenter, childResources.OpenArchiveAsync, DragCount, ShowStatus,
            ListingListView, ListingTiles);
        _listingPresenter.Transfer = _listingRows;

        _reveal = new PreviewRevealController(
            _previewCoordinator, _native, _windowController, _layout,
            _navigation.ToggleGuard, _shellNavigation, _textPresenter, _revealView,
            EnsureCompositor, _hosts.SetBackgroundEfficiency, () => _keyboard?.ResetCloseQueue(), TryShowErrorPreview);
        _chrome = new PreviewChromePresenter(
            this, _previewCoordinator, _infoRail,
            new(PreviewTitleText, PreviewMetaText, PreviewKindPillText, StatusText),
            InfoDetailsList,
            ImageZoomText,
            ApplyZoomPreset);
        _officePresenter.PageCountResolved += _chrome.UpdateOfficePageCount;
        _contentView = CreateContentView(thumbnailScheduler);
        _cloudPreview = new CloudPreviewController(
            _previewSession, _dialogs.ConfirmCloudHydrationAsync,
            () => _reveal?.Reveal(activate: false, finalContent: false),
            (session, ready) => _presentation.PresentCloudMetadata(_contentView, session, ready),
            StatusText, CloudProgressPanel, CloudProgressText, CloudProgressBar);
        _cloudThumbnail = new CloudThumbnailWorkflow(
            _previewSession, _hosts.GetCloudThumbnailAsync, AttachCloudThumbnail, RevealCloudThumbnail);
        _errorPresenter = new PreviewErrorPresenter(
            _errors, _contentView.ShowError, ErrorText, ErrorActionsPanel, ErrorRetryButton, ErrorOpenFileButton);
        _reset = new PreviewCleanup(
            _imageRefresh.Clear, _imageDetail.Clear, _cloudPreview.ResetCloudProgressUi, pdfDocument.Clear, _pdfText.End, _pdfThumbnails.End, _pdfOutline.End,
            _search.ResetTextSearchUi, _search.ResetPdfSearchUi, _contentView.ResetUnlessHeld,
            () => _compare.End(restoreWindow: false), _imageInput.Selection.End, _imageInput.Text.End, FileCommands.Dismiss, _listingRows.Reset, UpdateImageAnimationPlaybackButton);
        _keyboard = new PreviewKeyboardRouter(
            _dialogs,
            _search,
            _pagerBar,
            _imageInput,
            _shellNavigation,
            _compare, Slideshow, SelectedFiles, FileIndex,
            () => _reveal.IsActiveForClose,
            () => PreviewKeyboardPolicy.IsImagePreviewActive(
                _imageInput.Active is not null,
                _search.PdfPreviewVisible,
                _currentProbe?.Kind,
                ShellNavigationController.IsImagePath(_previewSession.ActivePath)),
            GetActivePages,
            (key, control, shift, repeat) => _pdfText.TryHandleKey(key, control, shift, repeat)
                || _pdfThumbnails.TryHandleKey(key, control, shift, repeat)
                || _pdfOutline.TryHandleKey(key, control, shift, repeat) || _pdfPresenter.TryHandleKey(key, control, shift),
            _pdfText.TryClear, _listingPresenter, _mediaPresenter,
            command => (command == FileKeyCommand.Open && (_imageInput.Selection.TryAccept() || _imageInput.Text.TryCopy())) || FileCommands.TryRun(command), _navigation.QueueCloseIntent, ListingPanel, ErrorPanel);
        _shutdown = new PreviewShutdown(_lifetimeCts, _navigation.StopAsync, new PreviewCleanup(
            _previewDisplayTracker.Stop, _hdrDisplayCapability.Dispose,
            () => _uiWatchdog?.Dispose(), () => _trayShell?.RemoveTrayIcon(),
            () => _previewKeyboardHook?.Dispose(), _native.Stop, _hosts.Stop));
        _trayShell = new PreviewTrayShellController(
            RootGrid,
            () => WinRT.Interop.WindowNative.GetWindowHandle(this),
            _layout,
            _windowController,
            _native,
            () => _reveal.IsVisible,
            () => _reveal.ShowWindow(activate: true),
            message => StatusText.Text = message,
            _shutdown.StopAsync,
            ApplyPreviewSettings,
            _navigation.Post);

        // Subscribe only after the presenters and their navigation callbacks are ready.
        AttachPreviewEvents();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleDragArea);
        _titleBarInsetController = new TitleBarInsetController(this, AppTitleBar);
        Title = UiStrings.AppName;
        _appearance.Attach();
        AttachWindowEvents();
        _listingPresenter.UpdateSortHeaders();
    }

    private PreviewContentView CreateContentView(NativeThumbnailScheduler thumbnailScheduler)
    {
        var documents = new PreviewDocumentRenderer(
            _previewSession, _reveal, _pdfPresenter, _textPresenter,
            CreateTablePreviewPresenter(), _officePresenter,
            _listingPresenter, CreateFileCardPresenter(thumbnailScheduler),
            CreateHeroPresenter(thumbnailScheduler), _mediaPresenter);
        var sidecars = new ImageSidecarScheduler(
            DispatcherQueue, _previewSession, () => _currentPreviewWasCloudPlaceholder,
            _hosts.Raster, _imageSidecarController, _exifPresenter);
        PreviewImageRenderer images = CreateImageRenderer(sidecars);
        return new PreviewContentView(_chrome, _panelController, _layout, _reveal, documents, images)
        {
            PassesListing = () => _listingPresenter.History.PassesThrough,
        };
    }

    private FileCardPresenter CreateFileCardPresenter(NativeThumbnailScheduler thumbnailScheduler)
        => new(
            _previewSession, thumbnailScheduler, () => _currentPreviewWasCloudPlaceholder,
            () => _hosts.Parser, () => _layout.RasterizationScale, FileCard);

    private PreviewHeroPresenter CreateHeroPresenter(NativeThumbnailScheduler thumbnailScheduler)
        => new PreviewHeroPresenter(
            DispatcherQueue,
            _previewSession,
            thumbnailScheduler,
            () => _currentPreviewWasCloudPlaceholder,
            () => _hosts.EnsureParserStartedAsync(),
            () => _hosts.Parser,
            ListingPanel,
            ListingHeroFrame,
            ListingHeroImage,
            ListingFolderHeroIcon,
            ListingArchiveHeroIcon,
            TextPreviewContainer,
            TextHeroPanel,
            TextHeroFrame,
            TextHeroImage,
            TextHeroTitle,
            TextHeroSubtitle);

    private PreviewImageRenderer CreateImageRenderer(ImageSidecarScheduler sidecars)
    {
        var prefetch = new ImagePrefetchController(
            _previewSession, _lifetimeCts.Token, _hosts.Raster, _shellNavigation.PeekImageAsync,
            path =>
            {
                bool reducedMotion = PrefersReducedMotion;
                return Task.Run(() => ImagePrefetchController.OpenNeighbor(_native, path, reducedMotion));
            },
            _layout.GetRasterDecodeTargetSize);
        return new PreviewImageRenderer(
            _previewSession, DispatcherQueue, _rasterPresenter, _animatedImagePresenter, _imageWaveformPresenter,
            _imageRefresh, sidecars, prefetch, UpdateImageAnimationPlaybackButton);
    }

    private void ConfigureControlLabels()
    {
        static void LabelButton(Button button, string name)
        {
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
        }

        TextSearchBox.PlaceholderText = UiStrings.TextSearchPlaceholder;
        AutomationProperties.SetName(CloudProgressPanel, UiStrings.CloudProgressAccessibleName);
        AutomationProperties.SetName(CloudProgressBar, UiStrings.CloudProgressAccessibleName);
        AutomationProperties.SetName(TextSearchBox, UiStrings.TextSearchAccessibleName);
        LabelButton(TextSearchPreviousButton, UiStrings.TextSearchPreviousMatch);
        LabelButton(TextSearchNextButton, UiStrings.TextSearchNextMatch);
        LabelButton(TextSearchCloseButton, UiStrings.TextSearchClose);
        PdfSearchBox.PlaceholderText = UiStrings.PdfSearchPlaceholder;
        AutomationProperties.SetName(PdfSearchBox, UiStrings.PdfSearchAccessibleName);
        LabelButton(PdfSearchPreviousButton, UiStrings.PdfSearchPreviousMatch);
        LabelButton(PdfSearchNextButton, UiStrings.PdfSearchNextMatch);
        LabelButton(PdfCopyPageTextButton, UiStrings.PdfCopyPageText);
        LabelButton(PdfSearchCloseButton, UiStrings.PdfSearchClose);
        AutomationProperties.SetName(PdfPagesButton, UiStrings.Get("PdfPages"));
        ToolTipService.SetToolTip(PdfPagesButton, UiStrings.Get("PdfPages") + " (P)");
        AutomationProperties.SetName(PdfOutlineButton, UiStrings.Get("PdfOutline"));
        ToolTipService.SetToolTip(PdfOutlineButton, UiStrings.Get("PdfOutline") + " (O)");
        ErrorCopyDiagnosticsText.Text = UiStrings.CopyDiagnostics;
        LabelButton(ErrorCopyDiagnosticsButton, UiStrings.CopyDiagnostics);
        ZoomFit.Content = UiStrings.FitZoom;
        ToolTipService.SetToolTip(RotateImageButton, UiStrings.Get("RotateImageTooltip"));
        ToolTipService.SetToolTip(CompareImagesButton, UiStrings.Get("CompareImagesTooltip"));
        InfoDetailsList.ShowStatus = ExifDetailsList.ShowStatus = FileCard.ShowStatus = ShowStatus;
    }

    private PreviewPanelController CreatePreviewPanelController()
        => new PreviewPanelController(
            ImagePanes,
            PreviewRoot,
            AnimatedImagePreviewRoot,
            PdfScrollViewer,
            PagerBar,
            PdfSearchBar,
            PdfDocumentStatePanel,
            TextPreviewContainer,
            FileCard,
            TablePreviewContainer,
            OfficeScrollViewer,
            OfficeCoveragePanel,
            MediaPreviewPanel,
            ListingPanel,
            ErrorPanel,
            PreviewInfoRail,
            ImagePreviewToolbar,
            ImageFilmstrip,
            OfficePagesPanel);

    private PreviewInfoRailPresenter CreatePreviewInfoRailPresenter()
        => new PreviewInfoRailPresenter(
            _panelController, PreviewContentHost, CompactInfoRailToggle, InfoOpenFileLocationButton,
            new(InfoTabButton, InfoDetailsPanel),
            new(ExifTabButton, ExifDetailsPanel));

    private TextPreviewPresenter CreateTextPreviewPresenter()
        => new TextPreviewPresenter(
            TextPreviewBlock,
            TextScrollViewer,
            TextListView,
            MarkdownListView,
            TextPreviewContainer,
            MarkdownOutlinePanel,
            MarkdownOutlineList,
            () => RootGrid.ActualTheme,
            _appearance.GetHighContrastPalette);

    private TablePreviewPresenter CreateTablePreviewPresenter()
        => new TablePreviewPresenter(
            TableScrollViewer,
            TableTitleText,
            TableSummaryText,
            TableGrid,
            TableSheetTabsScroller,
            TableSheetTabsPanel,
            () => RootGrid.ActualTheme,
            _appearance.GetHighContrastPalette);

    private OfficePreviewPresenter CreateOfficePreviewPresenter(PreviewChildResourceLoader childResources)
        => new OfficePreviewPresenter(
            OfficeScrollViewer,
            OfficePagesPanel,
            OfficeCoveragePanel,
            OfficeCoverageText,
            _pagerBar,
            _appearance.GetHighContrastPalette,
            childResources.LoadOfficeLayoutImageAsync,
            childResources.LoadOfficePagesAsync);

    private ExifPreviewPresenter CreateExifPreviewPresenter()
        => new ExifPreviewPresenter(
            ExifDetailsList,
            ExifScrollViewer,
            ExifEmptyPanel,
            ExifUnavailableText,
            ExifGoogleMapsButton,
            StatusText,
            StatusBar);

    private PdfPreviewPresenter CreatePdfPreviewPresenter()
        => new PdfPreviewPresenter(
            PdfScrollViewer,
            PdfPagesPanel,
            _pagerBar,
            PdfDocumentStatePanel,
            PdfDocumentStateText,
            DispatcherQueue,
            () => _compositor,
            () => _hosts.Raster);

    private Task OpenListingChildAsync(string path, ArchiveEntryHandoff? entry)
        => _listingPresenter.OpenChildAsync(path, entry);

    private ListingPreviewPresenter CreateListingPreviewPresenter(FolderListingCache folderCache, PreviewChildResourceLoader childResources)
        => new ListingPreviewPresenter(
            ListingTools,
            ListingEmptyPanel, ListingEmptyIcon, ListingEmptyMessage, ListingClearFilter,
            ListingListView,
            ListingNameHeader,
            ListingModifiedHeader,
            ListingTypeHeader,
            ListingSizeHeader,
            folderCache.Get,
            () => _previewSession.Generation,
            () => _previewSession.Token,
            generation => _previewSession.IsCurrent(generation, _previewSession.Token),
            childResources.PreviewListingItemAsync,
            childResources.LoadListingIconAsync);

    private void AttachPreviewEvents()
    {
        _imageInput.Attach(_transfer);
        _search.Attach();
        _search.AttachPdfLayout(PreviewContentHost, PagerBar, _pdfSide);
        Slideshow.Attach(SelectedFiles, RootGrid, _previewSession, _layout, _shellNavigation,
            () => !_dialogs.IsOpen && _currentProbe?.Kind == "image" && !_reveal.IsRevealPending,
            SetSlideshow, ShowStatus);
        _dialogs.Opening += Slideshow.Pause;
        _mediaPresenter.MediaFailed += OnMediaPreviewFailed;
        _mediaPresenter.DetailsKnown += OnMediaDetailsKnown;
        _mediaPresenter.HoldExpired += () => _reveal.BeginTransition();
        _layout.FullscreenChanged += _mediaPresenter.FollowFullscreen;
        var surfaceReceiver = new PreviewSurfaceReceiver(
            _previewCoordinator,
            _imageRefresh,
            _imageDetail,
            () =>
            {
                EnsureCompositor();
                return _compositor;
            },
            () => _pdfPresenter,
            () => _rasterPresenter,
            () => _imageWaveformPresenter,
            () => _imageSidecarController,
            StatusText,
            PreviewContentHost,
            TryShowErrorPreview,
            _revealView.AnnounceLifecycle);
        _hosts.Attach(surfaceReceiver, _imageRefresh, _imageDetail);
    }

    private void SetSlideshow(bool active)
    {
        if (active)
        {
            _compare.End();
            _imageInput.Selection?.End();
            _imageInput.Text?.End();
            FileCommands.Dismiss();
        }
        _infoRail.SetSlideshow(active);
        FileCommands.Backgrounds.Slideshow = active;
        _imageSidecarController.SetSlideshow(active);
    }

    private void AttachWindowEvents()
    {
        _previewKeyboardHook = new PreviewKeyboardHook(
            WinRT.Interop.WindowNative.GetWindowHandle(this),
            _keyboard.ShouldHandleSpaceAsClose,
            _keyboard.CloseFromKeyboard,
            _keyboard.TryHandleWindowEscape,
            _keyboard.TryHandleWindowKey,
            (delta, x, y, controlDown) => !FileIndex.IsOpen && (_imageInput.OnWindowMouseWheel(delta, x, y, controlDown)
                || (controlDown && _pdfInput.ZoomFromWindow(delta, x, y))))
        {
            OnAltArrow = (key, repeat) => _keyboard.TryListingHistory(key, repeat, null),
        };
        PreviewRoot.SizeChanged += OnRootSizeChanged;
        AnimatedImagePreviewRoot.SizeChanged += OnAnimatedImageRootSizeChanged;
        PreviewContentHost.SizeChanged += OnPreviewContentHostSizeChanged;
        _mediaPresenter.CloseRequested += _keyboard.CloseFromKeyboard;
        RootGrid.GettingFocus += _keyboard.OnRootGridGettingFocus;
        RootGrid.PreviewKeyDown += _keyboard.OnRootGridPreviewKeyDown;
        RootGrid.KeyDown += _keyboard.OnRootGridKeyDown;
        foreach (ScrollViewer pages in new[] { PdfScrollViewer, OfficeScrollViewer })
        {
            pages.AddHandler(
                UIElement.KeyDownEvent,
                new Microsoft.UI.Xaml.Input.KeyEventHandler(_keyboard.OnPagesScrollViewerKeyDown),
                handledEventsToo: true);
        }
        var appWindow = _layout.GetAppWindow();
        appWindow.Closing += (sender, args) =>
        {
            // A window close dismisses the preview. Tray Exit stops the background app.
            args.Cancel = true;
            _ = _navigation.CloseAsync();
        };
        FileCommands.PinChanged += pinned =>
        {
            _navigation.SetPinned(pinned);
            _windowController.ApplyConfiguredLevel(_reveal.IsVisible);
        };
        var focusLoss = new PreviewFocusLossController(
            _previewSession,
            action => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => action()),
            () => new PreviewFocusState(
                AppSettings.Current.ClosePreviewOnFocusLoss, _reveal.IsVisible,
                _dialogs.IsOpen || _files.IsChoosingApp || _transfer.Dragging || _share.IsOpen || _extract.IsOpen || _imageSave.IsOpen, _trayShell.IsSettingsWindowOpen, _navigation.IsPinned),
            _navigation.QueueCloseIntent);
        Activated += (_, args) => focusLoss.OnActivationChanged(args.WindowActivationState != WindowActivationState.Deactivated);
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                Slideshow.Pause();
            else
            {
                _share.OnActivated();
                FileIndex.Refresh();
            }
        };
        appWindow.Changed += (_, args) =>
        {
            if (args.DidPositionChange && !_lifetimeCts.IsCancellationRequested)
                RefreshHdrDisplayCapability();
        };
        RootGrid.Loaded += (_, _) =>
        {
            if (RootGrid.XamlRoot is { } xamlRoot)
                xamlRoot.Changed += OnXamlRootChanged;
            if (!_hdrDisplayTrackingAttached)
            {
                _hdrDisplayCapability.CapabilityChanged += OnHdrDisplayCapabilityChanged;
                _hdrDisplayTrackingAttached = true;
            }
            RefreshHdrDisplayCapability();
        };
        Closed += (_, _) => _share.Reset();
        Closed += async (_, _) => await _shutdown.StopAsync();
    }

    private void ApplyPreviewSettings()
    {
        if (PrefersReducedMotion)
            _animatedImagePresenter?.PausePlayback();
        UpdateImageAnimationPlaybackButton();
        _textPresenter.ApplyTextPreferences(
            AppSettings.Current.TextWrapping,
            AppSettings.Current.TextSize,
            AppSettings.Current.TextLineNumbers);
    }

    public async Task StartBackgroundAsync()
    {
        if (_isStarted || _lifetimeCts.IsCancellationRequested) return;
        _isStarted = true;

        DiagLog.Write("App", $"background start; pid={Environment.ProcessId}");
        _uiWatchdog ??= new UiThreadWatchdog(DispatcherQueue);
        _hosts.SetBackgroundEfficiency(enabled: true);
        StatusBar.Visibility = ShowStatusBar ? Visibility.Visible : Visibility.Collapsed;
        _trayShell.ApplyWindowIcon();
        _trayShell.EnsureTrayIcon();
        _windowController.SetNoActivateStyle(enabled: false);

        try
        {
            _native.Start(_navigation.Post);
            AppStartupTiming.Mark("native-hook-ready");
            StatusText.Text = UiStrings.Ready;
            DiagLog.Write("App", "native hook installed; RasterHost is lazy");
            _ = PreviewTrayShellController.RepairAutoStartAsync(_lifetimeCts.Token);
            _ = _hosts.PrewarmAsync(_lifetimeCts.Token);
            _ = Task.Run(() =>
            {
                TemporaryEntryCleanup.DeleteLeftovers(TemporaryEntryCleanup.Root, DateTime.UtcNow);
                _archiveExports.CleanUp();
            });
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "startup FAILED: " + ex);
            // Pipe-in-use means another instance is already running — exit quietly instead of
            // becoming a broken tray-zombie process. (Don't match the message string — it's
            // localized; match by the pipe-creation stack frame instead.)
            if (ex is System.IO.IOException && ex.StackTrace?.Contains("NamedPipeServerStream", StringComparison.Ordinal) == true)
            {
                DiagLog.Write("App", "another instance holds the pipe — exiting");
                _trayShell.ExitApp();
                return;
            }
            StatusText.Text = UiStrings.StartupFailedMessage;
            StatusBar.Visibility = Visibility.Visible;
            _reveal.ShowWindow(activate: true);
        }
    }

    bool IPreviewNavigationTarget.IsVisible => _reveal.IsVisible;
    bool IPreviewNavigationTarget.IsActiveForClose => _reveal.IsActiveForClose;
    void IPreviewNavigationTarget.ZoomBy(double factor)
    {
        if (_imageInput.Active is { } image)
            image.ZoomBy(factor);
        else
            _pdfPresenter.ZoomBy(factor);
    }
    void IPreviewNavigationTarget.ToggleFullscreen() => _layout.ToggleFullscreen();

    void IPreviewNavigationTarget.DetachExplorer()
    {
        _shellNavigation.SetSource(0, 0);
        _previewDisplayTracker.Stop();
    }

    void IPreviewNavigationTarget.ShowSelection()
    {
        Slideshow.Stop();
        _listingPresenter.History.Clear();
        SelectedFiles.FollowSelection();
        _compare.FollowSelection();
        _files.RefreshFilmstrip();
    }

    void IPreviewNavigationTarget.FollowExplorer(nint window, nint view, bool usePrimaryFallback)
    {
        _shellNavigation.SetSource(window, view);
        _previewDisplayTracker.Track(window, usePrimaryFallback);
    }

    void IPreviewNavigationTarget.CancelFrameCallbacks() => _reveal.CancelFrameCallbacks();
    void IPreviewNavigationTarget.ResetPreview()
    {
        _contentView.ClearHeldVideo();
        ResetPreview();
    }

    void IPreviewNavigationTarget.HidePreviewWindow()
    {
        _previewDisplayTracker.Stop();
        _reveal.HideWindow();
        _share.Reset();
        _listingPresenter.History.Clear();
        Slideshow.Stop();
        SelectedFiles.Follow(null);
        FileCommands.Follow(null);
        _rasterPresenter.ForgetKeptView();
        _animatedImagePresenter.ForgetKeptView();
        _infoRail.Reset();
        _pdfSide.Close();
        _exifPresenter.ForgetScrollPosition();
    }

    bool IPreviewOpenTarget.ReducedMotion => PrefersReducedMotion;
    PreviewInputPreparer IPreviewOpenTarget.Inputs => _inputs;

    void IPreviewOpenTarget.ShowLoading(string path)
    {
        _share.Reset();
        _listingPresenter.History.OnLoading();
        Slideshow.OnLoading(path);
        _reveal.BeginTransition(keepContent: _mediaPresenter.TryHold());
        ResetPreview();
        SelectedFiles.Follow(path);
        FileCommands.Follow(path);
        if (!_listingPresenter.History.PassesThrough)
            _chrome.ShowLoading(path);
        _reveal.ShowLoadingShell();
    }

    Task<CloudFileAvailability?> IPreviewOpenTarget.EnsureAvailableAsync(
        PreviewSessionSnapshot session, CloudFileAvailability availability)
    {
        // An image can become online-only between preparing the show and opening this slide.
        if (Slideshow.Active && availability != CloudFileAvailability.Local)
            return Task.FromResult<CloudFileAvailability?>(null);
        if (availability != CloudFileAvailability.Local)
            _contentView.ClearHeldVideo();
        return _cloudPreview.EnsureAvailableAsync(session, availability);
    }

    Task<PreviewReady?> IPreviewOpenTarget.LoadContentAsync(
        PreviewSessionSnapshot session, FileProbe probe, PreviewRoute route)
    {
        if (route != PreviewRoute.Media || !probe.Kind.Equals("video", StringComparison.OrdinalIgnoreCase))
            _contentView.ClearHeldVideo();
        return _contentLoader.LoadAsync(session, probe, route, _previewCoordinator.Availability);
    }

    Task IPreviewOpenTarget.EnsureHostAsync(PreviewRoute route, CancellationToken token)
    {
        _contentView.ClearHeldVideo();
        return _hosts.EnsureStartedAsync(route, token);
    }

    PreviewHostOpen IPreviewOpenTarget.BeginHost(PreparedPreviewInput input, PreviewRouteDecision decision)
        => _hosts.BeginHost(input, decision, _hdrDisplayCapability.Capability, _imageRefresh);

    Task<bool> IPreviewOpenTarget.TryCloudThumbnailAsync(PreviewSessionSnapshot session, string requestId)
        => _cloudThumbnail.TryShowAsync(session, requestId);

    private bool AttachCloudThumbnail(PreviewReady ready, NativeRasterImage image)
    {
        _contentView.Render(PreviewRenderer.Raster, ready);
        return _rasterPresenter.AttachBitmap(image);
    }

    private void RevealCloudThumbnail(PreviewReady ready, ImageWaveform? waveform)
    {
        _imageWaveformPresenter.Show(waveform);
        _reveal.Reveal(_presentation.ShouldActivateWindow(ready));
    }

    void IPreviewOpenTarget.ShowFailure(PreviewSessionSnapshot session, PreviewFailure failure)
        => TryShowErrorPreview(session, failure);

    void IPreviewOpenTarget.Present(
        PreviewSessionSnapshot session, PreparedPreviewInput input, PreviewReady ready, PreviewRouteDecision decision)
        => _presentation.Present(_contentView, session, input, ready, decision, _hosts.ExtractAnimationAsync);

    private void OnPreviewContentHostSizeChanged(object sender, SizeChangedEventArgs e)
        => _infoRail?.OnSizeChanged(e);

    private void OnXamlRootChanged(Microsoft.UI.Xaml.XamlRoot sender, Microsoft.UI.Xaml.XamlRootChangedEventArgs args)
    {
        RefreshHdrDisplayCapability();
        _rasterPresenter?.UpdateLayout();
        _animatedImagePresenter?.ScheduleLayoutUpdate();
        _pdfPresenter.FollowDisplay();
        _infoRail.ApplyLayout();
    }

    private void RefreshHdrDisplayCapability()
    {
        try
        {
            _hdrDisplayCapability.Refresh(_layout.GetWindowId());
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "HDR display tracking refresh failed: " + ex.Message);
        }
    }

    private void OnPreviewDisplayChanged(nint explorerWindow)
    {
        RefreshHdrDisplayCapability();
        if (_reveal.IsVisible)
            _windowController.RaiseForExplorerMove(explorerWindow);
    }

    private void OnHdrDisplayCapabilityChanged(DisplayColorCapability capability)
    {
        void ApplyCapabilityChange()
        {
            bool enabled = capability == DisplayColorCapability.HighDynamicRange;
            bool changed = _hosts.Raster.HdrDisplayEnabled != enabled;
            _hosts.Raster.HdrDisplayEnabled = enabled;
            ComparedImage.FollowDisplay(enabled);
            DiagLog.Write("App", $"display advanced-color capability={capability}; hdrEnabled={enabled}");
            if (changed)
                _ = _imageRefresh.ScheduleDisplayAsync();
        }

        if (DispatcherQueue.HasThreadAccess)
            ApplyCapabilityChange();
        else
            DispatcherQueue.TryEnqueue(ApplyCapabilityChange);
    }

    private bool TryShowErrorPreview(PreviewSessionSnapshot session, PreviewFailure failure, string? phase = null)
        => _errorPresenter.TryShow(session, failure, phase);

    private void OnMediaPreviewFailed(string path, PreviewFailure failure)
    {
        if (!_previewSession.TryGetActiveSnapshot(path, out PreviewSessionSnapshot session))
            return;

        TryShowErrorPreview(session, failure);
    }

    private void OnMediaDetailsKnown(PreviewReady ready)
    {
        // The header already names the next file while that one loads.
        if (_previewSession.PendingPath is null && _previewSession.IsCurrentPath(ready.MediaPath))
            _contentView.UpdateMedia(ready);
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _rasterPresenter?.UpdateLayout();
    }

    private void OnAnimatedImageRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _animatedImagePresenter?.ScheduleLayoutUpdate();
    }

    private void OnPreviousPageClick(object sender, RoutedEventArgs e)
        => GetActivePages()?.GoToPreviousPage();

    private void OnNextPageClick(object sender, RoutedEventArgs e)
        => GetActivePages()?.GoToNextPage();

    private IPagedPreview? GetActivePages()
        => _pdfPresenter is { CanTurnPages: true } ? _pdfPresenter
            : _officePresenter is { CanTurnPages: true } ? _officePresenter
            : null;

    private void OnListingSortClick(object sender, RoutedEventArgs e)
        => _listingPresenter?.OnSortClick(sender);

    private void OnListingRowExtract(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ListingRow row })
            _listingRows.Extract([row]);
    }

    private async void OnListingItemClick(object sender, ItemClickEventArgs e)
        => await (_listingPresenter?.OnItemClickAsync(e) ?? Task.CompletedTask);

    private async void OnListingListViewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        => await (_listingPresenter?.OnKeyDownAsync(e) ?? Task.CompletedTask);

    private void ResetPreview()
    {
        DiagLog.Write("App", $"preview reset; visible={_reveal.IsVisible}; request={_previewSession.CurrentRequestId}");
        _reset.Run();
    }

    private void OnImageZoomOutClick(object sender, RoutedEventArgs e) => _imageInput.Active?.ZoomBy(1.0 / 1.15);
    private void OnImageZoomInClick(object sender, RoutedEventArgs e) => _imageInput.Active?.ZoomBy(1.15);
    private void OnPageZoomOutClick(object sender, RoutedEventArgs e) => _pdfPresenter.ZoomBy(1 / PageZoom.Step);
    private void OnPageZoomInClick(object sender, RoutedEventArgs e) => _pdfPresenter.ZoomBy(PageZoom.Step);
    private void OnPageZoomResetClick(object sender, RoutedEventArgs e) => _pdfPresenter.ResetZoom();
    private void OnImageZoomFitClick(object sender, RoutedEventArgs e)
    {
        if (_imageInput.Active is { } active)
            active.ResetView();
        else
            ApplyZoomPreset(ImageZoomPreset.Fit);
    }

    private void ApplyZoomPreset(ImageZoomPreset preset)
    {
        ZoomFit.IsChecked = preset == ImageZoomPreset.Fit;
        Zoom50.IsChecked = preset == ImageZoomPreset.Percent50;
        Zoom100.IsChecked = preset == ImageZoomPreset.Percent100;
        Zoom200.IsChecked = preset == ImageZoomPreset.Percent200;
    }

    private void OnImageAnimationPlaybackClick(object sender, RoutedEventArgs e)
    {
        _animatedImagePresenter?.TogglePlayback();
        UpdateImageAnimationPlaybackButton();
    }

    private void OnCompactInfoRailToggleClick(object sender, RoutedEventArgs e)
        => _infoRail.ToggleCompact();

    private void UpdateImageAnimationPlaybackButton()
    {
        _compare?.FollowPlayback(_animatedImagePresenter?.HasImage == true);
        bool canToggle = !PrefersReducedMotion && _animatedImagePresenter?.CanTogglePlayback == true;
        ImageAnimationPlaybackButton.Visibility = canToggle ? Visibility.Visible : Visibility.Collapsed;
        bool paused = _animatedImagePresenter?.IsPlaybackPaused == true;
        ImageAnimationPlaybackIcon.Glyph = paused ? "\uE768" : "\uE769";
        string action = paused ? UiStrings.PlayAnimation : UiStrings.PauseAnimation;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ImageAnimationPlaybackButton, action);
        ToolTipService.SetToolTip(ImageAnimationPlaybackButton, action);
    }

    private void OnImageZoomPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string raw }
            || !double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double zoom))
        {
            return;
        }

        if (_imageInput.Active is { } active)
            active.SetZoom(zoom);
        else
            ApplyZoomPreset(ImageZoomPreset.Fit);
    }

    private async void OnPreviousImageClick(object sender, RoutedEventArgs e)
        => await _compare.BrowseAsync(-1, imagesOnly: true);

    private async void OnNextImageClick(object sender, RoutedEventArgs e)
        => await _compare.BrowseAsync(1, imagesOnly: true);

    private async void OnImageFilmstripItemClick(object sender, ItemClickEventArgs e)
    {
        if (_imageInput.ConsumeDragClick())
            return;

        if (e.ClickedItem is ImageFilmstripItem item)
            await _compare.SelectAsync(item.Path);
    }

    private void OnPreviewInfoTabClick(object sender, RoutedEventArgs e)
        => _infoRail.Select(PreviewInfoRailTab.Info);

    private void OnPreviewExifTabClick(object sender, RoutedEventArgs e)
        => _infoRail.Select(PreviewInfoRailTab.Exif);

    private void OnOpenExifLocationInMapsClick(object sender, RoutedEventArgs e)
        => _exifPresenter.OpenLocationInGoogleMaps();

    private void OnPdfSearchTextChanged(object sender, TextChangedEventArgs e)
        => _search.OnPdfSearchTextChanged();

    private void OnPdfSearchPreviousClick(object sender, RoutedEventArgs e)
        => _search.MovePdfSearch(-1);

    private void OnPdfSearchNextClick(object sender, RoutedEventArgs e)
        => _search.MovePdfSearch(1);

    private async void OnPdfCopyPageTextClick(object sender, RoutedEventArgs e)
        => await _search.CopyPdfPageTextAsync();

    private void OnPdfSearchCloseClick(object sender, RoutedEventArgs e)
        => _search.ClosePdfSearch();

    private void OnPdfSearchBoxKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        => _search.OnPdfSearchBoxKeyDown(e, PreviewKeyboardRouter.IsVirtualKeyDown(Windows.System.VirtualKey.Shift));

    private void OnTextSearchTextChanged(object sender, TextChangedEventArgs e)
        => _search.OnTextSearchTextChanged();

    private void OnTextSearchPreviousClick(object sender, RoutedEventArgs e)
        => _search.MoveTextSearch(-1);

    private void OnTextSearchNextClick(object sender, RoutedEventArgs e)
        => _search.MoveTextSearch(1);

    private void OnTextSearchCloseClick(object sender, RoutedEventArgs e)
        => _search.CloseTextSearch();

    private void OnTextSearchBoxKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        => _search.OnTextSearchBoxKeyDown(e, PreviewKeyboardRouter.IsVirtualKeyDown(Windows.System.VirtualKey.Shift));

    private void OnOpenFileLocationClick(object sender, RoutedEventArgs e)
        => _ = _files.RevealAsync(_previewSession.ActivePath);

    private void OnOpenErrorPreviewFileClick(object sender, RoutedEventArgs e)
        => _ = _files.OpenAsync(_previewSession.ErrorActionPath);

    private void OnRevealErrorPreviewFileClick(object sender, RoutedEventArgs e)
        => _ = _files.RevealAsync(_previewSession.ErrorActionPath);

    private async void OnRetryPreviewClick(object sender, RoutedEventArgs e)
    {
        if (_errors.RetryPath is { } path)
            await _navigation.OpenWindowAsync(path);
    }

    private void OnCopyErrorDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_errors.SerializeCurrentDiagnostics() is not { } diagnostics)
                return;
            var package = new DataPackage();
            package.SetText(diagnostics);
            Clipboard.SetContent(package);
            ShowStatus(UiStrings.DiagnosticsCopied);
            _revealView.AnnounceLifecycle(
                ErrorCopyDiagnosticsButton,
                UiStrings.DiagnosticsCopied,
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.MostRecent);
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "copy preview diagnostics failed: " + ex.GetType().Name);
        }
    }

    private void ShowStatus(string? status)
    {
        if (status is null)
        {
            StatusBar.Visibility = Visibility.Collapsed;
            return;
        }

        // StatusText follows the preview, so switching files would replace the notice in it.
        NoticeText.Text = status;
        NoticeText.Visibility = Visibility.Visible;
        StatusText.Visibility = Visibility.Collapsed;
        StatusBar.Visibility = Visibility.Visible;
        if (_statusTimer is null)
        {
            _statusTimer = DispatcherQueue.CreateTimer();
            _statusTimer.Interval = TimeSpan.FromSeconds(3);
            _statusTimer.IsRepeating = false;
            _statusTimer.Tick += (_, _) => StatusBar.Visibility = Visibility.Collapsed;
        }
        _statusTimer.Start();
    }

    private void OnImageRotateClick(object sender, RoutedEventArgs e) => _imageInput.Active?.Rotate(1);
    private void OnCompareImagesClick(object sender, RoutedEventArgs e) => _ = _compare.ToggleAsync();

    private void EnsureCompositor()
    {
        _compositor ??= ElementCompositionPreview.GetElementVisual(PreviewRoot).Compositor;
    }

    private bool PrefersReducedMotion => _appearance.PrefersReducedMotion;
}
