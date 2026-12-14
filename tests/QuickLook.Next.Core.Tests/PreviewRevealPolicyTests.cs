using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewRevealPolicyTests
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void ShouldReuseVisibleLoadingIndicator_requires_visible_non_hidden_window(
        bool isVisible,
        bool isTemporarilyHidden,
        bool expected)
        => Assert.Equal(
            expected,
            PreviewRevealPolicy.ShouldReuseVisibleLoadingIndicator(isVisible, isTemporarilyHidden));

    [Theory]
    [InlineData((int)PreviewNavigationSource.ExplorerOpen, true)]
    [InlineData((int)PreviewNavigationSource.ExplorerSwitch, false)]
    [InlineData((int)PreviewNavigationSource.WindowNavigation, false)]
    public void ShouldActivateLoadingShell_only_activates_on_initial_explorer_open(
        int sourceValue,
        bool expected)
        => Assert.Equal(
            expected,
            PreviewRevealPolicy.ShouldActivateLoadingShell((PreviewNavigationSource)sourceValue));

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    public void ShouldWaitForTextContent_only_waits_for_final_unready_text_preview(
        bool finalContent,
        bool textPreviewVisible,
        bool contentReady,
        bool expected)
        => Assert.Equal(
            expected,
            PreviewRevealPolicy.ShouldWaitForTextContent(
                finalContent,
                textPreviewVisible,
                contentReady));

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void ShouldShowWindowOnReveal_shows_when_hidden_or_temporarily_hidden(
        bool isVisible,
        bool isTemporarilyHidden,
        bool expected)
        => Assert.Equal(
            expected,
            PreviewRevealPolicy.ShouldShowWindowOnReveal(isVisible, isTemporarilyHidden));

    [Theory]
    [InlineData(false, false, nameof(PreviewRevealAnnouncement.Placeholder))]
    [InlineData(false, true, nameof(PreviewRevealAnnouncement.Placeholder))]
    [InlineData(true, false, nameof(PreviewRevealAnnouncement.Completed))]
    [InlineData(true, true, nameof(PreviewRevealAnnouncement.Aborted))]
    public void ResolveAnnouncement_distinguishes_placeholder_completed_and_aborted(
        bool finalContent,
        bool isError,
        string expectedName)
        => Assert.Equal(
            Enum.Parse<PreviewRevealAnnouncement>(expectedName),
            PreviewRevealPolicy.ResolveAnnouncement(finalContent, isError));

    [Theory]
    [InlineData(true, "QuickLookNextLight.ico")]
    [InlineData(false, "QuickLookNextDark.ico")]
    public void ResolveTrayIconFileName_selects_theme_variant(
        bool isLightTheme,
        string expected)
        => Assert.Equal(expected, PreviewRevealPolicy.ResolveTrayIconFileName(isLightTheme));
}
