namespace QuickLook.Next.App;

internal enum PreviewNavigationKey
{
    Other,
    Left,
    Right,
    Up,
    Down,
    PageUp,
    PageDown,
}

internal enum PreviewNavigationAction
{
    None,
    PreviousPdfPage,
    NextPdfPage,
    PreviousImage,
    NextImage,
    PreviousFile,
    NextFile,
}

internal static class PreviewNavigationPolicy
{
    public static PreviewNavigationAction Resolve(
        bool pdfVisible,
        bool imageVisible,
        bool modifierDown,
        PreviewNavigationKey key,
        bool fileNavigationAvailable = false)
    {
        if (modifierDown)
            return PreviewNavigationAction.None;

        if (pdfVisible)
        {
            return key switch
            {
                PreviewNavigationKey.Left or PreviewNavigationKey.Up or PreviewNavigationKey.PageUp
                    => PreviewNavigationAction.PreviousPdfPage,
                PreviewNavigationKey.Right or PreviewNavigationKey.Down or PreviewNavigationKey.PageDown
                    => PreviewNavigationAction.NextPdfPage,
                _ => PreviewNavigationAction.None,
            };
        }

        return key switch
        {
            PreviewNavigationKey.Left or PreviewNavigationKey.Up when imageVisible
                => PreviewNavigationAction.PreviousImage,
            PreviewNavigationKey.Right or PreviewNavigationKey.Down when imageVisible
                => PreviewNavigationAction.NextImage,
            PreviewNavigationKey.Left or PreviewNavigationKey.Up when fileNavigationAvailable
                => PreviewNavigationAction.PreviousFile,
            PreviewNavigationKey.Right or PreviewNavigationKey.Down when fileNavigationAvailable
                => PreviewNavigationAction.NextFile,
            _ => PreviewNavigationAction.None,
        };
    }
}
