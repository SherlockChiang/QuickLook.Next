using Microsoft.UI.Dispatching;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// Supervisors are shared across previews. Constructing the raster supervisor does not
// start its process. Parser creation can race between the UI and background hero loads.
internal sealed class PreviewHostServices(
    DispatcherQueue dispatcherQueue,
    PreviewCoordinator coordinator,
    Func<(uint Width, uint Height)> getRasterTargetSize) : IPdfDocumentHost
{
    private readonly object _parserLock = new();
    private ParserHostSupervisor? _parser;
    private ShellBrokerSupervisor? _shellBroker;
    private bool? _backgroundEfficiencyEnabled;

    public RasterHostSupervisor Raster { get; } = new(Resolve(PreviewHostKind.Raster), dispatcherQueue);
    /// <summary>For the second image of a comparison. Its process runs only while there is one.</summary>
    public RasterHostSupervisor Comparison { get; } = new(Resolve(PreviewHostKind.Raster), dispatcherQueue);
    public ParserHostSupervisor? Parser => _parser;

    public void Attach(PreviewSurfaceReceiver receiver, ImageRefreshController refresh, ImageDetailController detail)
    {
        Raster.SurfaceReceived += receiver.OnSurfaceReceived;
        Raster.PageErrorReceived += receiver.OnPdfPageErrorReceived;
        Raster.ImageWaveformReceived += receiver.OnImageWaveformReceived;
        Raster.ImageThumbnailReceived += receiver.OnImageThumbnailReceived;
        Raster.ImageRefreshFailed += refresh.OnFailed;
        Raster.ImageRegionFailed += detail.OnFailed;
        Raster.HostReplaced += requestId =>
        {
            receiver.OnHostReplaced(requestId);
            _ = refresh.OnHostReplacedAsync(requestId);
            _ = detail.OnHostReplacedAsync(requestId);
        };
    }

    public Task PrewarmAsync(CancellationToken token)
        => PreviewHostPrewarmer.RunAsync(Raster.EnsureStartedAsync, EnsureParserStartedAsync, token);

    public Task EnsureStartedAsync(PreviewRoute route, CancellationToken token)
        => route == PreviewRoute.ParserHost
            ? EnsureParserStartedAsync(token)
            : Raster.EnsureStartedAsync(token);

    public Task EnsureParserStartedAsync(CancellationToken token = default)
    {
        ParserHostSupervisor parser;
        lock (_parserLock)
        {
            if (_parser is null)
            {
                _parser = new ParserHostSupervisor(Resolve(PreviewHostKind.Parser));
                _parser.SetBackgroundEfficiency(_backgroundEfficiencyEnabled ?? true);
            }
            parser = _parser;
        }
        return parser.EnsureStartedAsync(token);
    }

    public PreviewHostOpen BeginHost(
        PreparedPreviewInput input, PreviewRouteDecision decision,
        DisplayColorCapability capability, ImageRefreshController refresh)
    {
        TimeSpan? timeout = coordinator.MayRequireHydration ? CloudPreviewController.CloudPreviewTimeout : null;
        if (decision.Route == PreviewRoute.ParserHost)
            return PreviewHostOpener.BeginParser(_parser!, input, timeout);

        Raster.HdrDisplayEnabled = capability == DisplayColorCapability.HighDynamicRange;
        var target = getRasterTargetSize();
        var request = PreviewHostOpener.BeginRaster(
            Raster, input, timeout, target.Width, target.Height, decision.PrepareAnimation);
        if (input.Probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase) && !decision.PrepareAnimation)
            refresh.Begin(request.RequestId, Raster.HdrDisplayEnabled);
        return request;
    }

    public async Task<NativeRasterImage?> GetCloudThumbnailAsync(PreviewSessionSnapshot session, string requestId)
    {
        _shellBroker ??= new ShellBrokerSupervisor(Resolve(PreviewHostKind.ShellBroker));
        await _shellBroker.EnsureStartedAsync(session.Token);
        if (!coordinator.Session.IsCurrent(session) || !coordinator.Session.IsCurrentRequest(requestId))
            return null;

        return await _shellBroker.GetThumbnailAsync(session.Path, 512, session.Token);
    }

    public Task<NativeAnimationFrames?> ExtractAnimationAsync(string requestId, CancellationToken token)
    {
        var size = getRasterTargetSize();
        return Raster.ExtractAnimationFramesAsync(requestId, size.Width, size.Height, token);
    }

    public async Task<PdfTextDocument?> LoadPdfTextDocumentAsync(
        SafeFileHandle sourceHandle,
        long sourceLength,
        string logicalPath,
        CancellationToken cancellationToken)
    {
        await EnsureParserStartedAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return await _parser!.ExtractPdfTextAsync(
            sourceHandle,
            sourceLength,
            logicalPath,
            cancellationToken);
    }

    async Task<PdfDocumentSession?> IPdfDocumentHost.OpenAsync(
        SafeFileHandle source, long length, string logicalPath, CancellationToken cancellationToken)
    {
        await EnsureParserStartedAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return await _parser!.OpenPdfDocumentAsync(source, length, logicalPath, cancellationToken);
    }

    Task<PdfPageText[]?> IPdfDocumentHost.ReadPagesAsync(
        PdfDocumentSession document, int firstPage, int pageCount, CancellationToken cancellationToken)
        => _parser!.GetPdfPagesAsync(document, firstPage, pageCount, cancellationToken);

    bool IPdfDocumentHost.IsOpen(PdfDocumentSession document) => _parser?.IsPdfDocumentOpen(document) == true;

    bool IPdfDocumentHost.IsRunning(PdfDocumentSession document) => _parser?.IsPdfHostRunning(document) == true;

    void IPdfDocumentHost.Close(PdfDocumentSession document) => _parser?.ClosePdfDocument(document);

    public void SetBackgroundEfficiency(bool enabled)
    {
        if (_backgroundEfficiencyEnabled == enabled)
            return;

        lock (_parserLock)
        {
            _backgroundEfficiencyEnabled = enabled;
            _parser?.SetBackgroundEfficiency(enabled);
        }
        ProcessPowerMode.SetCurrentBackgroundEfficiency(enabled, "App");
        Raster.SetBackgroundEfficiency(enabled);
        Comparison.SetBackgroundEfficiency(enabled);
    }

    public void Stop()
        => new PreviewCleanup(Raster.Stop, Comparison.Stop, () => _parser?.Stop(), () => _shellBroker?.Stop()).Run();

    private static string Resolve(PreviewHostKind kind)
        => HostExecutablePath.Resolve(kind, AppContext.BaseDirectory);
}
