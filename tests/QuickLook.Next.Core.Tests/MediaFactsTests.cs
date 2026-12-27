using QuickLook.Next.App;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class MediaFactsTests
{
    [Theory]
    [InlineData("H264", "H.264")]
    [InlineData("h264es", "H.264")]
    [InlineData("HEVC", "HEVC")]
    [InlineData("AC3", "AC-3")]
    [InlineData("MP4V", "MPEG-4")]
    // The usual form of a codec's identifier, and QuickTime's with its characters reversed.
    [InlineData("{34363248-0000-0010-8000-00AA00389B71}", "H.264")]
    [InlineData("{6170636E-767A-494D-B478-F29D25DC9037}", "ProRes")]
    [InlineData("{A2E58EB7-0FA9-48BB-A40C-FA0E156D0645}", "DTS")]
    // Nothing that a reader would recognize.
    [InlineData("{12345678-1234-1234-1234-123456789ABC}", null)]
    [InlineData("Unknown", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Codecs_have_the_names_people_know(string? subtype, string? expected)
        => Assert.Equal(expected, MediaFacts.CodecName(subtype));

    [Fact]
    public void The_player_completes_what_the_file_says()
    {
        PreviewReady ready = new MediaFacts
        {
            Width = 1920,
            Height = 1080,
            DurationSeconds = 12.5,
            FrameRate = 25,
            VideoCodec = "H.264",
            AudioCodec = "AC-3",
        }.ApplyTo(Video(), "{0} (no sound)");

        Assert.Equal((1920, 1080), (ready.SourceWidth, ready.SourceHeight));
        Assert.Equal((12.5, 25d), (ready.DurationSeconds, ready.FrameRate));
        Assert.Equal("H.264 · AC-3", ready.CodecText);
    }

    [Fact]
    public void The_file_is_believed_over_the_player()
    {
        PreviewReady known = Video("Container: Matroska/WebM") with { SourceWidth = 1920, SourceHeight = 1080, FrameRate = 30 };
        var facts = new MediaFacts { Width = 1920, Height = 1088, FrameRate = 15 };

        PreviewReady ready = facts.ApplyTo(known, "{0}");

        Assert.Equal((1920, 1080, 30d), (ready.SourceWidth, ready.SourceHeight, ready.FrameRate));
        // Windows gives half the rate for these files, so an unknown rate stays unknown.
        Assert.Equal(0, facts.ApplyTo(known with { FrameRate = 0 }, "{0}").FrameRate);
        Assert.Null(ready.CodecText);
    }

    [Theory]
    [InlineData(double.NaN, double.NaN)]
    [InlineData(double.PositiveInfinity, double.PositiveInfinity)]
    [InlineData(-1, 0)]
    public void Impossible_values_count_as_unknown(double duration, double rate)
    {
        PreviewReady ready = new MediaFacts { DurationSeconds = duration, FrameRate = rate }.ApplyTo(Video(), "{0}");
        Assert.Equal((0d, 0d), (ready.DurationSeconds, ready.FrameRate));
    }

    [Fact]
    public void Sound_that_cannot_be_played_is_marked()
    {
        var facts = new MediaFacts { VideoCodec = "H.264", AudioCodec = "DTS", LacksAudioDecoder = true };
        Assert.Equal("H.264 · DTS (no sound)", facts.ApplyTo(Video(), "{0} (no sound)").CodecText);
        Assert.Equal("H.264 · ? (no sound)", (facts with { AudioCodec = null }).ApplyTo(Video(), "{0} (no sound)").CodecText);
    }

    [Fact]
    public void Only_a_file_without_a_picture_is_a_sound_recording()
    {
        var sound = new MediaFacts { AudioCodec = "AAC" };
        Assert.True(sound.IsSoundOnly);
        Assert.False((sound with { Width = 1920 }).IsSoundOnly);
        Assert.False((sound with { LacksVideoDecoder = true }).IsSoundOnly);
        Assert.False(new MediaFacts().IsSoundOnly);
    }

    private static PreviewReady Video(string? text = null)
        => new("request", "video", "a.mp4", 800, 450) { TextContent = text };
}
