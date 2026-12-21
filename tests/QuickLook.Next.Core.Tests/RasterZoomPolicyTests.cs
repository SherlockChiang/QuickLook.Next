using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class RasterZoomPolicyTests
{
    [Theory]
    // Window-sized and default boxes keep the previous fit-inside results.
    [InlineData(6000, 4000, 1074u, 738u, 1074, 716)]
    [InlineData(4000, 3000, 0u, 0u, 2048, 1536)]
    [InlineData(800, 600, 0u, 0u, 800, 600)]
    // Long images may use a long edge up to 8192 within the square pixel budget.
    [InlineData(1080, 20_000, 8192u, 8192u, 442, 8192)]
    [InlineData(1080, 6000, 8192u, 8192u, 868, 4827)]
    public void Raster_budget_matches_the_native_sizing_rule(
        int sourceWidth, int sourceHeight, uint boxWidth, uint boxHeight, int width, int height)
        => Assert.Equal((width, height), PreviewRasterBudget.Fit(sourceWidth, sourceHeight, boxWidth, boxHeight));

    [Theory]
    [InlineData(1, 100_000)]
    [InlineData(100_000, 1)]
    [InlineData(9000, 9000)]
    [InlineData(2049, 2049)]
    [InlineData(50_000, 3)]
    public void Raster_budget_never_exceeds_its_edge_or_pixel_bounds(int sourceWidth, int sourceHeight)
    {
        (int width, int height) = PreviewRasterBudget.Fit(sourceWidth, sourceHeight, uint.MaxValue, uint.MaxValue);
        Assert.True(PreviewRasterBudget.IsValid(width, height), $"{width}x{height}");
        Assert.False(PreviewRasterBudget.IsValid(513, 8192));
        Assert.False(PreviewRasterBudget.IsValid(1, 8193));
    }

    [Fact]
    public void Long_images_can_zoom_to_their_source_pixels_instead_of_twelve_times_the_strip()
    {
        // 1080x20000 decoded to 49x900 and fitted 1:1 into the window.
        const double fitScale = 1.0;
        double maxZoom = RasterZoomPolicy.MaxZoomFor(fitScale, surfaceWidth: 49, sourceWidth: 1080);
        Assert.True(maxZoom > RasterZoomPolicy.MaxFitZoom);
        Assert.Equal(
            RasterZoomPolicy.MaxSourceScale,
            RasterZoomPolicy.SourceScale(maxZoom, fitScale, 49, 1080),
            precision: 6);
        Assert.Equal(RasterZoomPolicy.MaxFitZoom, RasterZoomPolicy.MaxZoomFor(fitScale, 49, sourceWidth: 0));
        Assert.Equal(1.0, RasterZoomPolicy.SourceScale(
            RasterZoomPolicy.ZoomForSourceScale(1.0, 0.5, 900, 3000), 0.5, 900, 3000), precision: 6);
    }

    [Fact]
    public void Larger_decode_is_requested_only_for_a_stretched_surface_with_more_source_pixels()
    {
        Assert.Equal(
            ((uint)442, (uint)8192),
            RasterZoomPolicy.LargerDecodeTarget(1080, 20_000, 49, 900, physicalPixelsPerSurfacePixel: 3));
        // Not stretched yet.
        Assert.Null(RasterZoomPolicy.LargerDecodeTarget(1080, 20_000, 49, 900, physicalPixelsPerSurfacePixel: 1.0));
        // Already at the budgeted resolution.
        Assert.Null(RasterZoomPolicy.LargerDecodeTarget(1080, 20_000, 442, 8192, physicalPixelsPerSurfacePixel: 8));
        // A box-fitted refresh may come back a pixel or two short; that is not another upgrade.
        Assert.Null(RasterZoomPolicy.LargerDecodeTarget(1080, 20_000, 441, 8190, physicalPixelsPerSurfacePixel: 8));
        Assert.Null(RasterZoomPolicy.LargerDecodeTarget(800, 600, 800, 600, physicalPixelsPerSurfacePixel: 8));
        // Implausible host-reported source sizes are ignored.
        Assert.Null(RasterZoomPolicy.LargerDecodeTarget(10, 10, 49, 900, physicalPixelsPerSurfacePixel: 8));
        Assert.Null(RasterZoomPolicy.LargerDecodeTarget(0, 20_000, 49, 900, physicalPixelsPerSurfacePixel: 8));
    }

    [Fact]
    public void Larger_decode_refresh_is_requested_once_and_kept_by_later_hdr_refreshes()
    {
        var state = new ImageDisplayRefreshState();
        state.Begin("request", hdrEnabled: false);

        PreviewImageRefresh upgrade = Assert.IsType<PreviewImageRefresh>(
            state.RequestLargerDecode("request", 442, 8192));
        Assert.Equal((1L, 442u, 8192u, false),
            (upgrade.ImageGeneration, upgrade.TargetWidth, upgrade.TargetHeight, upgrade.HdrDisplayEnabled));
        Assert.Null(state.RequestLargerDecode("request", 442, 8192));
        Assert.Null(state.RequestLargerDecode("other", 900, 8192));

        PreviewImageRefresh hdr = Assert.IsType<PreviewImageRefresh>(state.Request("request", hdrEnabled: true));
        Assert.Equal((2L, 442u, 8192u, true),
            (hdr.ImageGeneration, hdr.TargetWidth, hdr.TargetHeight, hdr.HdrDisplayEnabled));

        state.Begin("next", hdrEnabled: false);
        PreviewImageRefresh plainHdr = Assert.IsType<PreviewImageRefresh>(state.Request("next", hdrEnabled: true));
        Assert.Equal((0u, 0u), (plainHdr.TargetWidth, plainHdr.TargetHeight));
    }

    [Theory]
    [InlineData(true, 1.0, nameof(ImageZoomPreset.Fit))]
    [InlineData(true, 0.5, nameof(ImageZoomPreset.Fit))]
    [InlineData(false, 0.5, nameof(ImageZoomPreset.Percent50))]
    [InlineData(false, 0.514, nameof(ImageZoomPreset.Percent50))]
    [InlineData(false, 0.486, nameof(ImageZoomPreset.Percent50))]
    [InlineData(false, 0.52, nameof(ImageZoomPreset.Custom))]
    [InlineData(false, 1.0, nameof(ImageZoomPreset.Percent100))]
    [InlineData(false, 0.986, nameof(ImageZoomPreset.Percent100))]
    [InlineData(false, 1.014, nameof(ImageZoomPreset.Percent100))]
    [InlineData(false, 1.15, nameof(ImageZoomPreset.Custom))]
    [InlineData(false, 2.0, nameof(ImageZoomPreset.Percent200))]
    [InlineData(false, 1.986, nameof(ImageZoomPreset.Percent200))]
    [InlineData(false, 2.014, nameof(ImageZoomPreset.Percent200))]
    [InlineData(false, 2.5, nameof(ImageZoomPreset.Custom))]
    public void ResolveActivePreset_matches_fit_mode_or_source_scale_with_tolerance(
        bool isFitMode,
        double sourceScale,
        string expectedName)
        => Assert.Equal(
            Enum.Parse<ImageZoomPreset>(expectedName),
            RasterZoomPolicy.ResolveActivePreset(isFitMode, sourceScale));

    [Fact]
    public void Zoom_refresh_target_and_ready_source_size_round_trip_and_default_for_legacy_peers()
    {
        var refresh = new PreviewImageRefresh("request", 3, HdrDisplayEnabled: false)
        {
            TargetWidth = 442,
            TargetHeight = 8192,
        };
        Assert.Equal(refresh, Assert.IsType<PreviewImageRefresh>(
            ProtocolJson.Deserialize(ProtocolJson.Serialize(refresh))));

        var ready = new PreviewReady("request", "image", "long.png", 49, 900)
        {
            SourceWidth = 1080,
            SourceHeight = 20_000,
        };
        PreviewReady decodedReady = Assert.IsType<PreviewReady>(
            ProtocolJson.Deserialize(ProtocolJson.Serialize(ready)));
        Assert.Equal((1080, 20_000), (decodedReady.SourceWidth, decodedReady.SourceHeight));

        PreviewImageRefresh legacy = Assert.IsType<PreviewImageRefresh>(ProtocolJson.Deserialize(
            "{\"type\":\"preview.image.refresh\",\"requestId\":\"request\",\"imageGeneration\":1,\"hdrDisplayEnabled\":true}"));
        Assert.Equal((0u, 0u), (legacy.TargetWidth, legacy.TargetHeight));
    }
}
