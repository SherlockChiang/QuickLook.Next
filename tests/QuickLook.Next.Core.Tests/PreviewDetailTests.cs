using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewDetailTests
{
    [Theory]
    [InlineData("{0}: {1}", "Camera: X100V", "Path: C:\\{0}\\a.jpg")]
    [InlineData("{0}\uFF1A{1}", "Camera\uFF1AX100V", "Path\uFF1AC:\\{0}\\a.jpg")]
    public void ToText_WritesOneLinePerValue(string format, string first, string second)
        => Assert.Equal(
            first + Environment.NewLine + second,
            PreviewDetail.ToText([new("Camera", "X100V"), new("Path", @"C:\{0}\a.jpg")], format));

    [Fact]
    public void ToText_IsEmptyWithoutValues()
        => Assert.Equal("", PreviewDetail.ToText([], "{0}: {1}"));
}
