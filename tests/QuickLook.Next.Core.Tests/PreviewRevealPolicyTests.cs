using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewRevealPolicyTests
{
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
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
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
}
