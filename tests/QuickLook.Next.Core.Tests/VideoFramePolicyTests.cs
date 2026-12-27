using QuickLook.Next.App;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class VideoFramePolicyTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(7, 0)]
    [InlineData(57, 50)]
    [InlineData(107, 100)]
    [InlineData(200, 100)]
    public void Hover_matches_the_slider_thumb(double x, int expected)
        => Assert.Equal(TimeSpan.FromSeconds(expected), VideoFramePolicy.Position(x, 114, TimeSpan.FromSeconds(100)));

    [Fact]
    public void Sampling_stays_inside_the_clip()
    {
        Assert.Equal(TimeSpan.Zero, VideoFramePolicy.Position(70, 12, TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.Zero, VideoFramePolicy.Sample(TimeSpan.FromTicks(-1), TimeSpan.FromSeconds(2)));
        Assert.Equal(TimeSpan.FromTicks(99), VideoFramePolicy.Sample(TimeSpan.FromTicks(100), TimeSpan.FromTicks(100)));
    }

    [Theory]
    [InlineData(61, 62, true)]
    [InlineData(61, 61, true)]
    [InlineData(61, 60, false)]
    [InlineData(108, 109, false)]
    [InlineData(4097, 4098, false)]
    public void Windows_can_pad_odd_frame_dimensions_only(int expected, int actual, bool accepted)
        => Assert.Equal(accepted, VideoFramePolicy.Matches(expected, (uint)actual));

    [Fact]
    public void Landscape_portrait_and_small_frames_are_bounded()
    {
        Assert.Equal((192, 108), VideoFramePolicy.Fit(3840, 2160, 192, 108));
        Assert.Equal((61, 108), VideoFramePolicy.Fit(1080, 1920, 192, 108));
        Assert.Equal((32, 16), VideoFramePolicy.Fit(32, 16, 192, 108));
        Assert.Equal((0, 0), VideoFramePolicy.Fit(uint.MaxValue, 1080, 192, 108));
    }
}
