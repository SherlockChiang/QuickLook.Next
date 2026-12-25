using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class AudioWaveformTimelineTests
{
    private const int Second = AudioLevels.PerSecond;

    [Fact]
    public void AsksForTheNextPartInTimeAndForAnotherPlaceAfterAJump()
    {
        var timeline = new AudioWaveformTimeline();
        Assert.Equal(AudioWaveformLoad.Open, timeline.NextLoad(0));

        timeline.Add(Levels(20, 30), follows: false);
        Assert.Equal(AudioWaveformLoad.Open, timeline.NextLoad(19.9));
        Assert.Equal(AudioWaveformLoad.None, timeline.NextLoad(20));
        Assert.Equal(AudioWaveformLoad.None, timeline.NextLoad(38));
        Assert.Equal(AudioWaveformLoad.Continue, timeline.NextLoad(38.1));
        // The host may be late, but the same decoder is still the best one to go on.
        Assert.Equal(AudioWaveformLoad.Continue, timeline.NextLoad(54));
        Assert.Equal(AudioWaveformLoad.Open, timeline.NextLoad(56));

        timeline.Add(Levels(50, 20), follows: true);
        Assert.Equal(AudioWaveformLoad.None, timeline.NextLoad(20));
        Assert.Equal(AudioWaveformLoad.None, timeline.NextLoad(56));

        timeline.Add(new AudioLevels(70 * Second, [], Ended: true), follows: true);
        Assert.Equal(AudioWaveformLoad.None, timeline.NextLoad(69));
        // A container may claim to be longer than its sound.
        Assert.Equal(AudioWaveformLoad.None, timeline.NextLoad(500));
        Assert.Equal(AudioWaveformLoad.Open, timeline.NextLoad(5));

        timeline.Clear();
        Assert.False(timeline.HasLevels);
        Assert.Equal(0, timeline.Loudest);
        Assert.Equal(AudioWaveformLoad.Open, timeline.NextLoad(69));
    }

    [Fact]
    public void LevelsThatDoNotFollowReplaceTheOldOnes()
    {
        var timeline = new AudioWaveformTimeline();
        timeline.Add(Levels(0, 20, loudness: 1), follows: false);
        timeline.Add(Levels(100, 20, loudness: 0.25), follows: true);
        Assert.Empty(timeline.CreateBars(0, 90, 0.1));
        Assert.Equal(200, timeline.CreateBars(90, 130, 0.1).Count);
        Assert.Equal(1, timeline.Loudest);
    }

    [Fact]
    public void BarsStayAtTheirMomentWhileTheWindowMoves()
    {
        var timeline = new AudioWaveformTimeline();
        var values = new byte[60 * Second];
        new Random(1).NextBytes(values);
        timeline.Add(new AudioLevels(3, values, Ended: false), follows: false);
        double barSeconds = AudioWaveformTimeline.BarSeconds(70.4);
        List<AudioWaveformBar> all = timeline.CreateBars(-10, 100, barSeconds);
        for (double from = 5; from < 40; from += 0.37)
        {
            List<AudioWaveformBar> bars = timeline.CreateBars(from, from + 10, barSeconds);
            Assert.InRange(bars[0].Time, from - barSeconds, from + barSeconds);
            Assert.InRange(bars[^1].Time, from + 10 - barSeconds, from + 10 + barSeconds);
            int offset = all.IndexOf(bars[0]);
            Assert.True(offset >= 0);
            Assert.Equal(all.GetRange(offset, bars.Count), bars);
        }
    }

    [Theory]
    [InlineData(70.4, 3)]
    [InlineData(43.6, 4)]
    [InlineData(400, 1)]
    public void BarsCoverWholeLevelsAndNeverCrowd(double pixelsPerSecond, int levels)
    {
        double seconds = AudioWaveformTimeline.BarSeconds(pixelsPerSecond);
        Assert.Equal((double)levels / Second, seconds, 9);
        Assert.True(seconds * pixelsPerSecond >= 4);
        Assert.Equal(0, AudioWaveformTimeline.BarSeconds(0));
        Assert.Empty(new AudioWaveformTimeline().CreateBars(0, 10, seconds));
    }

    [Fact]
    public void ABarShowsTheAverageOfItsLevels()
    {
        var timeline = new AudioWaveformTimeline();
        timeline.Add(new AudioLevels(0, [0, 0, 255, 255, 255, 255, 0], Ended: true), follows: false);
        List<AudioWaveformBar> bars = timeline.CreateBars(0, 10, 4.0 / Second);
        Assert.Equal([0.5, 2.0 / 3], bars.Select(bar => Math.Round(bar.Loudness, 6)).Select(value => value == 0.666667 ? 2.0 / 3 : value));
        Assert.Equal([0.05, 0.15], bars.Select(bar => Math.Round(bar.Time, 6)));
    }

    [Fact]
    public void MessagesRoundTripAndLevelsAreBounded()
    {
        ControlMessage[] messages =
        [
            new PreviewAudioWaveformOpen("id", "wave", 5, 9, "a.mp3", 61_500),
            new PreviewAudioWaveformContinue("id", "wave"),
            new PreviewAudioWaveformClose("wave"),
        ];
        Assert.All(messages, message => Assert.Equal(message, ProtocolJson.Deserialize(ProtocolJson.Serialize(message))));

        var ready = Assert.IsType<PreviewAudioWaveformReady>(ProtocolJson.Deserialize(
            ProtocolJson.Serialize(new PreviewAudioWaveformReady("id", new AudioLevels(7, [0, 9, 255], Ended: true)))));
        AudioLevels levels = Assert.IsType<AudioLevels>(ready.Levels);
        Assert.Equal([0, 9, 255], levels.Values);
        Assert.Equal(7, levels.First);
        Assert.True(levels.Ended && levels.IsValid());
        Assert.True((levels with { Values = [] }).IsValid());
        Assert.False((levels with { Values = [], Ended = false }).IsValid());
        Assert.False((levels with { Values = null! }).IsValid());
        Assert.False((levels with { First = -1 }).IsValid());
        Assert.False((levels with { Values = new byte[AudioLevels.MaxCount + 1] }).IsValid());
    }

    [Fact]
    public void LoudnessSurvivesTheByte()
    {
        foreach (double loudness in new[] { 0, 0.001, 0.01, 0.1, 0.5, 1 })
            Assert.Equal(loudness, AudioLevels.Decode(AudioLevels.Encode(loudness)), 0.004);
        Assert.Equal(255, AudioLevels.Encode(2));
        Assert.Equal(0, AudioLevels.Encode(-1));
    }

    [Fact]
    public void FormatsThatOnlyThePlayerDecodesHaveNoWaveform()
    {
        Assert.True(MediaPlaybackPolicy.HasWaveform(".MP3"));
        Assert.True(MediaPlaybackPolicy.HasWaveform(".flac"));
        Assert.False(MediaPlaybackPolicy.HasWaveform(".Opus"));
        Assert.False(MediaPlaybackPolicy.HasWaveform(".mid"));
    }

    private static AudioLevels Levels(int second, int seconds, double loudness = 0.5)
        => new(second * Second, Enumerable.Repeat(AudioLevels.Encode(loudness), seconds * Second).ToArray(), Ended: false);
}
