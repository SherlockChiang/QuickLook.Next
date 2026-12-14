namespace QuickLook.Next.App;

internal enum PreviewRevealAnnouncement
{
    Placeholder,
    Completed,
    Aborted,
}

internal static class PreviewRevealPolicy
{
    public static bool ShouldActivateLoadingShell(PreviewNavigationSource source)
        => source == PreviewNavigationSource.ExplorerOpen;

    public static bool ShouldWaitForTextContent(bool finalContent, bool textPreviewVisible, bool contentReady)
        => finalContent && textPreviewVisible && !contentReady;

    public static PreviewRevealAnnouncement ResolveAnnouncement(bool finalContent, bool isError)
        => !finalContent
            ? PreviewRevealAnnouncement.Placeholder
            : isError
                ? PreviewRevealAnnouncement.Aborted
                : PreviewRevealAnnouncement.Completed;
}
