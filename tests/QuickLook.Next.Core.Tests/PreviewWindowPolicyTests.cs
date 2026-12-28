using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewWindowPolicyTests
{
    [Theory]
    [InlineData("standard", false)]
    [InlineData("always-on-top", true)]
    public void Pin_overrides_only_the_current_level(string setting, bool normallyOnTop)
    {
        Assert.Equal(PreviewWindowLevel.AlwaysOnTop, PreviewWindowPolicy.ParseLevel(setting, pinned: true));
        Assert.Equal(normallyOnTop, PreviewWindowPolicy.ParseLevel(setting, pinned: false) == PreviewWindowLevel.AlwaysOnTop);
    }

    [Theory]
    [InlineData("standard", (int)PreviewWindowLevel.Standard)]
    [InlineData("always-on-top", (int)PreviewWindowLevel.AlwaysOnTop)]
    public void Supported_window_levels_parse_deterministically(string setting, int expectedLevel)
    {
        Assert.True(PreviewWindowPolicy.IsSupportedLevel(setting));
        Assert.Equal((PreviewWindowLevel)expectedLevel, PreviewWindowPolicy.ParseLevel(setting));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("topmost")]
    public void Invalid_window_levels_fail_validation_and_parse_to_standard(string? setting)
    {
        Assert.False(PreviewWindowPolicy.IsSupportedLevel(setting));
        Assert.Equal(PreviewWindowLevel.Standard, PreviewWindowPolicy.ParseLevel(setting));
    }

    [Fact]
    public void Focus_loss_closes_only_a_visible_inactive_preview_when_enabled()
        => Assert.True(
            PreviewWindowPolicy.ShouldCloseAfterDeactivation(
                closeOnFocusLoss: true,
                previewVisible: true,
                windowActivated: false,
                modalDialogOpen: false,
                ownedWindowOpen: false));

    [Theory]
    [InlineData(false, true, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, false, false, true)]
    public void Focus_loss_close_is_suppressed_for_nonterminal_activation_states(
        bool closeOnFocusLoss,
        bool previewVisible,
        bool windowActivated,
        bool modalDialogOpen,
        bool ownedWindowOpen)
        => Assert.False(
            PreviewWindowPolicy.ShouldCloseAfterDeactivation(
                closeOnFocusLoss,
                previewVisible,
                windowActivated,
                modalDialogOpen,
                ownedWindowOpen));

    [Theory]
    [InlineData(10, 20, 800, 600, false)]
    [InlineData(11, 20, 800, 600, true)]
    [InlineData(10, 21, 800, 600, true)]
    [InlineData(10, 20, 801, 600, true)]
    [InlineData(10, 20, 800, 601, true)]
    public void Window_moves_only_when_its_bounds_change(int x, int y, int width, int height, bool expected)
        => Assert.Equal(expected, PreviewWindowPolicy.NeedsMoveOrResize((10, 20), (800, 600), (x, y), (width, height)));
}
