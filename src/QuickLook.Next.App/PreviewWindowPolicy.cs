namespace QuickLook.Next.App;

internal enum PreviewWindowLevel
{
    Standard,
    AlwaysOnTop,
}

internal static class PreviewWindowPolicy
{
    public const string StandardLevelSetting = "standard";
    public const string AlwaysOnTopLevelSetting = "always-on-top";

    public static bool IsSupportedLevel(string? value)
        => value is StandardLevelSetting or AlwaysOnTopLevelSetting;

    public static PreviewWindowLevel ParseLevel(string? value, bool pinned = false)
        => pinned || value == AlwaysOnTopLevelSetting
            ? PreviewWindowLevel.AlwaysOnTop
            : PreviewWindowLevel.Standard;

    // Moving a visible window waits for the compositor, so skip it between same-sized previews.
    public static bool NeedsMoveOrResize(
        (int X, int Y) position, (int Width, int Height) size,
        (int X, int Y) targetPosition, (int Width, int Height) targetSize)
        => position != targetPosition || size != targetSize;

    public static bool ShouldCloseAfterDeactivation(
        bool closeOnFocusLoss,
        bool previewVisible,
        bool windowActivated,
        bool modalDialogOpen,
        bool ownedWindowOpen)
        => closeOnFocusLoss
            && previewVisible
            && !windowActivated
            && !modalDialogOpen
            && !ownedWindowOpen;
}
