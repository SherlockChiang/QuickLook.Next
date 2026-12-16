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
    private readonly FolderListingCache _folderListingCache;
    private readonly PreviewWindowController _windowController;
    private readonly PreviewDisplayTracker _previewDisplayTracker;
    private readonly TitleBarInsetController _titleBarInsetController;
    private readonly TextPreviewPresenter _textPresenter;
    private readonly TablePreviewPresenter _tablePresenter;
    private readonly ListingPreviewPresenter _listingPresenter;
    private readonly OfficePreviewPresenter _officePresenter;
    private readonly RasterPreviewPresenter _rasterPresenter;
    private readonly AnimatedImagePreviewPresenter _animatedImagePresenter;
    private readonly ImageWaveformPresenter _imageWaveformPresenter;
    private readonly PreviewInfoRailPresenter _infoRail;
    private ImageSidecarController? _imageSidecarController;
    private ExifPreviewPresenter? _exifPresenter;
    private readonly PdfPreviewPresenter _pdfPresenter;
    private readonly MediaPreviewPresenter _mediaPresenter;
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
    private readonly PreviewSearchController _search;
    private readonly PreviewHeroPresenter _heroPresenter;
    private readonly ImageSidecarScheduler _imageSidecarScheduler;
    private readonly PreviewWindowLayout _layout;
    private readonly PreviewImageInput _imageInput;
    private readonly PreviewDialogs _dialogs;
    private readonly PreviewFileActions _files;
    private readonly PreviewErrorController _errors;
    private readonly PreviewAppearanceController _appearance;
    private readonly PreviewChildResourceLoader _childResources;
    private readonly PreviewRevealView _revealView;
    private readonly PreviewRevealController _reveal;
    private readonly PreviewKeyboardRouter _keyboard;
    private readonly PreviewTrayShellController _trayShell;
    private readonly HdrDisplayCapabilityTracker _hdrDisplayCapability = new();
    private bool _hdrDisplayTrackingAttached;
    private readonly ImageRefreshController _imageRefresh;

    // Show the top status text (file name / errors) only while debugging; normal use is chromeless.
    private const bool ShowStatusBar = false;

    public MainWindow()
    {
        _previewSession = _previewCoordinator.Session;
        _contentLoader = new PreviewContentLoader(_native);
        _inputs = new PreviewInputPreparer(_native);
        InitializeComponent();
        _navigation = new PreviewNavigationWorkflow(
            _previewCoordinator, this, action => DispatcherQueue.TryEnqueue(() => action()));
        _windowController = new PreviewWindowController(
            this,
            () => WinRT.Interop.WindowNative.GetWindowHandle(this),
            () => _trayShell is null || !_trayShell.IsSettingsWindowOpen
                ? PreviewWindowPolicy.ParseLevel(AppSettings.Current.PreviewWindowLevel)
                : PreviewWindowLevel.Standard);
        _layout = new PreviewWindowLayout(
            this, RootGrid, AppTitleBar, _windowController, () => _reveal?.IsVisible == true, () => _reveal?.IsRevealPending == true);
        _hosts = new PreviewHostServices(DispatcherQueue, _previewCoordinator, _layout.GetRasterDecodeTargetSize);
        var pdfTextController = new PdfTextController(_hosts.LoadPdfTextDocumentAsync);
        _presentation = new PreviewPresentationController(_previewCoordinator, pdfTextController);
        _errors = new PreviewErrorController(_previewCoordinator);
        _dialogs = new PreviewDialogs(RootGrid);
        ConfigureControlLabels();
        var thumbnailScheduler = new NativeThumbnailScheduler(_native);
        _heroPresenter = new PreviewHeroPresenter(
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
        _folderListingCache = new FolderListingCache(_native.TryPreviewFolderListing);
        _panelController = CreatePreviewPanelController();
        _infoRail = CreatePreviewInfoRailPresenter();

        _appearance = new PreviewAppearanceController(
            this,
            RootGrid,
            PreviewRoot,
            AnimatedImagePreviewRoot,
            _layout,
            DispatcherQueue,
            () => AppSettings.Current.Animation,
            () =>
            {
                _tablePresenter?.RefreshPalette();
                _officePresenter?.RefreshPalette();
                _textPresenter?.RefreshPalette();
            },
            () =>
            {
                _trayShell?.ApplyWindowIcon();
                _trayShell?.RefreshTrayIcon();
            });
        _childResources = new PreviewChildResourceLoader(
            _previewCoordinator, thumbnailScheduler, _hosts.EnsureParserStartedAsync,
            () => _hosts.Parser, _navigation.OpenWindowAsync);
        _previewDisplayTracker = new PreviewDisplayTracker(
            DispatcherQueue, _layout.GetAppWindow, () => _layout.IsFullscreen, OnPreviewDisplayChanged);

        _textPresenter = CreateTextPreviewPresenter();
        _tablePresenter = CreateTablePreviewPresenter();
        _officePresenter = CreateOfficePreviewPresenter();

        _rasterPresenter = new RasterPreviewPresenter(PreviewRoot, RasterFallbackImage, ImageZoomText);
        _imageRefresh = new ImageRefreshController(
            _previewSession, _lifetimeCts.Token, () => _hosts.Raster,
            () => _reveal?.IsVisible == true && _reveal?.IsRevealPending != true && PreviewRoot.Visibility == Visibility.Visible
                && _rasterPresenter.HasSurface && string.Equals(_currentProbe?.Kind, "image", StringComparison.OrdinalIgnoreCase),
            () => _rasterPresenter.LargerDecodeTarget(_layout.WindowDpiScale));
        _rasterPresenter.ZoomChanged += () => _ = _imageRefresh.ScheduleZoomAsync();
        _imageWaveformPresenter = new ImageWaveformPresenter(ImageWaveformPanel, ImageWaveformImage);
        _animatedImagePresenter = new AnimatedImagePreviewPresenter(
            AnimatedImagePreviewRoot,
            AnimatedImagePreviewImage,
            ImageZoomText)
        {
            WaveformChanged = waveform => _imageWaveformPresenter.Show(waveform),
        };
        _imageInput = new PreviewImageInput(
            RootGrid, PreviewContentHost, PreviewRoot, AnimatedImagePreviewRoot, ImageFilmstrip, ImageFilmstripList,
            _rasterPresenter, _animatedImagePresenter, _layout);
        _imageSidecarScheduler = new ImageSidecarScheduler(
            DispatcherQueue,
            _previewSession,
            () => _currentPreviewWasCloudPlaceholder,
            () => _hosts.Raster,
            () => _imageSidecarController,
            () => _exifPresenter);
        _imageSidecarController = new ImageSidecarController(
            ImageFilmstripList,
            ImageFilmstrip,
            DispatcherQueue,
            _folderListingCache.Get,
            ShellNavigationController.IsImagePath,
            _imageSidecarScheduler.IsFilmstripLoadCurrent,
            (path, size, token) => thumbnailScheduler.LoadAsync(path, size, NativeThumbnailPriority.Background, cacheOnly: true, token),
            PreviewHeroPresenter.CreateBitmapSource);
        _files = new PreviewFileActions(
            _previewSession, _dialogs, _imageSidecarController,
            path => _navigation.OpenWindowAsync(path), _navigation.CloseAsync,
            status =>
            {
                StatusText.Text = status;
                StatusBar.Visibility = Visibility.Visible;
            });
        _shellNavigation = new ShellNavigationController(
            _previewCoordinator, _native, _folderListingCache.Get, _imageSidecarController,
            () => WinRT.Interop.WindowNative.GetWindowHandle(this),
            path => _navigation.OpenWindowAsync(path));
        _exifPresenter = CreateExifPreviewPresenter();

        _pdfPresenter = CreatePdfPreviewPresenter();
        _revealView = new PreviewRevealView(
            _previewSession, _appearance, PreviewContentHost, ErrorPanel, ErrorText, LoadingRing, StatusText);
        _search = new PreviewSearchController(
            _previewSession, pdfTextController, _textPresenter, _pdfPresenter,
            _revealView.AnnounceLifecycle,
            new(TextSearchBar, TextSearchBox, TextSearchCountText, TextSearchPreviousButton, TextSearchNextButton),
            new(PdfSearchBar, PdfSearchBox, PdfSearchCountText, PdfSearchPreviousButton, PdfSearchNextButton),
            PdfSearchProgressRing, PdfSearchStatusText, PdfCopyPageTextButton);
        _mediaPresenter = new MediaPreviewPresenter(MediaPreviewElement);
        _listingPresenter = CreateListingPreviewPresenter();

        _reveal = new PreviewRevealController(
            _previewCoordinator, _native, _windowController, _layout,
            _navigation.ToggleGuard, _shellNavigation, _textPresenter, _revealView,
            EnsureCompositor, _hosts.SetBackgroundEfficiency, () => _keyboard?.ResetCloseQueue(), TryShowErrorPreview);
        _chrome = new PreviewChromePresenter(
            this, _previewCoordinator, _infoRail,
            new(PreviewTitleText, PreviewMetaText, PreviewKindPillText, StatusText),
            new(PreviewDimensionsText, PreviewSizeText, PreviewTypeText, PreviewModifiedText, PreviewPathText),
            ImageZoomText);
        _contentView = CreateContentView();
        _cloudPreview = new CloudPreviewController(
            _previewSession, _dialogs.ConfirmCloudHydrationAsync,
            () => _reveal?.Reveal(activate: false, finalContent: false),
            (session, ready) => _presentation.PresentCloudMetadata(_contentView, session, ready),
            StatusText, CloudProgressPanel, CloudProgressText, CloudProgressBar);
        _cloudThumbnail = new CloudThumbnailWorkflow(
            _previewSession, _hosts.GetCloudThumbnailAsync, AttachCloudThumbnail, RevealCloudThumbnail);
        _errorPresenter = new PreviewErrorPresenter(
            _errors, _contentView.ShowError, ErrorText, ErrorActionsPanel, ErrorRetryButton, ErrorOpenFileButton);
        _keyboard = new PreviewKeyboardRouter(
            _dialogs,
            _search,
            _imageInput,
            _shellNavigation,
            () => _reveal.IsActiveForClose,
            () => PreviewKeyboardPolicy.IsImagePreviewActive(
                _imageInput.Active is not null,
                _search.PdfPreviewVisible,
                _currentProbe?.Kind,
                ShellNavigationController.IsImagePath(_previewSession.ActivePath)),
            _pdfPresenter, _listingPresenter, _navigation.QueueCloseIntent, ListingPanel);
        _trayShell = new PreviewTrayShellController(
            RootGrid,
            () => WinRT.Interop.WindowNative.GetWindowHandle(this),
            _layout,
            _windowController,
            _native,
            () => _reveal.IsVisible,
            () => _reveal.ShowWindow(activate: true),
            message => StatusText.Text = message,
            _previewDisplayTracker.Stop,
            StopPreviewServices,
            ApplyPreviewSettings,
            _navigation.Post);

        // Subscribe only after the presenters and their navigation callbacks are ready.
        AttachPreviewEvents();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        _titleBarInsetController = new TitleBarInsetController(this, AppTitleBar);
        Title = UiStrings.AppName;
        _appearance.Attach();
        AttachWindowEvents();
        _listingPresenter.UpdateSortHeaders();
    }

    private PreviewContentView CreateContentView()
    {
        var documents = new PreviewDocumentRenderer(
            _previewSession, _reveal, _pdfPresenter, _textPresenter, _tablePresenter, _officePresenter,
            _listingPresenter, _heroPresenter, _mediaPresenter);
        var images = new PreviewImageRenderer(
            _previewSession, DispatcherQueue, _rasterPresenter, _animatedImagePresenter, _imageWaveformPresenter,
            _imageRefresh, _imageSidecarScheduler, UpdateImageAnimationPlaybackButton);
        return new PreviewContentView(_chrome, _panelController, _layout, _reveal, documents, images);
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
        ErrorCopyDiagnosticsText.Text = UiStrings.CopyDiagnostics;
        LabelButton(ErrorCopyDiagnosticsButton, UiStrings.CopyDiagnostics);
        ListingFilterBox.PlaceholderText = UiStrings.ListingFilterPlaceholder;
        AutomationProperties.SetName(ListingFilterBox, UiStrings.ListingFilterAccessibleName);
    }

    private PreviewPanelController CreatePreviewPanelController()
        => new PreviewPanelController(
            PreviewRoot,
            AnimatedImagePreviewRoot,
            PdfScrollViewer,
            PdfPagerBar,
            PdfSearchBar,
            PdfDocumentStatePanel,
            TextPreviewContainer,
            TablePreviewContainer,
            OfficeScrollViewer,
            OfficeCoveragePanel,
            MediaPreviewElement,
            ListingPanel,
            ErrorPanel,
            PreviewInfoRail,
            ImagePreviewToolbar,
            ImageFilmstrip,
            OfficePagesPanel);

    private PreviewInfoRailPresenter CreatePreviewInfoRailPresenter()
        => new PreviewInfoRailPresenter(
            _panelController, PreviewContentHost, CompactInfoRailToggle, InfoOpenFileLocationButton,
            new(InfoTabButton, InfoTabUnderline, InfoDetailsPanel),
            new(ExifTabButton, ExifTabUnderline, ExifDetailsPanel),
            new(MoreTabButton, MoreTabUnderline, MoreActionsPanel));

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

    private OfficePreviewPresenter CreateOfficePreviewPresenter()
        => new OfficePreviewPresenter(
            OfficeScrollViewer,
            OfficePagesPanel,
            OfficeCoveragePanel,
            OfficeCoverageText,
            _appearance.GetHighContrastPalette,
            _childResources.LoadOfficeLayoutImageAsync);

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
            PdfPagerBar,
            PreviousPdfPageButton,
            NextPdfPageButton,
            PdfPageIndicatorText,
            PdfDocumentStatePanel,
            PdfDocumentStateText,
            DispatcherQueue,
            () => _compositor,
            () => _hosts.Raster);

    private ListingPreviewPresenter CreateListingPreviewPresenter()
        => new ListingPreviewPresenter(
            ListingTitle,
            ListingSummary,
            ListingBreadcrumbPanel,
            ListingFilterBox,
            ListingListView,
            ListingNameHeader,
            ListingModifiedHeader,
            ListingTypeHeader,
            ListingSizeHeader,
            _folderListingCache.Get,
            () => _previewSession.Generation,
            () => _previewSession.Token,
            generation => _previewSession.IsCurrent(generation, _previewSession.Token),
            _childResources.PreviewListingItemAsync,
            _childResources.LoadListingIconAsync);

    private void AttachPreviewEvents()
    {
        _imageInput.Attach();
        _search.Attach();
        _mediaPresenter.MediaFailed += OnMediaPreviewFailed;
        var surfaceReceiver = new PreviewSurfaceReceiver(
            _previewCoordinator,
            _imageRefresh,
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
        _hosts.Attach(surfaceReceiver, _imageRefresh);
    }

    private void AttachWindowEvents()
    {
        _previewKeyboardHook = new PreviewKeyboardHook(
            WinRT.Interop.WindowNative.GetWindowHandle(this),
            _keyboard.ShouldHandleSpaceAsClose,
            _keyboard.CloseFromKeyboard,
            _keyboard.TryHandleWindowEscape,
            key => _keyboard.TryHandleNavigation(key, modifierDown: false),
            _imageInput.OnWindowMouseWheel);
        PreviewRoot.SizeChanged += OnRootSizeChanged;
        AnimatedImagePreviewRoot.SizeChanged += OnAnimatedImageRootSizeChanged;
        PreviewContentHost.SizeChanged += OnPreviewContentHostSizeChanged;
        RootGrid.PreviewKeyDown += _keyboard.OnRootGridPreviewKeyDown;
        RootGrid.KeyDown += _keyboard.OnRootGridKeyDown;
        PdfScrollViewer.AddHandler(
            UIElement.KeyDownEvent,
            new Microsoft.UI.Xaml.Input.KeyEventHandler(_keyboard.OnPdfScrollViewerKeyDown),
            handledEventsToo: true);
        var appWindow = _layout.GetAppWindow();
        appWindow.Closing += (sender, args) =>
        {
            // A window close dismisses the preview. Tray Exit stops the background app.
            args.Cancel = true;
            _ = _navigation.CloseAsync();
        };
        var focusLoss = new PreviewFocusLossController(
            _previewSession,
            action => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => action()),
            () => new PreviewFocusState(
                AppSettings.Current.ClosePreviewOnFocusLoss, _reveal.IsVisible,
                _dialogs.IsOpen, _trayShell.IsSettingsWindowOpen),
            _navigation.QueueCloseIntent);
        Activated += (_, args) => focusLoss.OnActivationChanged(args.WindowActivationState != WindowActivationState.Deactivated);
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
        Closed += (_, _) =>
        {
            _previewDisplayTracker.Stop();
            _imageRefresh.Clear();
            _hdrDisplayCapability.Dispose();
            _lifetimeCts.Cancel();
            _uiWatchdog?.Dispose();
            _trayShell.RemoveTrayIcon();
            StopPreviewServices();
        };
    }

    private void StopPreviewServices()
    {
        _previewKeyboardHook?.Dispose();
        _native.Stop();
        _hosts.Stop();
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
        if (_isStarted) return;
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
    void IPreviewNavigationTarget.ZoomBy(double factor) => _imageInput.Active?.ZoomBy(factor);
    void IPreviewNavigationTarget.ToggleFullscreen() => _layout.ToggleFullscreen();

    void IPreviewNavigationTarget.FollowExplorer(nint window, nint view, bool usePrimaryFallback)
    {
        _shellNavigation.SetSource(window, view);
        _previewDisplayTracker.Track(window, usePrimaryFallback);
    }

    void IPreviewNavigationTarget.CancelFrameCallbacks() => _reveal.CancelFrameCallbacks();
    void IPreviewNavigationTarget.ResetPreview() => ResetPreview();

    void IPreviewNavigationTarget.HidePreviewWindow()
    {
        _previewDisplayTracker.Stop();
        _reveal.HideWindow();
    }

    bool IPreviewOpenTarget.ReducedMotion => PrefersReducedMotion;
    PreviewInputPreparer IPreviewOpenTarget.Inputs => _inputs;

    void IPreviewOpenTarget.ShowLoading(string path)
    {
        _reveal.BeginTransition();
        ResetPreview();
        _chrome.ShowLoading(path);
        _reveal.ShowLoadingShell();
    }

    Task<CloudFileAvailability?> IPreviewOpenTarget.EnsureAvailableAsync(
        PreviewSessionSnapshot session, CloudFileAvailability availability)
        => _cloudPreview.EnsureAvailableAsync(session, availability);

    Task<PreviewReady?> IPreviewOpenTarget.LoadContentAsync(
        PreviewSessionSnapshot session, FileProbe probe, PreviewRoute route)
        => _contentLoader.LoadAsync(session, probe, route, _previewCoordinator.Availability);

    Task IPreviewOpenTarget.EnsureHostAsync(PreviewRoute route, CancellationToken token)
        => _hosts.EnsureStartedAsync(route, token);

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
        if (_reveal.CanReuseWindow)
            _windowController.RaiseForExplorerMove(explorerWindow);
    }

    private void OnHdrDisplayCapabilityChanged(DisplayColorCapability capability)
    {
        void ApplyCapabilityChange()
        {
            bool enabled = capability == DisplayColorCapability.HighDynamicRange;
            bool changed = _hosts.Raster.HdrDisplayEnabled != enabled;
            _hosts.Raster.HdrDisplayEnabled = enabled;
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

    private void OnMediaPreviewFailed(string path)
    {
        if (!_previewSession.TryGetActiveSnapshot(path, out PreviewSessionSnapshot session))
            return;

        TryShowErrorPreview(
            session,
            new PreviewFailure(PreviewFailureKind.Content, false),
            phase: "media-playback");
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _rasterPresenter?.UpdateLayout();
    }

    private void OnAnimatedImageRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _animatedImagePresenter?.ScheduleLayoutUpdate();
    }

    private void OnPreviousPdfPageClick(object sender, RoutedEventArgs e)
        => _pdfPresenter?.GoToPreviousPage();

    private void OnNextPdfPageClick(object sender, RoutedEventArgs e)
        => _pdfPresenter?.GoToNextPage();

    private void OnListingSortClick(object sender, RoutedEventArgs e)
        => _listingPresenter?.OnSortClick(sender);

    private async void OnListingItemClick(object sender, ItemClickEventArgs e)
        => await (_listingPresenter?.OnItemClickAsync(e) ?? Task.CompletedTask);

    private async void OnListingListViewDoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
        => await (_listingPresenter?.OnDoubleTappedAsync() ?? Task.CompletedTask);

    private async void OnListingListViewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        => await (_listingPresenter?.OnKeyDownAsync(e) ?? Task.CompletedTask);

    private void ResetPreview()
    {
        _imageRefresh.Clear();
        DiagLog.Write("App", $"preview reset; visible={_reveal.IsVisible}; request={_previewSession.CurrentRequestId}");
        _cloudPreview.ResetCloudProgressUi();
        _search.ResetTextSearchUi();
        _search.ResetPdfSearchUi();
        _rasterPresenter?.Clear();
        _animatedImagePresenter?.Clear();
        _imageWaveformPresenter?.Clear();
        _mediaPresenter?.Clear();
        _pdfPresenter?.Clear();
        _textPresenter.Clear();
        _tablePresenter?.Clear();
        _officePresenter?.Clear();
        _listingPresenter?.Reset();
        _panelController.ResetPreviewState();

        if (!_reveal.IsRevealPending)
        {
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
            PreviewContentHost.Opacity = 1;
        }

        _heroPresenter.Clear();
        _imageSidecarScheduler.Clear();
        _chrome.Reset();
        UpdateImageAnimationPlaybackButton();
    }

    private void OnImageZoomOutClick(object sender, RoutedEventArgs e) => _imageInput.Active?.ZoomBy(1.0 / 1.15);
    private void OnImageZoomInClick(object sender, RoutedEventArgs e) => _imageInput.Active?.ZoomBy(1.15);
    private void OnImageZoomFitClick(object sender, RoutedEventArgs e) => _imageInput.Active?.ResetView();
    private void OnImageActualSizeClick(object sender, RoutedEventArgs e) => _imageInput.Active?.SetActualSize();

    private void OnImageAnimationPlaybackClick(object sender, RoutedEventArgs e)
    {
        _animatedImagePresenter?.TogglePlayback();
        UpdateImageAnimationPlaybackButton();
    }

    private void OnCompactInfoRailToggleClick(object sender, RoutedEventArgs e)
        => _infoRail.ToggleCompact();

    private void UpdateImageAnimationPlaybackButton()
    {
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
        if (sender is Button { Tag: string raw } && double.TryParse(raw, out double zoom))
            _imageInput.Active?.SetZoom(zoom);
    }

    private async void OnPreviousImageClick(object sender, RoutedEventArgs e)
        => await _shellNavigation.NavigateAsync(-1, imagesOnly: true);

    private async void OnNextImageClick(object sender, RoutedEventArgs e)
        => await _shellNavigation.NavigateAsync(1, imagesOnly: true);

    private async void OnImageFilmstripItemClick(object sender, ItemClickEventArgs e)
    {
        if (_imageInput.ConsumeDragClick())
            return;

        if (e.ClickedItem is ImageFilmstripItem item)
            await _shellNavigation.SelectImageAsync(item.Path);
    }

    private void OnPreviewInfoTabClick(object sender, RoutedEventArgs e)
        => _infoRail.Select(PreviewInfoRailTab.Info);

    private void OnPreviewExifTabClick(object sender, RoutedEventArgs e)
        => _infoRail.Select(PreviewInfoRailTab.Exif);

    private void OnPreviewMoreTabClick(object sender, RoutedEventArgs e)
        => _infoRail.Select(PreviewInfoRailTab.More);

    private void OnOpenExifLocationInMapsClick(object sender, RoutedEventArgs e)
        => _exifPresenter?.OpenLocationInGoogleMaps();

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
        => _files.OpenCurrent(revealInExplorer: true);

    private void OnOpenPreviewFileClick(object sender, RoutedEventArgs e)
        => _files.OpenCurrent(revealInExplorer: false);

    private void OnOpenErrorPreviewFileClick(object sender, RoutedEventArgs e)
        => _files.Open(_previewSession.ErrorActionPath, revealInExplorer: false);

    private void OnRevealErrorPreviewFileClick(object sender, RoutedEventArgs e)
        => _files.Open(_previewSession.ErrorActionPath, revealInExplorer: true);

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
            StatusText.Text = UiStrings.DiagnosticsCopied;
            StatusBar.Visibility = Visibility.Visible;
            _revealView.AnnounceLifecycle(
                ErrorCopyDiagnosticsButton,
                StatusText.Text,
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.MostRecent);
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "copy preview diagnostics failed: " + ex.GetType().Name);
        }
    }

    private async void OnCopyPreviewFileClick(object sender, RoutedEventArgs e)
        => await _files.CopyAsync();

    private async void OnDeletePreviewFileClick(object sender, RoutedEventArgs e)
        => await _files.DeleteAsync();

    private void EnsureCompositor()
    {
        _compositor ??= ElementCompositionPreview.GetElementVisual(PreviewRoot).Compositor;
    }

    private bool PrefersReducedMotion => _appearance.PrefersReducedMotion;
}
