using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class RasterControlDispatcherTests
{
    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(8192, 4096, true)]
    [InlineData(8192, 4097, false)]
    [InlineData(8193, 0, false)]
    [InlineData(0, 8193, false)]
    public void TargetBoxHonorsDimensionAndAreaLimits(int width, int height, bool valid)
        => Assert.Equal(valid, RasterControlDispatcher.IsValidTargetSize((uint)width, (uint)height));

    [Fact]
    public void RejectsInvalidIdentifiersAndIncompleteProbes()
    {
        Assert.True(RasterControlDispatcher.IsValidRequestId(Guid.NewGuid().ToString("N")));
        Assert.False(RasterControlDispatcher.IsValidRequestId(new string('g', 32)));
        Assert.False(RasterControlDispatcher.IsValidRequestId("1234"));
        var probe = new FileProbe("image.png", ".png", []) { Kind = "image", Size = 1 };
        Assert.True(RasterControlDispatcher.IsValidProbe(probe));
        Assert.False(RasterControlDispatcher.IsValidProbe(probe with { Size = -1 }));
        Assert.False(RasterControlDispatcher.IsValidProbe(probe with { Kind = "" }));
        Assert.False(RasterControlDispatcher.IsValidProbe(null));
    }

    [Fact]
    public void RefreshOnlyOverridesCompleteTargetBoxAndDoesNotMutateParent()
    {
        var parent = new RasterOpen("id", "p.png", new FileProbe("p.png", ".png", []), 640, 480, false);
        var refresh = new PreviewImageRefresh("id", 1, true) { TargetWidth = 1000 };
        var hdr = RasterImagePublisher.RefreshOpen(parent, refresh);
        Assert.Equal(parent with { HdrDisplayEnabled = true }, hdr);
        var zoom = RasterImagePublisher.RefreshOpen(parent, refresh with { TargetHeight = 900 });
        Assert.Equal(parent with { HdrDisplayEnabled = true, TargetWidth = 1000, TargetHeight = 900 }, zoom);
        Assert.False(parent.HdrDisplayEnabled);
        Assert.Equal(640u, parent.TargetWidth);
    }
}
