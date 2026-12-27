using QuickLook.Next.App;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class MediaPlaybackPolicyTests
{
    [Theory]
    [InlineData(0x25, false, false, MediaKeyCommand.Seek, -5)]
    [InlineData(0x27, false, false, MediaKeyCommand.Seek, 5)]
    [InlineData(0x25, false, true, MediaKeyCommand.Seek, -30)]
    [InlineData(0x27, false, true, MediaKeyCommand.Seek, 30)]
    [InlineData(0xDB, false, false, MediaKeyCommand.ChangeRate, -1)]
    [InlineData(0xDD, false, false, MediaKeyCommand.ChangeRate, 1)]
    [InlineData(0xBC, false, false, MediaKeyCommand.StepFrame, -1)]
    [InlineData(0xBE, false, false, MediaKeyCommand.StepFrame, 1)]
    [InlineData(0xBE, false, true, MediaKeyCommand.None, 0)]
    [InlineData((int)'M', false, false, MediaKeyCommand.ToggleMute, 0)]
    [InlineData((int)'P', false, false, MediaKeyCommand.TogglePlayback, 0)]
    [InlineData(0x20, false, false, MediaKeyCommand.TogglePlayback, 0)]
    [InlineData(0x20, true, false, MediaKeyCommand.None, 0)]
    [InlineData(0x20, false, true, MediaKeyCommand.None, 0)]
    [InlineData((int)'C', true, false, MediaKeyCommand.CopyFrame, 0)]
    [InlineData((int)'C', false, false, MediaKeyCommand.None, 0)]
    [InlineData((int)'C', true, true, MediaKeyCommand.None, 0)]
    // Up and Down still switch files.
    [InlineData(0x26, false, false, MediaKeyCommand.None, 0)]
    [InlineData(0x28, false, false, MediaKeyCommand.None, 0)]
    [InlineData(0x27, true, false, MediaKeyCommand.None, 0)]
    [InlineData((int)'M', true, false, MediaKeyCommand.None, 0)]
    internal void Media_keys_resolve(int key, bool control, bool shift, MediaKeyCommand command, int amount)
        => Assert.Equal((command, amount), MediaPlaybackPolicy.Resolve(key, control, shift, engaged: true));

    [Theory]
    [InlineData(false, MediaKeyCommand.ClosePreview)]
    [InlineData(true, MediaKeyCommand.TogglePlayback)]
    internal void Only_explicit_player_interaction_gives_Space_to_playback(bool engaged, MediaKeyCommand expected)
    {
        Assert.Equal(expected, MediaPlaybackPolicy.Resolve(0x20, false, false, engaged).Command);
        Assert.Equal(MediaKeyCommand.TogglePlayback, MediaPlaybackPolicy.Resolve('P', false, false, engaged).Command);
        Assert.Equal(MediaKeyCommand.None, MediaPlaybackPolicy.Resolve(0x20, true, false, engaged).Command);
        Assert.Equal(MediaKeyCommand.None, MediaPlaybackPolicy.Resolve(0x20, false, true, engaged).Command);
    }

    [Theory]
    [InlineData(MediaKeyCommand.Seek, true)]
    [InlineData(MediaKeyCommand.StepFrame, true)]
    [InlineData(MediaKeyCommand.ChangeRate, true)]
    [InlineData(MediaKeyCommand.CopyFrame, false)]
    [InlineData(MediaKeyCommand.ClosePreview, false)]
    [InlineData(MediaKeyCommand.ToggleMute, false)]
    [InlineData(MediaKeyCommand.TogglePlayback, false)]
    internal void A_held_key_moves_on_but_never_flips_a_switch_again(MediaKeyCommand command, bool acts)
        => Assert.Equal(acts, MediaPlaybackPolicy.ActsWhileHeld(command));

    [Theory]
    // Landscape and portrait keep their shape inside the largest window, and are never enlarged.
    [InlineData(1920, 1080, 1200, 675)]
    [InlineData(1080, 1920, 480, 800)]
    [InlineData(640, 480, 640, 480)]
    [InlineData(3840, 1080, 1200, 337.5)]
    // Tiny videos leave room for the player's buttons.
    [InlineData(160, 120, 480, 270)]
    // Without a size the player opens as before.
    [InlineData(0, 0, 800, 450)]
    [InlineData(1920, 0, 800, 450)]
    public void The_window_follows_the_video(int width, int height, double expectedWidth, double expectedHeight)
        => Assert.Equal(
            (expectedWidth, expectedHeight),
            MediaPlaybackPolicy.FitContent(width, height, 800, 450, (1200, 800)));

    [Fact]
    public void Minimum_video_size_never_exceeds_a_small_screen()
        => Assert.Equal((300, 200), MediaPlaybackPolicy.FitContent(160, 120, 800, 450, (300, 200)));

    [Theory]
    [InlineData(0, 0, 1920u, 1080u, true)]
    [InlineData(1920, 1080, 1920u, 1080u, false)]
    [InlineData(1920, 1080, 1920u, 1088u, false)]
    [InlineData(1920, 1080, 1080u, 1920u, true)]
    // Sound files have no picture.
    [InlineData(0, 0, 0u, 0u, false)]
    [InlineData(1920, 1080, 0u, 0u, false)]
    [InlineData(0, 0, uint.MaxValue, 1080u, false)]
    public void The_player_corrects_only_a_missing_or_wrong_size(
        int knownWidth, int knownHeight, uint naturalWidth, uint naturalHeight, bool corrects)
        => Assert.Equal(corrects, MediaPlaybackPolicy.CorrectsSize(knownWidth, knownHeight, naturalWidth, naturalHeight));

    [Theory]
    [InlineData(10, 60, 5, 15)]
    [InlineData(3, 60, -5, 0)]
    [InlineData(58, 60, 5, 60)]
    [InlineData(60, 60, -30, 30)]
    public void Seeking_stays_inside_the_file(int from, int duration, int seconds, int expected)
        => Assert.Equal(
            TimeSpan.FromSeconds(expected),
            MediaPlaybackPolicy.SeekTarget(TimeSpan.FromSeconds(from), TimeSpan.FromSeconds(duration), seconds));

    [Theory]
    [InlineData(30)]
    [InlineData(25)]
    [InlineData(29.97)]
    [InlineData(23.976)]
    [InlineData(60)]
    public void Stepping_visits_every_frame_once(double rate)
    {
        // The player shows the frame that a position lies in, and reports whole ticks.
        int Shown(TimeSpan position) => (int)Math.Floor(position.TotalSeconds * rate + 1e-4);
        TimeSpan position = TimeSpan.FromSeconds(200 / rate);
        for (int frame = Shown(position) - 1; frame >= 0; frame--)
        {
            position = MediaPlaybackPolicy.PreviousFrame(position, rate);
            Assert.Equal(frame, Shown(position));
        }
        Assert.Equal(TimeSpan.Zero, MediaPlaybackPolicy.PreviousFrame(position, rate));

        TimeSpan duration = TimeSpan.FromSeconds(200 / rate);
        for (int frame = 1; frame < 200; frame++)
        {
            position = MediaPlaybackPolicy.NextFrame(position, duration, rate);
            Assert.Equal(frame, Shown(position));
        }
        Assert.Equal(position, MediaPlaybackPolicy.NextFrame(position, duration, rate));
    }

    [Theory]
    [InlineData(true, false, false, false, false)]
    // A dragged timeline, a button reached with Tab and an open menu are all in use.
    [InlineData(true, true, false, false, true)]
    [InlineData(true, false, true, false, true)]
    [InlineData(true, false, false, true, true)]
    // A sound file has nothing else to look at.
    [InlineData(false, false, false, false, true)]
    public void Idle_controls_leave_only_a_picture(
        bool showsPicture, bool pointerDown, bool keyboardInControls, bool menuOpen, bool keeps)
        => Assert.Equal(keeps, MediaPlaybackPolicy.KeepsControls(showsPicture, pointerDown, keyboardInControls, menuOpen));

    [Theory]
    [InlineData(0, 10_000, true, false)]
    [InlineData(10, 10_000, true, false)]
    [InlineData(40, 10_000, true, true)]
    // A clip of one frame ends at once, and a paused player will not move on.
    [InlineData(20, 20, true, true)]
    [InlineData(10, 10_000, false, true)]
    [InlineData(0, 0, false, false)]
    public void The_first_picture_is_awaited(int position, int duration, bool isPlaying, bool expected)
        => Assert.Equal(expected, MediaPlaybackPolicy.HasFirstPicture(
            TimeSpan.FromMilliseconds(position), TimeSpan.FromMilliseconds(duration), isPlaying));

    [Theory]
    [InlineData(1, 1, 1.25)]
    [InlineData(1, -1, 0.75)]
    [InlineData(2, 1, 2)]
    [InlineData(0.5, -1, 0.5)]
    // A speed that is not listed.
    [InlineData(0.25, 1, 0.5)]
    [InlineData(0.25, -1, 0.25)]
    public void Speed_moves_one_step(double current, int steps, double expected)
        => Assert.Equal(expected, MediaPlaybackPolicy.NextRate(current, steps));

    [Theory]
    [InlineData(0, 20, "0:00")]
    [InlineData(65.9, 600, "1:05")]
    [InlineData(-1, 20, "0:00")]
    // Every moment of a long file is written with hours, so that the text keeps its form.
    [InlineData(65, 3600, "0:01:05")]
    [InlineData(3725, 7200, "1:02:05")]
    [InlineData(100_000, 100_000, "27:46:40")]
    // The position can run a little past the length that the file states.
    [InlineData(3600, 3599, "1:00:00")]
    public void Moments_are_written_in_minutes_until_they_need_hours(double seconds, double duration, string expected)
        => Assert.Equal(expected, MediaPlaybackPolicy.FormatTime(
            TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(duration)));

    [Fact]
    public void The_loudspeaker_shows_the_volume()
    {
        string[] icons =
        [
            MediaPlaybackPolicy.VolumeGlyph(1, isMuted: true),
            .. new[] { 0, 0.2, 0.5, 1 }.Select(volume => MediaPlaybackPolicy.VolumeGlyph(volume, isMuted: false)),
        ];
        Assert.Equal(icons.Length, icons.Distinct().Count());
        Assert.Equal(icons[0], MediaPlaybackPolicy.VolumeGlyph(0, isMuted: true));
    }

    [Theory]
    [InlineData(null, null, "Track 2")]
    [InlineData("  ", "und", "Track 2")]
    [InlineData("Commentary", "", "Commentary")]
    // Not a language that .NET knows, so it is shown as it is.
    [InlineData(null, "not a language", "not a language")]
    [InlineData("Two\r\n\tlines", null, "Two lines")]
    public void A_track_has_its_own_name_or_a_number(string? label, string? language, string expected)
        => Assert.Equal(expected, MediaPlaybackPolicy.TrackName(label, language, 1, "Track {0}"));

    [Fact]
    public void A_track_names_its_language_once_and_never_widens_the_menu()
    {
        string english = System.Globalization.CultureInfo.GetCultureInfo("en").DisplayName;
        Assert.Equal(english, MediaPlaybackPolicy.TrackName(null, "en", 0, "{0}"));
        Assert.Equal(english, MediaPlaybackPolicy.TrackName(english, "en", 0, "{0}"));
        Assert.Equal($"Commentary ({english})", MediaPlaybackPolicy.TrackName("Commentary", "en", 0, "{0}"));
        Assert.Equal(new string('x', 60) + "…", MediaPlaybackPolicy.TrackName(new string('x', 5000), null, 0, "{0}"));
    }

    [Theory]
    [InlineData(0.4, 0.4)]
    [InlineData(-1, 0)]
    [InlineData(7, 1)]
    [InlineData(double.NaN, 1)]
    public void Saved_volume_is_kept_in_range(double saved, double expected)
        => Assert.Equal(expected, MediaPlaybackPolicy.NormalizeVolume(saved));
}
