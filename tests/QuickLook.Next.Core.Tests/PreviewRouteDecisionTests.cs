using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class PreviewRouteDecisionTests
{
    [Theory]
    [InlineData(".GIF", true, false, false, PreviewRoute.RasterHost, true)]
    [InlineData(".webp", null, false, false, PreviewRoute.RasterHost, true)]
    [InlineData(".png", true, false, false, PreviewRoute.RasterHost, true)]
    [InlineData(".png", false, false, false, PreviewRoute.NativeThenRaster, false)]
    [InlineData(".jpg", true, false, false, PreviewRoute.NativeThenRaster, false)]
    [InlineData(".gif", true, true, false, PreviewRoute.RasterHost, false)]
    [InlineData(".gif", true, false, true, PreviewRoute.RasterHost, false)]
    public void ImageRouteAndFramePreparationUseTheSameProbe(
        string extension, bool? animated, bool cloud, bool reducedMotion, PreviewRoute route, bool prepare)
    {
        var probe = new FileProbe("logical-name.txt", extension, []) { Kind = "image", IsAnimated = animated };
        Assert.Equal(new PreviewRouteDecision(route, prepare),
            PreviewRoutePlanner.PlanForProbe(probe, cloud, reducedMotion));
    }

    [Theory]
    [InlineData("archive", false, PreviewRoute.ParserHost)]
    [InlineData("archive", true, PreviewRoute.CloudMetadata)]
    [InlineData("video", true, PreviewRoute.CloudMetadata)]
    [InlineData("video", false, PreviewRoute.Media)]
    public void AnimatedExtensionCannotOverrideNonImageRoute(string kind, bool cloud, PreviewRoute expected)
    {
        var probe = new FileProbe("logical-name.gif", ".gif", []) { Kind = kind, IsAnimated = true };
        Assert.Equal(new PreviewRouteDecision(expected, false),
            PreviewRoutePlanner.PlanForProbe(probe, cloud, reducedMotion: false));
    }
}
