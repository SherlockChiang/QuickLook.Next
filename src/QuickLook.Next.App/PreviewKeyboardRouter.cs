using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
    ImageCompareController compare,
    SlideshowBar slideshow,
    SelectionBar selection,
    SelectionIndex grid,
    Func<bool> isPreviewActiveForClose,
    Func<bool> isImagePreviewActive,
    Func<IPagedPreview?> activePages,
    Func<VirtualKey, bool, bool, bool, bool> handlePdfKey,
    Func<bool> clearPdfSelection,
    ListingPreviewPresenter listingPresenter,
    MediaPreviewPresenter mediaPresenter,
    Func<FileKeyCommand, bool> runFileCommand,
    Action queueCloseIntent,
    FrameworkElement ListingPanel,
    FrameworkElement ErrorPanel)
{
    private bool _keyboardCloseQueued;
    private object? _tabbedTo;

    public void ResetCloseQueue()
        => _keyboardCloseQueued = false;

    public void OnRootGridPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool modifierDown = IsVirtualKeyDown(VirtualKey.Shift)
            || IsVirtualKeyDown(VirtualKey.Control)
            || IsVirtualKeyDown(VirtualKey.Menu);
        // A desktop window only reports its focus for a given XamlRoot.
        object? focusedElement = FocusManager.GetFocusedElement(((UIElement)sender).XamlRoot);
        if (e.Key == VirtualKey.Enter && IsVirtualKeyDown(VirtualKey.Control)
            && !IsVirtualKeyDown(VirtualKey.Menu) && !IsVirtualKeyDown(VirtualKey.Shift) && !dialogs.IsOpen
            && !IsEditor(focusedElement) && !e.KeyStatus.WasKeyDown && selection.TryToggleGrid())
        {
            e.Handled = true;
            return;
        }
        if (grid.IsOpen)
        {
            e.Handled = TryGridKey(e.Key, modifierDown, e.KeyStatus.WasKeyDown, focusedElement);
            return;
        }
        if (TryListingHistory(e.Key, e.KeyStatus.WasKeyDown, focusedElement)
            || (!modifierDown && !dialogs.IsOpen && slideshow.TryKey(e.Key, e.KeyStatus.WasKeyDown))
            || TryNavigationShortcut(e.Key, IsVirtualKeyDown(VirtualKey.Control),
                IsVirtualKeyDown(VirtualKey.Shift) || IsVirtualKeyDown(VirtualKey.Menu))
            || TryHandleMediaKey(e.Key, e.KeyStatus.WasKeyDown, focusedElement)
            || TryUseKeyOfStrayFocus(e.Key, modifierDown, e.KeyStatus.WasKeyDown, focusedElement))
        {
            e.Handled = true;
            return;
        }
        bool focusedEditor = IsEditor(focusedElement);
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

    /// <summary>Remembers the control someone went to with Tab. A menu that closes gives the focus back to it.</summary>
    public void OnRootGridGettingFocus(UIElement sender, GettingFocusEventArgs e)
    {
        // A file that finishes loading under the grid takes the focus as if it could be seen.
        if (grid.IsOpen && e.FocusState == FocusState.Programmatic && !IsWithin(e.NewFocusedElement, grid))
        {
            e.TryCancel();
            return;
        }
        if (e.Direction != FocusNavigationDirection.None)
            _tabbedTo = e.NewFocusedElement;
        else if (e.FocusState == FocusState.Pointer)
            _tabbedTo = null;
    }

    // A click, a menu that closes or a window that opens leaves the focus on a button. Space and Enter would
    // press that instead of closing the preview or opening the file, which nobody expects who did not go
    // there with Tab. A row of a listing opens with Enter, so Space closes the preview there too.
    private bool TryUseKeyOfStrayFocus(VirtualKey key, bool modifierDown, bool repeat, object? focusedElement)
    {
        bool row = key == VirtualKey.Space && listingPresenter.IsRow(focusedElement);
        if (modifierDown || !row && (focusedElement is not ButtonBase || ReferenceEquals(focusedElement, _tabbedTo)))
            return false;
        // An error offers its first button to Enter, and a search goes on with it.
        if (key == VirtualKey.Enter)
            return ErrorPanel.Visibility != Visibility.Visible && !search.TextSearchOpen && !search.PdfSearchOpen
                && TryHandleFileKey(key, controlDown: false, shiftDown: false, repeat);
        if (key != VirtualKey.Space || !ShouldHandleSpaceAsClose())
            return false;
        if (!repeat)
            CloseFromKeyboard();
        return true;
    }

    public void OnRootGridKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (grid.IsOpen)
        {
            // Whatever the grid leaves unused must not reach the file underneath.
            e.Handled = true;
            return;
        }
        // The rows at either end leave an arrow unused. It must not open the next file of Explorer instead.
        if (listingPresenter.KeepsArrow(e.Key, FocusManager.GetFocusedElement(((UIElement)sender).XamlRoot)))
        {
            e.Handled = true;
            return;
        }
        bool controlDown = IsVirtualKeyDown(VirtualKey.Control);
        bool shiftDown = IsVirtualKeyDown(VirtualKey.Shift);
        if (!IsEditor(FocusManager.GetFocusedElement(((UIElement)sender).XamlRoot))
            && TryKeyOfRows(e.Key, controlDown, shiftDown, e.KeyStatus.WasKeyDown))
        {
            e.Handled = true;
            return;
        }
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
            || (isPreviewActiveForClose() && !dialogs.IsOpen && !IsVirtualKeyDown(VirtualKey.Menu) && !IsEditor(focusedElement)
                && handlePdfKey(e.Key, controlDown, shiftDown, e.KeyStatus.WasKeyDown))
            || (!IsVirtualKeyDown(VirtualKey.Menu) && !UsesFileKey(focusedElement, e.Key)
                && TryHandleFileKey(e.Key, controlDown, shiftDown, e.KeyStatus.WasKeyDown)))
            e.Handled = true;
    }

    // Text boxes edit with all of these keys. The others only answer Enter.
    private static bool UsesFileKey(object? focusedElement, VirtualKey key)
        => IsEditor(focusedElement)
            || (key == VirtualKey.Enter && focusedElement is ButtonBase or ComboBox or Microsoft.UI.Xaml.Documents.Hyperlink);

    private static bool IsWithin(DependencyObject? element, DependencyObject parent)
    {
        while (element is not null && !ReferenceEquals(element, parent))
            element = VisualTreeHelper.GetParent(element);
        return element is not null;
    }

    private static bool IsEditor(object? focusedElement) => focusedElement is TextBox or PasswordBox or AutoSuggestBox;

    private bool TryHandleFileKey(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
    {
        if (!isPreviewActiveForClose() || dialogs.IsOpen)
            return false;
        FileKeyCommand command = PreviewKeyboardPolicy.ResolveFileCommand(
            (int)key, controlDown, shiftDown, ListingPanel.Visibility == Visibility.Visible);
        return command != FileKeyCommand.None && (repeat || runFileCommand(command));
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
        => (!dialogs.IsOpen && key == VirtualKey.Enter && controlDown && !shiftDown && !repeat && selection.TryToggleGrid())
            || (grid.IsOpen && (TryGridKey(key, controlDown || shiftDown, repeat, null) || true))
            || TryListingHistory(key, repeat, null)
            || (!controlDown && !shiftDown && !dialogs.IsOpen && slideshow.TryKey(key, repeat))
            || TryNavigationShortcut(key, controlDown, shiftDown)
            || TryKeyOfRows(key, controlDown, shiftDown, repeat)
            || (isPreviewActiveForClose() && !dialogs.IsOpen && mediaPresenter.TryHandleKey(key, controlDown, shiftDown, repeat))
            || TryHandleNavigation(key, controlDown || shiftDown)
            || (isPreviewActiveForClose() && !dialogs.IsOpen
                && (imageInput.TryHandleKey(key, controlDown, shiftDown, repeat) || handlePdfKey(key, controlDown, shiftDown, repeat)))
            || TryHandleFileKey(key, controlDown, shiftDown, repeat);

    private bool TryKeyOfRows(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
        => isPreviewActiveForClose() && !dialogs.IsOpen && ListingPanel.Visibility == Visibility.Visible
            && listingPresenter.TryKeyOfChoice(key, controlDown, shiftDown, repeat);

    public bool TryListingHistory(VirtualKey key, bool repeat, object? focus)
    {
        if (!isPreviewActiveForClose() || dialogs.IsOpen
            || IsVirtualKeyDown(VirtualKey.Control) || IsVirtualKeyDown(VirtualKey.Shift))
            return false;
        bool alt = IsVirtualKeyDown(VirtualKey.Menu);
        if (alt && key == VirtualKey.Right && listingPresenter.History.CanGoForward)
        {
            if (!repeat)
                _ = listingPresenter.History.ForwardAsync();
            return true;
        }
        if (!listingPresenter.History.CanGoBack
            || (!(alt && key == VirtualKey.Left) && !(key == VirtualKey.Back && !alt && !IsEditor(focus))))
            return false;
        if (!repeat)
            _ = listingPresenter.History.ReturnAsync();
        return true;
    }

    private bool TryNavigationShortcut(VirtualKey key, bool controlDown, bool otherModifier)
    {
        if (!controlDown || otherModifier || !isPreviewActiveForClose() || dialogs.IsOpen)
            return false;
        if (key == VirtualKey.G)
            return activePages() is not null && pager.TryOpenJump();
        if (key is not (VirtualKey.PageUp or VirtualKey.PageDown) || !(shellNavigation.BrowsingSelection || listingPresenter.History.OwnsSteps))
            return false;
        if (slideshow.TryKey(key, repeat: false))
            return true;
        _ = compare.BrowseAsync(key == VirtualKey.PageUp ? -1 : 1, imagesOnly: false);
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
            fileNavigationAvailable: shellNavigation.CanBrowse));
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
                _ = compare.BrowseAsync(-1, imagesOnly: true);
                return true;
            case PreviewNavigationAction.NextImage:
                _ = compare.BrowseAsync(1, imagesOnly: true);
                return true;
            case PreviewNavigationAction.PreviousFile:
                _ = compare.BrowseAsync(-1, imagesOnly: false);
                return true;
            case PreviewNavigationAction.NextFile:
                _ = compare.BrowseAsync(1, imagesOnly: false);
                return true;
            default:
                return false;
        }
    }

    public bool TryHandleWindowEscape()
    {
        if (grid.IsOpen && TryGridKey(VirtualKey.Escape, modifierDown: false, repeat: false, null))
            return true;
        if (slideshow.Stop() || pager.TryDismissJump() || TryEndTool())
            return true;
        switch (PreviewKeyboardPolicy.ResolveEscape(
            isPreviewActiveForClose(),
            dialogs.IsOpen,
            search.TextPreviewVisible,
            search.TextSearchOpen,
            search.PdfPreviewVisible,
            search.PdfSearchOpen,
            IsEditor(FocusManager.GetFocusedElement())))
        {
            case PreviewEscapeAction.CloseTextSearch:
                search.CloseTextSearch();
                return true;
            case PreviewEscapeAction.ClosePdfSearch:
                search.ClosePdfSearch();
                return true;
            case PreviewEscapeAction.ClosePreview:
                if (!selection.TryReturnToGrid())
                    CloseFromKeyboard();
                return true;
            default:
                return false;
        }
    }

    // What Escape ends in the shown file before it leaves it.
    private bool TryEndTool()
        => isPreviewActiveForClose() && !dialogs.IsOpen && (mediaPresenter.TryLeaveFullscreen()
            || imageInput.Selection?.TryEnd() == true
            || imageInput.Text?.TryEnd() == true || compare.TryEnd()
            || (ListingPanel.Visibility == Visibility.Visible && listingPresenter.TryEscape())
            || (!search.PdfSearchOpen && clearPdfSelection()));

    // The arrows, Enter and the other keys of a list belong to the grid itself.
    private bool TryGridKey(VirtualKey key, bool modifierDown, bool repeat, object? focusedElement)
    {
        if (modifierDown || dialogs.IsOpen || IsVirtualKeyDown(VirtualKey.Menu))
            return false;
        switch (key)
        {
            case VirtualKey.Escape:
                if (!repeat && grid.Escape() == IndexEscape.ClosePreview)
                    CloseFromKeyboard();
                return true;
            case VirtualKey.Space when focusedElement is not ButtonBase || !ReferenceEquals(focusedElement, _tabbedTo):
                if (!repeat)
                    CloseFromKeyboard();
                return true;
            case VirtualKey.C:
                if (!repeat)
                    grid.TogglePicking();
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
        _tabbedTo = null;
        DiagLog.Write("App", "keyboard close queued");
        queueCloseIntent();
    }

    public bool ShouldHandleSpaceAsClose()
        => !slideshow.Active && !mediaPresenter.IsActive && !mediaPresenter.IsHolding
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
