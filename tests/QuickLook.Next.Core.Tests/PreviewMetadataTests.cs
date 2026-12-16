using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewMetadataTests
{
    [Theory]
    [InlineData("dir/photo.png", "other", "photo.png")]
    [InlineData(null, "Media", "Media")]
    [InlineData(" ", "File", "File")]
    [InlineData(null, " ", "App")]
    [InlineData("dir/", "other", "App")]
    public void Title_prefers_the_current_filename_and_keeps_the_empty_title_fallback(
        string? path, string fallback, string expected)
        => Assert.Equal(expected, PreviewMetadata.ResolveTitle(path, fallback, "App"));

    [Theory]
    [InlineData(null, "")]
    [InlineData("not a Container: value", "")]
    [InlineData("Video\r\nContainer:  Matroska  \r\nAudio", "Matroska")]
    [InlineData("Video\rCONTAINER: MP4\rContainer: other", "MP4")]
    [InlineData("Video\ncontainer: MPEG-TS", "MPEG-TS")]
    public void Container_uses_the_first_matching_metadata_line(string? text, string expected)
        => Assert.Equal(expected, PreviewMetadata.ExtractContainer(text));

    [Fact]
    public void Summary_reuses_the_displayed_fields_and_omits_placeholder_values()
    {
        var info = new PreviewMetadata("movie", "Video", "movie.mkv", "800 x 600",
            "5 MB", "MKV Video", "12/17", "Matroska");
        Assert.Equal("800 x 600  |  5 MB  |  Matroska  |  MKV Video  |  Modified 12/17",
            info.BuildSummary("-", "Modified {0}"));

        var partial = info with { Size = "-", Modified = "-", Dimensions = "-", Container = "" };
        Assert.Equal("MKV Video", partial.BuildSummary("-", "Modified {0}"));
        Assert.Equal("5 MB  |  MKV Video", (partial with { Size = "5 MB" }).BuildSummary("-", "Modified {0}"));
    }
}
