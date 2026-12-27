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
    [InlineData((int)'M', false, false, MediaKeyCommand.ToggleMute, 0)]
    [InlineData((int)'P', false, false, MediaKeyCommand.TogglePlayback, 0)]
    // Up and Down still switch files, and Space still closes.
    [InlineData(0x26, false, false, MediaKeyCommand.None, 0)]
    [InlineData(0x28, false, false, MediaKeyCommand.None, 0)]
    [InlineData(0x20, false, false, MediaKeyCommand.None, 0)]
    [InlineData(0x27, true, false, MediaKeyCommand.None, 0)]
    [InlineData((int)'M', true, false, MediaKeyCommand.None, 0)]
    internal void Media_keys_resolve(int key, bool control, bool shift, MediaKeyCommand command, int amount)
        => Assert.Equal((command, amount), MediaPlaybackPolicy.Resolve(key, control, shift));

    [Theory]
    [InlineData(MediaKeyCommand.Seek, true)]
    [InlineData(MediaKeyCommand.ChangeRate, true)]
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
    // The player's own menu also offers a quarter of the speed.
    [InlineData(0.25, 1, 0.5)]
    [InlineData(0.25, -1, 0.25)]
    public void Speed_moves_one_step(double current, int steps, double expected)
        => Assert.Equal(expected, MediaPlaybackPolicy.NextRate(current, steps));

    [Theory]
    [InlineData(0.4, 0.4)]
    [InlineData(-1, 0)]
    [InlineData(7, 1)]
    [InlineData(double.NaN, 1)]
    public void Saved_volume_is_kept_in_range(double saved, double expected)
        => Assert.Equal(expected, MediaPlaybackPolicy.NormalizeVolume(saved));
}
