using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// Keyboard ownership is split by focus owner: the initial Explorer open transfers focus to the
// preview, later Explorer switches keep shell focus, and this router covers keys typed while
// the preview window owns focus. The full consumer matrix lives in docs/keyboard-focus-consumers.md.
internal sealed class PreviewKeyboardRouter(
    PreviewDialogs dialogs,
    PreviewSearchController search,
    PreviewPagerBar pager,
    PreviewImageInput imageInput,
    ShellNavigationController shellNavigation,
    Func<bool> isPreviewActiveForClose,
    Func<bool> isImagePreviewActive,
    Func<IPagedPreview?> activePages,
    Func<VirtualKey, bool, bool, bool> zoomPages,
    ListingPreviewPresenter listingPresenter,
    MediaPreviewPresenter mediaPresenter,
    Action queueCloseIntent,
    FrameworkElement ListingPanel)
{
    private bool _keyboardCloseQueued;

    public void ResetCloseQueue()
        => _keyboardCloseQueued = false;

    public void OnRootGridPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool modifierDown = IsVirtualKeyDown(VirtualKey.Shift)
            || IsVirtualKeyDown(VirtualKey.Control)
            || IsVirtualKeyDown(VirtualKey.Menu);
        // A desktop window only reports its focus for a given XamlRoot.
        object? focusedElement = FocusManager.GetFocusedElement(((UIElement)sender).XamlRoot);
        if (TryNavigationShortcut(e.Key, IsVirtualKeyDown(VirtualKey.Control),
                IsVirtualKeyDown(VirtualKey.Shift) || IsVirtualKeyDown(VirtualKey.Menu))
            || TryHandleMediaKey(e.Key, e.KeyStatus.WasKeyDown, focusedElement)
            || TryCloseFromClickedButton(e.Key, modifierDown, e.KeyStatus.WasKeyDown, focusedElement))
        {
            e.Handled = true;
            return;
        }
        bool focusedEditor = focusedElement is TextBox or PasswordBox or AutoSuggestBox;
        if (PreviewKeyboardPolicy.ShouldInterceptPreviewNavigation(
                ToNavigationKey(e.Key),
                isPreviewActiveForClose(),
                dialogs.IsOpen,
                modifierDown,
                search.TextSearchOpen,
                search.PdfSearchOpen,
                search.PdfPreviewVisible,
                isImagePreviewActive(),
                focusedEditor)
            && TryHandleNavigation(e.Key, modifierDown))
        {
            e.Handled = true;
        }
    }

    // Tunnelled, because the timeline would otherwise take the arrows. Space belongs to a button only
    // when it was reached with Tab: after a click it pauses, wherever the click was.
    private bool TryHandleMediaKey(VirtualKey key, bool repeat, object? focusedElement)
    {
        if (!isPreviewActiveForClose() || dialogs.IsOpen || IsVirtualKeyDown(VirtualKey.Menu))
            return false;
        if (key == VirtualKey.Space && focusedElement is ButtonBase && mediaPresenter.HasKeyboardFocus(focusedElement))
            return false;
        return mediaPresenter.TryHandleKey(
            key, IsVirtualKeyDown(VirtualKey.Control), IsVirtualKeyDown(VirtualKey.Shift), repeat);
    }

    // A click, or a menu that closes, leaves the focus on a button. Space would press that again instead
    // of closing the preview, which nobody expects who did not go there with Tab.
    private bool TryCloseFromClickedButton(VirtualKey key, bool modifierDown, bool repeat, object? focusedElement)
    {
        if (key != VirtualKey.Space || modifierDown || !ShouldHandleSpaceAsClose()
            || focusedElement is not ButtonBase { FocusState: FocusState.Pointer })
            return false;
        if (!repeat)
            CloseFromKeyboard();
        return true;
    }

    public void OnRootGridKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool controlDown = IsVirtualKeyDown(VirtualKey.Control);
        bool shiftDown = IsVirtualKeyDown(VirtualKey.Shift);
        bool modifierDown = shiftDown
            || controlDown
            || IsVirtualKeyDown(VirtualKey.Menu);
        object? focusedElement = FocusManager.GetFocusedElement();
        var context = new PreviewKeyContext(
            controlDown,
            shiftDown,
            modifierDown,
            FocusedControlUsesSpace: focusedElement is Control,
            FocusedPdfSearchBox: search.IsPdfSearchBox(focusedElement),
            TextPreviewVisible: search.TextPreviewVisible,
            TextSearchOpen: search.TextSearchOpen,
            PdfPreviewVisible: search.PdfPreviewVisible,
            PdfSearchOpen: search.PdfSearchOpen,
            ListingVisible: ListingPanel.Visibility == Visibility.Visible,
            CanSpaceClose: ShouldHandleSpaceAsClose());

        switch (PreviewKeyboardPolicy.ResolveKeyCommand(ToKeyKind(e.Key), context))
        {
            case PreviewKeyCommand.ClosePreview:
                e.Handled = true;
                CloseFromKeyboard();
                return;
            case PreviewKeyCommand.OpenTextSearch:
                search.OpenTextSearch();
                e.Handled = true;
                return;
            case PreviewKeyCommand.MoveTextSearchNext:
                search.MoveTextSearch(1);
                e.Handled = true;
                return;
            case PreviewKeyCommand.MoveTextSearchPrevious:
                search.MoveTextSearch(-1);
                e.Handled = true;
                return;
            case PreviewKeyCommand.CloseTextSearch:
                search.CloseTextSearch();
                e.Handled = true;
                return;
            case PreviewKeyCommand.OpenPdfSearch:
                search.OpenPdfSearch();
                e.Handled = true;
                return;
            case PreviewKeyCommand.MovePdfSearchNext:
                search.MovePdfSearch(1);
                e.Handled = true;
                return;
            case PreviewKeyCommand.MovePdfSearchPrevious:
                search.MovePdfSearch(-1);
                e.Handled = true;
                return;
            case PreviewKeyCommand.ClosePdfSearch:
                search.ClosePdfSearch();
                e.Handled = true;
                return;
            case PreviewKeyCommand.YieldToPdfSearchBox:
                return;
            case PreviewKeyCommand.HandleEscape:
                // Controls and search bars get first refusal. Native handles Esc only in Explorer,
                // so one physical key cannot both dismiss a XAML control and close the preview.
                if (TryHandleWindowEscape())
                {
                    e.Handled = true;
                    return;
                }
                break;
            case PreviewKeyCommand.FocusListingFilter:
                listingPresenter.FocusFilter();
                e.Handled = true;
                return;
        }

        if (TryHandleNavigation(e.Key, modifierDown))
        {
            e.Handled = true;
            return;
        }

        if (imageInput.TryHandleKey(e.Key, controlDown, shiftDown, e.KeyStatus.WasKeyDown)
            || (isPreviewActiveForClose() && !dialogs.IsOpen && zoomPages(e.Key, controlDown, shiftDown)))
            e.Handled = true;
    }

    // A scroll viewer takes these keys for itself before they reach the window.
    public void OnPagesScrollViewerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool modifierDown = IsVirtualKeyDown(VirtualKey.Shift)
            || IsVirtualKeyDown(VirtualKey.Control)
            || IsVirtualKeyDown(VirtualKey.Menu);
        PreviewNavigationAction action = PreviewNavigationPolicy.Resolve(
            pagesVisible: activePages() is not null,
            imageVisible: false,
            modifierDown,
            ToNavigationKey(e.Key));
        if (TryExecuteNavigation(action))
            e.Handled = true;
    }

    /// <summary>Keys that arrive while only the window itself, and no control, has the focus.</summary>
    public bool TryHandleWindowKey(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
        => TryNavigationShortcut(key, controlDown, shiftDown)
            || (isPreviewActiveForClose() && !dialogs.IsOpen && mediaPresenter.TryHandleKey(key, controlDown, shiftDown, repeat))
            || TryHandleNavigation(key, controlDown || shiftDown)
            || (isPreviewActiveForClose() && !dialogs.IsOpen
                && (imageInput.TryHandleKey(key, controlDown, shiftDown, repeat) || zoomPages(key, controlDown, shiftDown)));

    private bool TryNavigationShortcut(VirtualKey key, bool controlDown, bool otherModifier)
    {
        if (!controlDown || otherModifier || !isPreviewActiveForClose() || dialogs.IsOpen)
            return false;
        if (key == VirtualKey.G)
            return activePages() is not null && pager.TryOpenJump();
        if (key is not (VirtualKey.PageUp or VirtualKey.PageDown) || !shellNavigation.BrowsingSelection)
            return false;
        _ = shellNavigation.NavigateAsync(key == VirtualKey.PageUp ? -1 : 1, imagesOnly: false);
        return true;
    }

    public bool TryHandleNavigation(VirtualKey key, bool modifierDown)
    {
        PreviewNavigationKey navigationKey = ToNavigationKey(key);
        if (navigationKey == PreviewNavigationKey.Other || !isPreviewActiveForClose() || dialogs.IsOpen)
            return false;
        if (search.TextSearchOpen || search.PdfSearchOpen)
            return false;

        return TryExecuteNavigation(PreviewNavigationPolicy.Resolve(
            activePages() is not null,
            isImagePreviewActive(),
            modifierDown,
            navigationKey,
            fileNavigationAvailable: shellNavigation.CanNavigate));
    }

    private bool TryExecuteNavigation(PreviewNavigationAction action)
    {
        switch (action)
        {
            case PreviewNavigationAction.PreviousPage:
                return activePages()?.GoToPreviousPage() == true;
            case PreviewNavigationAction.NextPage:
                return activePages()?.GoToNextPage() == true;
            case PreviewNavigationAction.PreviousImage:
                _ = shellNavigation.NavigateAsync(-1, imagesOnly: true);
                return true;
            case PreviewNavigationAction.NextImage:
                _ = shellNavigation.NavigateAsync(1, imagesOnly: true);
                return true;
            case PreviewNavigationAction.PreviousFile:
                _ = shellNavigation.NavigateAsync(-1, imagesOnly: false);
                return true;
            case PreviewNavigationAction.NextFile:
                _ = shellNavigation.NavigateAsync(1, imagesOnly: false);
                return true;
            default:
                return false;
        }
    }

    public bool TryHandleWindowEscape()
    {
        if (pager.TryDismissJump())
            return true;
        if (isPreviewActiveForClose() && !dialogs.IsOpen && mediaPresenter.TryLeaveFullscreen())
            return true;
        switch (PreviewKeyboardPolicy.ResolveEscape(
            isPreviewActiveForClose(),
            dialogs.IsOpen,
            search.TextPreviewVisible,
            search.TextSearchOpen,
            search.PdfPreviewVisible,
            search.PdfSearchOpen,
            FocusManager.GetFocusedElement() is TextBox or PasswordBox or AutoSuggestBox))
        {
            case PreviewEscapeAction.CloseTextSearch:
                search.CloseTextSearch();
                return true;
            case PreviewEscapeAction.ClosePdfSearch:
                search.ClosePdfSearch();
                return true;
            case PreviewEscapeAction.ClosePreview:
                CloseFromKeyboard();
                return true;
            default:
                return false;
        }
    }

    public void CloseFromKeyboard()
    {
        if (!isPreviewActiveForClose() || _keyboardCloseQueued)
            return;

        _keyboardCloseQueued = true;
        DiagLog.Write("App", "keyboard close queued");
        queueCloseIntent();
    }

    public bool ShouldHandleSpaceAsClose()
        => !mediaPresenter.IsActive && !mediaPresenter.IsHolding
            && PreviewKeyboardPolicy.ShouldHandleSpaceAsClose(isPreviewActiveForClose(), dialogs.IsOpen);

    public static bool IsVirtualKeyDown(VirtualKey key)
        => (InputKeyboardSource.GetKeyStateForCurrentThread(key)
            & CoreVirtualKeyStates.Down) != 0;

    private static PreviewKeyKind ToKeyKind(VirtualKey key)
        => key switch
        {
            VirtualKey.Space => PreviewKeyKind.Space,
            VirtualKey.F => PreviewKeyKind.F,
            VirtualKey.F3 => PreviewKeyKind.F3,
            VirtualKey.Escape => PreviewKeyKind.Escape,
            _ => PreviewKeyKind.Other,
        };

    private static PreviewNavigationKey ToNavigationKey(VirtualKey key)
        => key switch
        {
            VirtualKey.Left => PreviewNavigationKey.Left,
            VirtualKey.Right => PreviewNavigationKey.Right,
            VirtualKey.Up => PreviewNavigationKey.Up,
            VirtualKey.Down => PreviewNavigationKey.Down,
            VirtualKey.PageUp => PreviewNavigationKey.PageUp,
            VirtualKey.PageDown => PreviewNavigationKey.PageDown,
            _ => PreviewNavigationKey.Other,
        };
}
