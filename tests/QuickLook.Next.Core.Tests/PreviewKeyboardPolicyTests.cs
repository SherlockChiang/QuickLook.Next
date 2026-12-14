using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewKeyboardPolicyTests
{
    private static readonly PreviewKeyContext InactiveContext = new(
        ControlDown: false,
        ShiftDown: false,
        ModifierDown: false,
        FocusedControlUsesSpace: false,
        FocusedPdfSearchBox: false,
        TextPreviewVisible: false,
        TextSearchOpen: false,
        PdfPreviewVisible: false,
        PdfSearchOpen: false,
        ListingVisible: false,
        CanSpaceClose: false);

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void ShouldHandleSpaceAsClose_respects_preview_active_and_modal_dialog(
        bool previewActive,
        bool modalDialogOpen,
        bool expected)
        => Assert.Equal(
            expected,
            PreviewKeyboardPolicy.ShouldHandleSpaceAsClose(previewActive, modalDialogOpen));

    [Theory]
    [InlineData(false, false, true, true, true, true, false, nameof(PreviewEscapeAction.Ignore))]
    [InlineData(true, true, true, true, true, true, false, nameof(PreviewEscapeAction.Ignore))]
    [InlineData(true, false, true, true, true, true, true, nameof(PreviewEscapeAction.CloseTextSearch))]
    [InlineData(true, false, false, true, true, true, true, nameof(PreviewEscapeAction.ClosePdfSearch))]
    [InlineData(true, false, false, false, true, false, true, nameof(PreviewEscapeAction.Ignore))]
    [InlineData(true, false, false, true, false, true, true, nameof(PreviewEscapeAction.Ignore))]
    [InlineData(true, false, true, false, true, false, false, nameof(PreviewEscapeAction.ClosePreview))]
    public void ResolveEscape_enforces_modal_search_editor_and_close_priority(
        bool previewActive,
        bool modalDialogOpen,
        bool textPreviewVisible,
        bool textSearchOpen,
        bool pdfPreviewVisible,
        bool pdfSearchOpen,
        bool focusedEditor,
        string expectedName)
    {
        var expected = Enum.Parse<PreviewEscapeAction>(expectedName);
        var actual = PreviewKeyboardPolicy.ResolveEscape(
            previewActive,
            modalDialogOpen,
            textPreviewVisible,
            textSearchOpen,
            pdfPreviewVisible,
            pdfSearchOpen,
            focusedEditor);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    public void ResolveKeyCommand_space_close_honors_modifiers_focus_and_can_close(
        bool modifierDown,
        bool focusedControlUsesSpace,
        bool canSpaceClose,
        bool expectClose)
    {
        var context = InactiveContext with
        {
            ModifierDown = modifierDown,
            FocusedControlUsesSpace = focusedControlUsesSpace,
            CanSpaceClose = canSpaceClose,
        };

        var expected = expectClose ? PreviewKeyCommand.ClosePreview : PreviewKeyCommand.None;
        Assert.Equal(expected, PreviewKeyboardPolicy.ResolveKeyCommand(PreviewKeyKind.Space, context));
    }

    [Theory]
    [InlineData(nameof(PreviewKeyKind.F), true, false, false, nameof(PreviewKeyCommand.OpenTextSearch))]
    [InlineData(nameof(PreviewKeyKind.F), false, false, false, nameof(PreviewKeyCommand.None))]
    [InlineData(nameof(PreviewKeyKind.F3), false, false, true, nameof(PreviewKeyCommand.MoveTextSearchNext))]
    [InlineData(nameof(PreviewKeyKind.F3), false, true, true, nameof(PreviewKeyCommand.MoveTextSearchPrevious))]
    [InlineData(nameof(PreviewKeyKind.F3), false, false, false, nameof(PreviewKeyCommand.None))]
    [InlineData(nameof(PreviewKeyKind.Escape), false, false, true, nameof(PreviewKeyCommand.CloseTextSearch))]
    [InlineData(nameof(PreviewKeyKind.Escape), false, false, false, nameof(PreviewKeyCommand.HandleEscape))]
    public void ResolveKeyCommand_routes_text_search_shortcuts(
        string keyName,
        bool controlDown,
        bool shiftDown,
        bool textSearchOpen,
        string expectedName)
    {
        var key = Enum.Parse<PreviewKeyKind>(keyName);
        var expected = Enum.Parse<PreviewKeyCommand>(expectedName);
        var context = InactiveContext with
        {
            ControlDown = controlDown,
            ShiftDown = shiftDown,
            ModifierDown = controlDown || shiftDown,
            TextPreviewVisible = true,
            TextSearchOpen = textSearchOpen,
        };

        Assert.Equal(expected, PreviewKeyboardPolicy.ResolveKeyCommand(key, context));
    }

    [Theory]
    [InlineData(nameof(PreviewKeyKind.F), true, false, false, false, nameof(PreviewKeyCommand.OpenPdfSearch))]
    [InlineData(nameof(PreviewKeyKind.F3), false, false, true, false, nameof(PreviewKeyCommand.MovePdfSearchNext))]
    [InlineData(nameof(PreviewKeyKind.F3), false, true, true, true, nameof(PreviewKeyCommand.MovePdfSearchPrevious))]
    [InlineData(nameof(PreviewKeyKind.Escape), false, false, true, true, nameof(PreviewKeyCommand.ClosePdfSearch))]
    [InlineData(nameof(PreviewKeyKind.Other), false, false, true, true, nameof(PreviewKeyCommand.YieldToPdfSearchBox))]
    [InlineData(nameof(PreviewKeyKind.Other), false, false, true, false, nameof(PreviewKeyCommand.None))]
    [InlineData(nameof(PreviewKeyKind.Escape), false, false, false, false, nameof(PreviewKeyCommand.HandleEscape))]
    public void ResolveKeyCommand_routes_pdf_search_shortcuts_and_yields_when_box_focused(
        string keyName,
        bool controlDown,
        bool shiftDown,
        bool pdfSearchOpen,
        bool focusedPdfSearchBox,
        string expectedName)
    {
        var key = Enum.Parse<PreviewKeyKind>(keyName);
        var expected = Enum.Parse<PreviewKeyCommand>(expectedName);
        var context = InactiveContext with
        {
            ControlDown = controlDown,
            ShiftDown = shiftDown,
            ModifierDown = controlDown || shiftDown,
            PdfPreviewVisible = true,
            PdfSearchOpen = pdfSearchOpen,
            FocusedPdfSearchBox = focusedPdfSearchBox,
        };

        Assert.Equal(expected, PreviewKeyboardPolicy.ResolveKeyCommand(key, context));
    }

    [Theory]
    [InlineData(true, true, nameof(PreviewKeyKind.F), nameof(PreviewKeyCommand.FocusListingFilter))]
    [InlineData(true, false, nameof(PreviewKeyKind.F), nameof(PreviewKeyCommand.None))]
    [InlineData(false, true, nameof(PreviewKeyKind.F), nameof(PreviewKeyCommand.None))]
    [InlineData(true, true, nameof(PreviewKeyKind.Other), nameof(PreviewKeyCommand.None))]
    public void ResolveKeyCommand_focuses_listing_filter_only_for_ctrl_f_when_visible(
        bool listingVisible,
        bool controlDown,
        string keyName,
        string expectedName)
    {
        var key = Enum.Parse<PreviewKeyKind>(keyName);
        var expected = Enum.Parse<PreviewKeyCommand>(expectedName);
        var context = InactiveContext with
        {
            ControlDown = controlDown,
            ModifierDown = controlDown,
            ListingVisible = listingVisible,
        };

        Assert.Equal(expected, PreviewKeyboardPolicy.ResolveKeyCommand(key, context));
    }
}
