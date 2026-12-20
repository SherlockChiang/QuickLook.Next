using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewMetadataTests
{
    [Fact]
    public void Image_dimensions_follow_the_source_across_preview_sizes_and_file_changes()
    {
        const string format = "{0:N0} × {1:N0}";
        var lake = new PreviewReady("first", "image", "lake.jpg", 1026, 577)
        {
            SourceWidth = 4001,
            SourceHeight = 2251,
        };
        var larger = lake with { PreferredWidth = 2052, PreferredHeight = 1154 };
        var portrait = lake with { RequestId = "next", SourceWidth = 200, SourceHeight = 9000 };

        string expected = $"{4001:N0} × {2251:N0}";
        Assert.Equal(expected, PreviewMetadata.FormatImageDimensions(lake, format));
        Assert.Equal(expected, PreviewMetadata.FormatImageDimensions(larger, format));
        Assert.Equal($"{200:N0} × {9000:N0}", PreviewMetadata.FormatImageDimensions(portrait, format));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4001, 0)]
    [InlineData(-1, 2251)]
    public void Missing_source_dimensions_never_expose_the_preview_size(int width, int height)
    {
        var ready = new PreviewReady("preview", "image", "photo.jpg", 1026, 577)
        {
            SourceWidth = width,
            SourceHeight = height,
        };
        Assert.Null(PreviewMetadata.FormatImageDimensions(ready, "{0:N0} × {1:N0}"));
    }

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
