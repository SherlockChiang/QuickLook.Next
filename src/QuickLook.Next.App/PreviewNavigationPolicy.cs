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
    PreviousPage,
    NextPage,
    PreviousImage,
    NextImage,
    PreviousFile,
    NextFile,
}

internal static class PreviewNavigationPolicy
{
    public static PreviewNavigationAction Resolve(
        bool pagesVisible,
        bool imageVisible,
        bool modifierDown,
        PreviewNavigationKey key,
        bool fileNavigationAvailable = false)
    {
        if (modifierDown)
            return PreviewNavigationAction.None;

        if (pagesVisible)
        {
            return key switch
            {
                PreviewNavigationKey.Left or PreviewNavigationKey.Up or PreviewNavigationKey.PageUp
                    => PreviewNavigationAction.PreviousPage,
                PreviewNavigationKey.Right or PreviewNavigationKey.Down or PreviewNavigationKey.PageDown
                    => PreviewNavigationAction.NextPage,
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
