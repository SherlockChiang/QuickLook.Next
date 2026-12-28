using System.IO;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// The second image of a comparison. It has a preview session and a RasterHost of its own, and that
/// process runs only while two images are shown. Neither can take anything from the preview beside it.
/// </summary>
internal sealed partial class ImageComparePane : UserControl, IPreviewOpenTarget
{
    private readonly PreviewCoordinator _coordinator = new();
    private readonly DispatcherQueueTimer _slow;
    private RasterHostSupervisor? _host;
    private PreviewInputPreparer? _inputs;
    private Func<(uint Width, uint Height)>? _targetSize;
    private RasterPreviewPresenter? _image;
    private ImageRefreshController? _refresh;
    private ImageDetailController? _detail;
    private PreviewSurfaceReceiver? _receiver;
    private PreviewSurface? _early;
    private bool _presented;

    public ImageComparePane()
    {
        InitializeComponent();
        string only = UiStrings.Get("CompareShowOnly");
        AutomationProperties.SetName(ShowOnlyButton, only);
        ToolTipService.SetToolTip(ShowOnlyButton, only);
        _slow = DispatcherQueue.CreateTimer();
        _slow.Interval = TimeSpan.FromMilliseconds(250);
        _slow.IsRepeating = false;
        _slow.Tick += (_, _) => ShowBusy();
    }

    /// <summary>Another image is on screen, still in its fitted view.</summary>
    public event Action? ImageShown;
    public event Action? ShowOnlyRequested;

    public RasterPreviewPresenter Image => _image!;
    public FrameworkElement Surface => Picture;

    public void Attach(
        RasterHostSupervisor host, PreviewInputPreparer inputs, Func<(uint Width, uint Height)> targetSize,
        Func<Compositor?> compositor, CancellationToken lifetime)
    {
        (_host, _inputs, _targetSize) = (host, inputs, targetSize);
        PreviewSession session = _coordinator.Session;
        _image = new RasterPreviewPresenter(Picture, Fallback, Zoom);
        _refresh = new ImageRefreshController(
            session, lifetime, () => host, () => _presented && _image.HasSurface,
            () => _detail!.Handles(session.CurrentRequestId) ? null : _image.LargerDecodeTarget());
        _detail = new ImageDetailController(session, lifetime, () => host, _image);
        _detail.Unavailable += () => _ = _refresh.ScheduleZoomAsync();
        _image.ViewChanged += () =>
        {
            _ = _detail.ScheduleAsync();
            _ = _refresh.ScheduleZoomAsync();
        };
        _receiver = new PreviewSurfaceReceiver(
            _coordinator, _refresh, _detail, compositor, () => null, () => _image, () => null, () => null,
            Message, this, (_, _, _) => { ShowMessage(); return true; }, (_, _, _, _) => { });
        Picture.SizeChanged += (_, _) => _image.UpdateLayout();
        host.SurfaceReceived += OnSurfaceReceived;
        host.ImageRefreshFailed += _refresh.OnFailed;
        host.ImageRegionFailed += _detail.OnFailed;
        host.HostReplaced += requestId =>
        {
            _ = _refresh.OnHostReplacedAsync(requestId);
            _ = _detail.OnHostReplacedAsync(requestId);
        };
    }

    public Task OpenAsync(string path)
        => _coordinator.OpenAsync(this, path, PreviewNavigationSource.WindowNavigation);

    /// <summary>Nothing of the image is needed any more, so its process ends right away.</summary>
    public void Close()
    {
        _host!.Stop();
        _ = _coordinator.ClosePreviewAsync(() =>
        {
            StopLoading();
            _refresh!.Clear();
            ClearImage();
            Caption.Text = "";
        }, static () => { });
    }

    public void FollowDisplay(bool hdrEnabled)
    {
        if (_host!.HdrDisplayEnabled == hdrEnabled)
            return;
        _host.HdrDisplayEnabled = hdrEnabled;
        _ = _refresh!.ScheduleDisplayAsync();
    }

    /// <summary>The toolbar has the zoom of the left image. This one needs its own only if it differs.</summary>
    public void ShowZoom(bool show) => Zoom.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    // The surface comes just before the message that describes the image. Showing both at once lets the
    // last image stay until then, without a frame in which one of them is drawn like the other.
    private void OnSurfaceReceived(PreviewSurface surface)
    {
        if (!_presented && surface is { RegionGeneration: 0, ImageGeneration: 0 }
            && _coordinator.Session.IsCurrentRequest(surface.RequestId))
        {
            ReleaseEarlySurface();
            _early = surface;
            return;
        }
        _receiver!.OnSurfaceReceived(surface);
        if (surface is { RegionGeneration: 0, ImageGeneration: 0 }
            && _coordinator.Session.IsCurrentRequest(surface.RequestId) && _image!.HasSurface)
        {
            Message.Visibility = Visibility.Collapsed;
            _coordinator.Timing?.Complete("shown");
            ImageShown?.Invoke();
        }
    }

    private void ReleaseEarlySurface()
    {
        if (_early is { } surface)
            CompositionInterop.CloseSharedHandle((nint)surface.SharedHandle);
        _early = null;
    }

    private void ClearImage()
    {
        _detail!.Clear();
        _image!.Clear();
        Message.Visibility = Visibility.Collapsed;
        ShowZoom(false);
    }

    private void StopLoading()
    {
        _slow.Stop();
        Busy.IsActive = false;
        ReleaseEarlySurface();
        _presented = false;
    }

    // Most images take less than this. For the others an image under the wrong name would be worse.
    private void ShowBusy()
    {
        ClearImage();
        Caption.Text = Path.GetFileName(_coordinator.Session.ActivePath) ?? "";
        Busy.IsActive = true;
    }

    private void ShowMessage()
    {
        StopLoading();
        ClearImage();
        Caption.Text = Path.GetFileName(_coordinator.Session.ActivePath) ?? "";
        Message.Text = UiStrings.Get("CompareImageFailed");
        Message.Visibility = Visibility.Visible;
        _coordinator.Timing?.Complete("failed");
    }

    private void OnShowOnlyClick(object sender, RoutedEventArgs e) => ShowOnlyRequested?.Invoke();

    // An animated image shows its first frame here.
    bool IPreviewOpenTarget.ReducedMotion => true;
    PreviewInputPreparer IPreviewOpenTarget.Inputs => _inputs!;

    void IPreviewOpenTarget.ShowLoading(string path)
    {
        StopLoading();
        _refresh!.Clear();
        _slow.Start();
    }

    Task<CloudFileAvailability?> IPreviewOpenTarget.EnsureAvailableAsync(
        PreviewSessionSnapshot session, CloudFileAvailability availability)
    {
        // Nobody asked for a download here. The image can still be opened on its own.
        if (availability != CloudFileAvailability.Local)
            ShowMessage();
        return Task.FromResult<CloudFileAvailability?>(
            availability == CloudFileAvailability.Local ? availability : null);
    }

    Task<PreviewReady?> IPreviewOpenTarget.LoadContentAsync(
        PreviewSessionSnapshot session, FileProbe probe, PreviewRoute route)
        => Task.FromResult<PreviewReady?>(null);

    Task IPreviewOpenTarget.EnsureHostAsync(PreviewRoute route, CancellationToken token)
        => route == PreviewRoute.RasterHost
            ? _host!.EnsureStartedAsync(token)
            : throw new InvalidDataException("Only images can be compared.");

    PreviewHostOpen IPreviewOpenTarget.BeginHost(PreparedPreviewInput input, PreviewRouteDecision decision)
    {
        if (!input.Probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only images can be compared.");
        var (width, height) = _targetSize!();
        PreviewHostOpen request = PreviewHostOpener.BeginRaster(
            _host!, input, cloudTimeout: null, width, height, prepareAnimation: false);
        _refresh!.Begin(request.RequestId, _host!.HdrDisplayEnabled);
        return request;
    }

    Task<bool> IPreviewOpenTarget.TryCloudThumbnailAsync(PreviewSessionSnapshot session, string requestId)
        => Task.FromResult(false);

    void IPreviewOpenTarget.Present(
        PreviewSessionSnapshot session, PreparedPreviewInput input, PreviewReady ready, PreviewRouteDecision decision)
    {
        _slow.Stop();
        Busy.IsActive = false;
        if (_early is null)
            ClearImage();
        _image!.Render(ready, default);
        Caption.Text = ImageCompareController.CaptionFor(session.Path, _image, input.Probe);
        _presented = true;
        if (_early is { } surface)
        {
            _early = null;
            OnSurfaceReceived(surface);
        }
    }

    void IPreviewOpenTarget.ShowFailure(PreviewSessionSnapshot session, PreviewFailure failure)
    {
        DiagLog.Write("App", $"compared image failed; kind={failure.Kind}");
        ShowMessage();
    }
}
