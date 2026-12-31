# Keyboard Focus Ownership And Key Consumers

The preview uses two focus modes: the initial Explorer-open session transfers keyboard focus to
QuickLook, while later Explorer-originated switches stay non-activating so shell selection
follow-up keeps working. This note records which component consumes each key for each focus owner,
so new keys can be added against the same contract instead of reverse-engineering the two paths.

## Ownership model

1. The initial `ExplorerOpen` session created by Space activates the preview and may move focus to
   its content. The loading shell uses the normal activation path so focus does not depend on the
   preview type or on the final renderer.
2. `ExplorerSwitch` sessions reveal with `SW_SHOWNOACTIVATE` / `SWP_NOACTIVATE`, preserving shell
   focus for selection follow-up. `WS_EX_NOACTIVATE` is removed when the window is shown so a later
   click can still focus it.
3. Clicking the preview window transfers keyboard focus to the preview. Explorer-driven switching
   stops afterwards because the native hook only acts while Explorer is the foreground window.
   Explorer here also stands for the desktop and for the list of files in an Open, Save or folder
   dialog of any program (see [File dialogs](#file-dialogs)).
4. `PreviewSession.ShouldActivateWindow` / `ShouldFocusContent` allow initial `ExplorerOpen` and
   `WindowNavigation` focus; `ExplorerSwitch` never calls `Activate()` or moves element focus.
5. The standard window-level mode raises with `HWND_NOTOPMOST` and then `HWND_TOP`. The first keeps
   the preview in the ordinary application band without a transient system-topmost state; the second
   brings it to the front of that band, because `HWND_NOTOPMOST` alone does not move a window that is
   already there. The explicit always-on-top mode uses `HWND_TOPMOST` until the preview is hidden or
   the preference returns to standard. Only an opening preview raises the window. A late animation
   or error does not.
6. Optional focus-loss close is evaluated on a low-priority dispatcher callback so transient
   activation changes can settle. It is suppressed while QuickLook Next settings or modal UI owns
   the interaction and never changes the initial `ExplorerOpen` focus-transfer contract.

## Navigation lifecycle

`PreviewNavigationWorkflow` dispatches native intents on the window thread. During a switch,
it compares the Explorer selection with the pending destination before consulting the last
committed path. Selecting A while B is still opening returns to A. In-window navigation and
close both cancel a queued Explorer switch. The original Explorer selection remains the
anchor for in-window navigation until Explorer selects a different item.

`PreviewCoordinator` owns the active request and archive handoff. Closing cancels frame
callbacks, resets the presenters, detaches the request and hides the window before waiting
for host cleanup. Multiple close requests for the same generation share that work, including
a close raised synchronously by a control during reset. Each renderer clears its own
presenters. If a control fails, cleanup still attempts the remaining steps and waits for
the detached request before releasing its archive entry. A new navigation during reset
keeps its own request and window visibility.

Tray Exit and window destruction stop navigation permanently. Queued opens are ignored
and rejected archive handoffs are disposed. Shutdown waits for the active close before
stopping the host services and skips focus restoration on a destroyed window.
`PreviewNavigationLifecycleTests` exercises these transitions with controlled host replies.

`PreviewPresentationController` checks the committed generation, path and host request
before rendering and again before revealing the window. If rendering starts a new
navigation, the previous preview cannot activate the window or start an animation upgrade.
Declined or deferred cloud downloads can commit metadata only for the pending selection.
That reveal never requests activation. `CloudThumbnailWorkflow` rechecks the raster request
after retrieving the thumbnail and after computing its waveform.

`PreviewContentView` applies the selected renderer's window bounds for both measurement
and resize. `PreviewWindowLayout` can raise a visible window during resize without
activating it. It never hides the window between two previews, because hiding a focused window
would hand keyboard focus back to Explorer. `PreviewDocumentRenderer` checks `ShouldFocusContent` before passing
focus to the text presenter. `PreviewImageRenderer` checks the generation, cancellation
token and request ID before updating the image layout on the dispatcher. The header and
details rail share one metadata snapshot per render through `PreviewChromePresenter`.

`PreviewErrorPresenter` queues focus for Retry or Open File after showing the error.
When the callback runs, `PreviewErrorController` checks both the bound error and the
session's focus policy. A replacement error or an Explorer switch invalidates the move.

## Consumer matrix

| Input | Explorer owns keyboard focus | Preview window owns keyboard focus |
| --- | --- | --- |
| Space | Hook toggles the preview: close when visible, open otherwise (`WM_QL_PREVIEW` / `WM_QL_CLOSE`) | `PreviewKeyboardRouter.CloseFromKeyboard` unless the focused element uses Space. Only a button that Tab or an arrow key led to does. The router remembers it (`OnRootGridGettingFocus`), so a click, a closed menu or an activated window that leaves the focus on a button does not turn Space into a press. For a new audio or video file, Space closes until an explicit player action such as a click, seek or P. Then it controls playback. Hover and autoplay never switch modes. Tab-focused buttons keep Space. Esc closes. While a held video waits up to 700 ms for the next file, Space still closes, or does nothing once the player was used |
| Alt+Left, Backspace | Explorer shortcut | Return from a child preview or ascend a directory in a listing. Backspace stays with focused text editors. A changed Explorer selection, drop or close clears the history. Entering a listing and returning to one focuses its rows: the arrows move through them, Enter opens one, Space closes the preview |
| Alt+Right | Explorer shortcut | Go forward again after a return in a listing. Opening another file or folder clears what is ahead |
| Left / Right, Up / Down in an image opened from a listing | Explorer shortcut | Step through the images of that directory as it was filtered and sorted (`ListingHistory`), like the arrows and the filmstrip on screen. The way back stays. Image comparison keeps its own navigation. |
| Full-screen slideshow | — | While playing or paused, Space toggles playback. Left/Up/Page Up and Right/Down/Page Down step through the selected local images, including Ctrl+Page Up/Down. Esc or F11 exits to the current image. Tab reveals the controls and Enter activates a focused button. |
| Ctrl+Page Up/Down | Explorer shortcut | Previous/next file in a multi-selection, independent of the page or playback position. Browsing a group leaves the Explorer selection intact. In a file opened from a listing, the previous/next file of any type in that directory as it was filtered and sorted. Folders, encrypted entries and archive entries over 64 MiB are left out. An archive entry that cannot be extracted is passed over, up to 8 in a row; then the listing comes up with the notice. The image arrows do the same |
| Ctrl+Enter | — (the hook ignores chords) | Selection of several files: show all of them as pictures over the preview (`SelectionIndex`), or go back to the file under the grid. A text field keeps the key |
| File grid of a selection | — | The arrows, Home, End, Page Up/Down and Enter belong to the list. C, or Ctrl with a click, chooses two images to compare; Ctrl with the wheel changes the size of the tiles. Space closes the preview, except on a button reached with Tab. No other key reaches the file underneath, and it cannot take the focus while the grid is open. Esc goes one step back (`SelectionIndexSteps`): it drops the chosen images, then shows the file under the grid. In a file that was opened from the grid, Esc first ends what belongs to that file, then leads back to the grid; from there Esc closes the preview |
| Arrow keys | Delayed selection switch: generation-checked 80 ms timer re-reads the active Explorer tab or desktop selection (`WM_QL_SWITCH_DELAYED`) | In PDF, Word and PowerPoint previews Left/Up and Right/Down move by whole pages (`IPagedPreview`), when there is more than one; bare Left/Right during image preview tunnel at `RootGrid.PreviewKeyDown` (unless modal, search, or text input is active) so filmstrip/rail controls cannot swallow image switching; other arrow keys navigate neighboring images or files when unhandled by the focused control. While media plays, bare Left/Right seek 5 seconds and Shift+Left/Right 30 seconds, so only Up/Down switch files; Shift+arrows pan a zoomed image or PDF |
| [ / ] | — | Media: slower / faster |
| , / . | — | Video: previous / next frame, which also pauses |
| M, P | — | Media: mute, play or pause (as Space) |
| R / Shift+R | — | Image: rotate clockwise / counterclockwise, for this view only |
| B | — | Image with transparent parts: the next background behind them, in the order window color, checkerboard, white, black (`ImageBackgroundController`). It holds for compared images and slideshows too and is remembered. Opaque images ignore the key |
| C | — | Still image: show a second image beside it, or end the comparison (`ImageCompareController`). While two images are shown, Left/Right, Up/Down, Ctrl+Page Up/Down and the filmstrip choose the image on the right and leave the preview and the Explorer selection alone. Zoom, pan and rotation apply to both; Ctrl with the wheel or a drag moves only the image under the mouse |
| S | — | Image: start or end selecting a part to copy or save (`ImageSelectionController`). A left drag with Shift held on the image starts it as well. While it is on, a drag draws, moves or resizes the rectangle; the wheel, Shift+arrows and R keep working on the view. Enter and Ctrl+C copy the rectangle, and Enter does nothing before there is one. Esc ends the selection before it ends a comparison or closes the preview; Space still closes. The next image ends it |
| T | — | Still image: recognize its text and show it for selection, or end that (`ImageTextController`). While it shows, a click selects a word, a double-click a line, a drag or Shift+click a range, and Ctrl+A everything. Ctrl+C and Enter copy the selection, or all of the text. With a part of the image selected (S), T copies the text of that part at once. Esc ends it like the selection; the next image does too. In an animation T only says that it cannot be read |
| Ctrl+C | — | Selected text in the details rail copies itself; otherwise image: copy the picture as shown, or the selected part or recognized text. PDF: copy the selected text (`PdfTextSelection`) |
| Ctrl+S | — | Image: save the picture as shown, or the selected part, as a new file (`ImageSaveCommand`). The question for the place keeps the preview open; canceling it leaves the selection. In a listing the key takes files out of an archive |
| Ctrl+A | — | PDF: select the text of the whole document, whether or not something was selected. Recognized text of an image: all of it. Text boxes keep the key |
| P | — | PDF with more than one page: show or hide the pages as small pictures (`PdfThumbnailController`). In that list Up, Down and Page Up/Down choose a page and go there; Left and Right turn pages as elsewhere. Clicks in the list leave the focus alone. In media the key belongs to the player |
| O | — | PDF: show or hide the table of contents (`PdfOutlineController`). In its list the arrows, Enter and Space belong to the list; Left and Right fold and unfold a title instead of turning pages. Clicks in the list leave the focus alone |
| Mouse drag | — | Image that is shown whole: take the original file into another app or folder (`ImageFileDrag`). An enlarged image is panned. Shift still selects a part, and compared images and a slideshow are never taken along. A file from an archive is taken along as a copy under its own name |
| Mouse drag, right click, Shift+F10, Ctrl+C, Ctrl+S | — | Row or tile of a listing (`ListingRowTransfer`): drag the file into another app or folder, open its menu, copy the file, or save a file from an archive somewhere (`ArchiveExtractCommand`). Folders inside archives, encrypted entries and entries over 64 MiB stay inside. If the button was let go before a file had left its archive, the drag ends with a notice and the next one starts at once |
| Mouse drag, double and triple click | — | PDF: on text they select characters, a word or a line, and Shift+click extends the selection. Beside the text, or with the middle button, a drag moves the pages. Selecting takes the focus from a search box, so that Ctrl+C copies the selection |
| Ctrl+G | — | Open the page number editor for a multi-page PDF, Word document or PowerPoint presentation. Enter confirms a valid page and Escape dismisses the editor. The preview must own focus. |
| Enter | Shell opens the file | Copy the selected part or the recognized text of an image. Otherwise open the shown file in its program (`FileCommandBar.TryRun`), then close the preview. A chosen row of a listing, a filmstrip item, a text field, an error's button and a button reached with Tab keep Enter. A file from an archive stays in the preview, because closing deletes its temporary copy |
| Ctrl+Shift+C | Shell copies the path | Copy the path of the shown file |
| Delete | Shell deletes the selection | Ask, then move the shown file to the Recycle Bin. Does nothing in a listing, where the key could be meant for the chosen row, nor for a file from an archive |
| Page Up / Page Down | — | PDF, Word, PowerPoint: previous/next page |
| Mouse click on an Explorer item | Delayed selection switch (`mouse_proc`) | Ownership transfer to the preview window |
| Right click, Shift+F10, Menu key | Shell menu | The same menu as the `…` button in the title bar for every preview except listings and the filmstrip; a detail row has its own. An open menu consumes Esc, arrows and Space, and closing it returns focus to the preview or value rather than to the first button |
| Esc | Close a visible preview (`WM_QL_CLOSE`) unless an Explorer text input has focus | WinUI controls/search bars dismiss themselves first, then a video's full screen, an image comparison and, unless its search is open, the selected text of a PDF; the root event or HWND-only focus fallback calls `PreviewKeyboardRouter.TryHandleWindowEscape`. A file opened from the grid of a selection leads back to it before the preview closes |
| Ctrl+Shift+P | — | Toggle the title-bar pin for this window. While pinned, the preview stays on top, survives focus loss and ignores automatic Explorer selection switches. Explicit opens, in-window navigation and dismissal still work. Unpinning or dismissing restores the configured behavior. |
| Ctrl+F | — (the hook ignores chords) | Text or PDF search (`OpenTextSearch` or `OpenPdfSearch`) or listing filter (`FocusFilter`) |
| F3 / Shift+F3 | — | Search next/previous. In PDFs, Enter and Shift+Enter in the search box do the same. The active match has an orange outline and scrolls into view. Other matches on visible pages are yellow (up to 1,500 line boxes). Pages without reliable text positions retain page navigation and the excerpt. |
| + / - (OEM or numpad) | Zoom in/out (`WM_QL_ZOOM_IN` / `WM_QL_ZOOM_OUT`), image or PDF | — |
| Ctrl + / Ctrl - / Ctrl 0 | — (the hook ignores chords) | PDF: zoom in, zoom out, fit the window (`PdfPreviewPresenter.TryHandleKey`). Ctrl 0 also resets an image |
| Mouse wheel | — | Image: zoom. PDF: scroll; with Ctrl zoom around the pointer, with Shift move sideways (`PdfViewInput`) |
| F5 | Reload preview (bare key; works for either owner) | Same |
| F11 | Fullscreen toggle (bare key; works for either owner) | Same |

## Guardrails

- Hook-driven keys require no modifiers, suppress Shell text inputs
  (`foreground_keeps_keys` class check for Edit/RichEdit on the foreground window's
  focus), and — except F5/F11 — additionally require Explorer, the desktop Shell view or a file
  dialog to be the foreground window. In a file dialog the focus has to be in the list of files. The hook never emits Esc close outside those views: Win32 class names do not identify
  text input focus inside XAML. Preview-window Esc is owned by the App: XAML routes control
  dismissal, while `PreviewKeyboardHook` handles HWND-only focus after image transitions. A
  handled HWND Esc is consumed (including repeats) so it cannot dismiss both search and preview.
- Switch messages carry `PREVIEW_VISIBILITY_GENERATION`. The pump re-validates with
  `accepts_switch_event` before arming the 80 ms timer, and `switch_timer_proc` re-checks
  `SWITCH_GENERATION` and `PREVIEW_VISIBLE` at fire time. Hiding posts `WM_QL_CANCEL_SWITCH`;
  the generation re-check is the second layer that also covers a lost cancel message (for
  example a hide before the hook thread reports ready). `OPEN`/`CLOSE` intents invalidate any
  armed timer.
- Duplicate close intents (hook and window key handling can both fire for one physical key)
  are deduplicated by `_keyboardCloseQueued` and the duplicate open/close reveal guard in
  `MainWindow`.
- Page keys are also observed from the nested PDF or Office `ScrollViewer` after its class handling. The
  window subclass routes navigation, media and image keys when the top-level HWND owns focus. Repeats
  resolve from `PreviewSession.ActivePath`; one lookup per preview generation is in flight.
- The wheel reaches a PDF through XAML or, while the top-level HWND owns focus, through the window
  subclass. `PdfViewInput` handles both, so that zoom steps and the point under the pointer agree.
- Media keys tunnel at `RootGrid.PreviewKeyDown`, because the sliders and buttons of
  `MediaTransportBar` would otherwise take the arrows. A click on the picture toggles playback; the bar is
  excluded by walking up from the click's source. A double click undoes that toggle and switches full
  screen, as F11 does.
- `MediaControlsFader` takes the bar off a playing video after 2.5 seconds without input. It stays
  while a button has keyboard focus, a pointer is held down or a menu is open, and comes back when one
  of its buttons gets the focus, so Tab never moves through hidden buttons.
- Space belongs to a button of the bar only if Tab led there. XAML keeps that focus state when the same
  button is clicked afterwards, so the fader remembers the click (`HasKeyboardFocus`) and Space goes back
  to playing and pausing.
- `FileCommandBar` binds each command to the path it was opened for, and `PreviewFileActionWorkflow` to the
  generation, so a program that starts late never closes the next preview. A second Enter for the same file
  is ignored until the program has been started. The window does not close for lost focus while Windows asks
  which program to use.
- `PreviewKeyboardHook` tells a new Space from a held one by the message alone. The release of the key that
  closes the window goes to Explorer, so a remembered press would swallow the next one.
- Esc first leaves a video's full screen (`MediaPreviewPresenter.TryLeaveFullscreen`), and closes the
  preview only from the window. Other previews close at once, as before.
- Preview-owned sibling navigation follows the source Shell view's display order (its sort,
  grouping and folders) when the preview came from Explorer or the desktop, so preview arrows
  and Explorer arrows agree. `ql_shell_neighbor` walks `IFolderView::Item` indices on the Shell
  STA, which match `SVGIO_FLAG_VIEWORDER` (checked by an ignored live test), and selects the
  result in that view. Image previews skip non-image items. The lookup is bounded to 20,000
  view items and 600 ms; when the view cannot answer, navigation falls back to the loaded
  filmstrip or the bounded name-sorted folder listing, so the first arrow can work before the
  filmstrip appears.
- `ImagePrefetchController` asks the same export for both neighbors with a zero preview HWND. That
  form only looks: it never selects or focuses an item, answers only while the previewed file is
  the view's focused item, checks at most 32 items, and gives up after 200 ms.
- Other preview-owned selection changes, such as filmstrip clicks, also select and focus the
  file within the original Shell view. Shell selection changes apply only while the preview
  owns foreground focus and the same Shell view is still active. Closing a foreground preview
  returns focus to its source window if it is still visible.
- After in-window navigation, `ShouldAcceptExplorerSwitch` ignores a switch to
  `ExplorerAnchorPath`: a click in Explorer may only report the selection it already had. When
  the navigation also moved Explorer's selection, `MoveExplorerAnchor` moves the anchor with it,
  so choosing the first file again in Explorer is a real switch.
- A multi-selection arrives in the order of the view, with `<first=N>` for the file that has the
  focus. When Explorer reports a selection that contains the shown file as its focused one,
  `PreviewNavigationWorkflow` only replaces the group and keeps the preview open. The same files in
  another order count as the same group.

## File dialogs

`win32/file_dialog.rs` reads the selection of the common item dialog (Open, Save, choose a folder)
of other programs. Such a dialog is not among the Shell windows, and its `IFolderView` cannot be
reached from another process. Nothing is injected into the program, and its memory is not touched.

- **Which window.** Class `#32770` with a `DUIViewWndClassName` child. The hook only looks at window
  classes. Keys act while the focus is in the `DirectUIHWND` below `SHELLDLL_DefView`, so Space
  stays a space in the name and search boxes and a press on the buttons. A click counts only there.
- **Which folder.** The text of the address bar: a path, or the name of the desktop, Downloads,
  Documents, Pictures, Music, Videos, the profile or OneDrive. Search results, Home, This PC and
  libraries have no certain folder, and dialogs from before Windows Vista have no address bar.
  These have no selection, and nothing opens.
- **Which files.** UI Automation gives the names of the selected items. A name becomes a file only if
  a file in that folder is shown under exactly that name. When extensions are hidden, `photo` can be
  `photo.jpg` and `photo.png`: the type column decides. Without one nothing tells them apart, not even
  the name box of the dialog. The preview then gets both files, and the line says so: `<one-of>` if one
  item is selected, `<same-name>` if there are others. Neither can be shared as a group, and the bar
  above the preview names the reason. If all items of the name are selected, all its files are too.
- **Neighbors.** `ql_shell_neighbor` and `ql_select_shell_item` work as in Explorer, including sort,
  grouping and the file type filter of the dialog. Items after the view are known; those before it
  only once it is scrolled there, so a lookahead for the previous image may find nothing. The files
  that one item may be come one after another, and then the next item; its answer has the form of a
  selection line. Moving through the preview selects an item in the dialog only if its file is certain
  or the step came from the dialog's own order.
- **Limits.** 512 selected items and as many files within 600 ms, which also ends the search for files
  with the same name, 400 ms for one answer of the other program, 20,000
  items and the 600 ms of the neighbor search. A dialog that shows another folder has another view
  HWND, which the App's request names, so an old preview does not change its selection.
- A program that runs as administrator does not send its keys to the hook, so nothing happens there.

## Code pointers

- Hook thread, key classification, and switch timer: `native/quicklook_next_native/src/lib.rs`
  (`keyboard_proc`, `mouse_proc`, `hook_thread`, `switch_timer_proc`, `accepts_switch_event`).
- Preview-window key handling: `src/QuickLook.Next.App/PreviewKeyboardRouter.cs` (`OnRootGridPreviewKeyDown`, `OnRootGridKeyDown`) and `src/QuickLook.Next.App/PreviewKeyboardPolicy.cs`.
- Focus policy: `src/QuickLook.Next.App/PreviewSession.cs`.
- Window activation styles: `src/QuickLook.Next.App/PreviewWindowController.cs`.
