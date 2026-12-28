namespace QuickLook.Next.App;

internal enum PreviewKeyKind
{
    Space,
    F,
    F3,
    Escape,
    Other,
}

internal enum PreviewEscapeAction
{
    Ignore,
    CloseTextSearch,
    ClosePdfSearch,
    ClosePreview,
}

internal enum PreviewKeyCommand
{
    None,
    ClosePreview,
    OpenTextSearch,
    MoveTextSearchNext,
    MoveTextSearchPrevious,
    CloseTextSearch,
    OpenPdfSearch,
    MovePdfSearchNext,
    MovePdfSearchPrevious,
    ClosePdfSearch,
    YieldToPdfSearchBox,
    HandleEscape,
    FocusListingFilter,
}

internal enum FileKeyCommand
{
    None,
    Open,
    CopyPath,
    Delete,
}

internal readonly record struct PreviewKeyContext(
    bool ControlDown,
    bool ShiftDown,
    bool ModifierDown,
    bool FocusedControlUsesSpace,
    bool FocusedPdfSearchBox,
    bool TextPreviewVisible,
    bool TextSearchOpen,
    bool PdfPreviewVisible,
    bool PdfSearchOpen,
    bool ListingVisible,
    bool CanSpaceClose);

internal static class PreviewKeyboardPolicy
{
    public static bool ShouldHandleSpaceAsClose(bool previewActive, bool modalDialogOpen)
        => previewActive && !modalDialogOpen;

    public static PreviewEscapeAction ResolveEscape(
        bool previewActive,
        bool modalDialogOpen,
        bool textPreviewVisible,
        bool textSearchOpen,
        bool pdfPreviewVisible,
        bool pdfSearchOpen,
        bool focusedEditor)
    {
        if (!previewActive || modalDialogOpen)
            return PreviewEscapeAction.Ignore;
        if (textPreviewVisible && textSearchOpen)
            return PreviewEscapeAction.CloseTextSearch;
        if (pdfPreviewVisible && pdfSearchOpen)
            return PreviewEscapeAction.ClosePdfSearch;
        if (focusedEditor)
            return PreviewEscapeAction.Ignore;
        return PreviewEscapeAction.ClosePreview;
    }

    public static PreviewKeyCommand ResolveKeyCommand(PreviewKeyKind key, in PreviewKeyContext context)
    {
        if (key == PreviewKeyKind.Space
            && !context.ModifierDown
            && !context.FocusedControlUsesSpace
            && context.CanSpaceClose)
        {
            return PreviewKeyCommand.ClosePreview;
        }

        if (context.TextPreviewVisible)
        {
            if (context.ControlDown && key == PreviewKeyKind.F)
                return PreviewKeyCommand.OpenTextSearch;
            if (context.TextSearchOpen && key == PreviewKeyKind.F3)
                return context.ShiftDown
                    ? PreviewKeyCommand.MoveTextSearchPrevious
                    : PreviewKeyCommand.MoveTextSearchNext;
            if (context.TextSearchOpen && key == PreviewKeyKind.Escape)
                return PreviewKeyCommand.CloseTextSearch;
        }

        if (context.PdfPreviewVisible)
        {
            if (context.ControlDown && key == PreviewKeyKind.F)
                return PreviewKeyCommand.OpenPdfSearch;
            if (context.PdfSearchOpen && key == PreviewKeyKind.F3)
                return context.ShiftDown
                    ? PreviewKeyCommand.MovePdfSearchPrevious
                    : PreviewKeyCommand.MovePdfSearchNext;
            if (context.PdfSearchOpen && key == PreviewKeyKind.Escape)
                return PreviewKeyCommand.ClosePdfSearch;
            if (context.PdfSearchOpen && context.FocusedPdfSearchBox)
                return PreviewKeyCommand.YieldToPdfSearchBox;
        }

        if (key == PreviewKeyKind.Escape)
            return PreviewKeyCommand.HandleEscape;

        if (context.ListingVisible && context.ControlDown && key == PreviewKeyKind.F)
            return PreviewKeyCommand.FocusListingFilter;

        return PreviewKeyCommand.None;
    }

    /// <summary>Keys for the file as a whole, the same as in Explorer.</summary>
    /// <param name="listingVisible">Delete would seem to mean the selected entry of the list.</param>
    public static FileKeyCommand ResolveFileCommand(int virtualKey, bool controlDown, bool shiftDown, bool listingVisible)
        => (virtualKey, controlDown, shiftDown) switch
        {
            (0x0D, false, false) => FileKeyCommand.Open,
            ('C', true, true) => FileKeyCommand.CopyPath,
            (0x2E, false, false) when !listingVisible => FileKeyCommand.Delete,
            _ => FileKeyCommand.None,
        };

    public static bool IsImagePreviewActive(
        bool hasActiveImageTarget,
        bool pdfPreviewVisible,
        string? currentProbeKind,
        bool activePathIsImage)
        => hasActiveImageTarget
            || (!pdfPreviewVisible
                && (string.Equals(currentProbeKind, "image", StringComparison.OrdinalIgnoreCase)
                    || (currentProbeKind is null && activePathIsImage)));

    public static bool ShouldInterceptPreviewNavigation(
        PreviewNavigationKey key,
        bool previewActive,
        bool modalDialogOpen,
        bool modifierDown,
        bool textSearchOpen,
        bool pdfSearchOpen,
        bool pdfPreviewVisible,
        bool imagePreviewActive,
        bool focusedEditor)
        => key is PreviewNavigationKey.Left or PreviewNavigationKey.Right
            && previewActive
            && !modalDialogOpen
            && !modifierDown
            && !textSearchOpen
            && !pdfSearchOpen
            && !pdfPreviewVisible
            && imagePreviewActive
            && !focusedEditor;
}
