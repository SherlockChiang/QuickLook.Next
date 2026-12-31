# QuickLook.Next Review Readiness

This note is a reviewer-facing status page. It records what has already been
hardened, how to verify it locally, and which limitations are intentionally
left visible instead of hidden behind vague TODOs.

## Current Verification And Priority

The active work is tracked in [`implementation-todo.md`](implementation-todo.md).
The 2026-10-25 review follow-up comprises six focused implementation/tooling
commits, `015a0d2` through `5f9edee`, followed by a manual regression checklist
in `0f17192`. Release built with zero warnings/errors using pinned SDK
`10.0.302`. Core 412, ParserHost 49, and ShellBroker 13 tests passed. RasterHost
initially passed 52/53 because its repeat-preview HANDLE budget was exceeded;
focused 1/1 and full 53/53 reruns passed without code changes. The unexplained
failure remains open in `E26-04`. Rust passed 364 with one ignored corpus test;
format/Clippy, changed-C# format, and the full architecture `-SkipDist` gate
passed, including the separate 10-image native corpus. System codecs decoded
4/5 samples under the existing optional-JXL policy.

These checks include the owner's pre-existing uncommitted text display policy
and two tests; they are a working-tree baseline, not proof of a clean checkout
at those commits. See [`verification-baseline.md`](verification-baseline.md) for
the exact scope, first failures, latency sample conditions, and limitations.
Manual clicks were executed against the same local Release sample set using the
[desktop regression checklist](desktop-regression-checklist.md). The repaired
TXT/Markdown search Esc sequence, CMYK current-item thumbnail, and image
HWND-focus Esc path passed. The report retains the first-failure evidence and
lists loading cancellation, cloud/network placeholders, rapid-pressure input,
and physical HDR as uncovered.

The earlier complete release sequence passed on 2026-10-20 at `7579b93`; local
packaging and installation were separately verified on 2026-10-21. Those
artifacts predate this batch. The current repair has not yet been packaged or
published; Store-signed acquisition and physical acceptance remain separate.
Continue measuring
input/first-paint/cancellation latency and resource recovery before broad module
extraction or added format fidelity.

## 2026-12-24 image and media batch (accepted by hand on 2026-12-25)

Built on `924cbef`: zooming decodes the visible part of large images at source
resolution, camera RAW files show their embedded JPEG, the image view rotates,
copies to the clipboard and can keep its zoom between images, and media previews
gained seeking, speed, click-to-pause and a remembered volume. Audio shows its
waveform for ten seconds around the playing moment, which RasterHost measures from
an exact HANDLE. It also fixes a
1.1.0 regression that scrambled scaled photos stored on their side (EXIF
orientations 5 to 8), covered by
`Fitted_photo_shows_the_same_picture_as_the_full_size_one`.

Every video used to open at, and report, 800×450. The window and header now use
the size in the MP4, MOV or Matroska index, including its rotation, and fall back
to the size the player reports. Archives, tables, documents and text also showed
a window size as their own; they now show their contents, rows, pages or nothing.

Release built without errors. Core 850, RasterHost 158, ParserHost 49, ShellBroker
13 and Rust 382 tests passed, as did formatting, Clippy and the full architecture
`-SkipDist` gate. `tools/compare-image-speed.ps1` found no slower step than in
`924cbef`. RAW support was checked with synthetic containers only, not with files
from real cameras. Clipboard paste and the media controls have no automated
end-to-end test; the open rows are in the
[desktop regression checklist](desktop-regression-checklist.md).

## 2026-12-27 video preview batch (not yet accepted by hand)

Built on `d808f40`. `MediaPreviewPresenter` now has two players. The next video opens in the hidden
one and takes over once its first picture is there, while the last one stands still for at most
700 ms. Switching between 17 videos of different codecs and sizes left the picture dark for 0 ms,
after 150 to 230 ms before. The second player adds about 20 ms to the start of the App and about
100 MB while videos are open; 8 seconds after closing, the App was back at 220 MB.

A video that Windows cannot decode ends in the stable code `media.playback.unsupported` with the
name of its codec, and a video whose sound cannot be decoded plays with a notice. The header shows
length, frame rate and codecs. Rust recognizes transport streams (`.ts`, `.mts`, `.m2ts`) by their
sync bytes, so TypeScript files stay text, and reads the frame rate of Matroska files, for which
Windows reports half. The App steps by single frames and shows a video in full screen.

`MediaTransportBar` replaces the controls that XAML adds to a player. One bar serves both players, so it
stays in place while videos change, and `MediaControlsFader` takes it off a playing video. A drag of the
timeline pauses the video until it ends, and the bar offers speed, repeat, volume, audio tracks and
subtitles. The players are created without the XAML controls, so nothing of those is loaded any more.
Space initially closes the preview. After an explicit player action it controls playback until the file changes. Esc closes.

After a pause the picture runs on for 0.2 to 0.4 seconds, which the player's position does not tell, so
single frames start from the player's own step. Pictures of the window, compared with every frame around
them, showed one frame per key in H.264, HEVC and VP9 files; only the first step after a pause was off, by
one to five frames in 3 of about 30 cases, instead of 4 to 12 every time.

Known issue: with Intel driver 32.0.101.8243 (Arc graphics, October 2025) the process ends about once in 40
openings of a 4K video. The driver calls `abort` below `msvproc.dll`, the video processor of Media
Foundation. The single-player App before `3910efb` ends the same way, and so does a window with nothing but
a `MediaPlayerElement` (5 of 9 processes with 24 openings each). Switching between 1080p videos did not
(0 of 7). A newer driver has not been tried, and the probes ran on a desktop that is not displayed.

The probes ran with generated videos on one computer. Pointer input, real camera recordings and
slow network drives have not been tried; the open rows are in the
[desktop regression checklist](desktop-regression-checklist.md).

## 2026-12-28 selection and video frame batch (not yet accepted by hand)

Built on `3402fd6`. Several files selected in Explorer open as a group with a counter and a grid of
thumbnails, files can be dropped on the window, the timeline shows the frame under the pointer, and the
current frame can be copied.

`get_shell_selection` reads the selection in the order of the view and marks the file with the focus, so
the counter tells its real place. A hidden folder view with 600 files is read in 4 ms. When the selection
changes around the shown file, only the counter, the grid and the filmstrip follow: a playing video goes
on, and the window grows by the height of the counter instead of shrinking the picture. The same files in
another order change nothing. A button that got the focus from a click no longer takes Space.

Frames come from `MediaComposition`, one decoder at a time, and never move the player. Because the picture
runs on after a pause, the frame to copy is found with the player's own step, as for single steps. In two
videos that show their own frame numbers, 109 of 120 copies in four runs matched the picture on screen;
before, copies after a pause were 3 to 8 frames early. Eight of the others were the last picture of the
file, where the copy is one frame early: like the player, `MediaComposition` ignores the start offset that
B-frames cause in MP4, but it ends at the nominal length. The other three came from a single run: one
frame off while playing and just after a pause, and once the picture of the window itself had not changed. Rotated, anamorphic and HDR videos came out upright and in the right
shape. Windows gives no frames of `.mts` files, so only the time appears there and copying reports a
failure. 240 frames out of 4K videos did not trigger the driver crash described above.

The probes ran with generated files on a desktop that is not displayed. Selecting in a real Explorer
window, dropping files, the pointer over the timeline and pasting have to be tried by hand.

## 2026-12-28 open button and file menu (not yet accepted by hand)

Built on `84a6412`. The title bar names the default program and opens the file in it, and one menu replaces
the More tab of the details rail and the separate image menu. Enter opens, Ctrl+Shift+C copies the path and
Delete asks before it uses the Recycle Bin. `ShellFileLauncher` runs the Shell calls on a thread of their own.

Probes on a desktop that is not displayed covered images, PDF, Word, CSV, text, video, audio, archives,
folders and broken files, window widths from 480 to 1200, keys with and without a focused control, a second
Enter while the program starts, a file deleted meanwhile and a file from an archive. Whether the opened
program comes to the front, the question which program to use, a confirmed deletion and right clicks with a
real mouse have to be tried by hand.

The archive extraction regression is covered by a retained-parent ZIP integration test running
with the App's write-restricted launcher. The host writes through the granted output handle and
never needs write access to the App's temporary directory. The preview reports extraction failures
only while the same archive is current.

## 2026-12-28 two images side by side (not yet tried by hand)

`C`, a toolbar button or the menu shows a second image beside the previewed one. Zoom, position and
rotation follow each other; `ImageViewLink` holds the relation, so images of the same shape show the
same part even when their sizes differ. The preview keeps the left side and every command still means
that file. The right side has its own `PreviewCoordinator` and its own RasterHost, because a host
serves one session at a time; that process starts with the comparison and ends with it.

Known limits: an animated image is compared by its first frame and cannot be the left one. A file
that is only in the cloud is not downloaded for a comparison. The details rail is hidden while two
images are shown. In a toolbar narrower than 500 DIPs the button is hidden, not the key or the menu item.

Checked with probes of the staged App: images of the same and of different sizes and shapes, GIF, SVG,
DNG, a broken and a missing file, two selected files, full screen, and a decoder that was killed. After
24 comparisons the App held about as many handles as after 6, and the second decoder was gone at most
0.8 seconds after each end. Core 1104, RasterHost 161, ParserHost 56 and ShellBroker 13 tests passed, with
the architecture `-SkipDist` rules, the image corpus and the format check. Dragging with a real mouse, HDR
displays and photos from real cameras have not been tried.

## 2026-12-28 copy a part of an image (not yet tried by hand)

`S`, the menu or a drag with Shift held selects a part of the shown image; Enter, Ctrl+C, a double-click
or a button copies it. `ImageRegionSelector` keeps the rectangle in pixels of the file, so it stays on its
part while the view is zoomed, moved, turned or compared. `preview.image.pixels.open` carries the part and
RasterHost decodes only that (`docs/image-color-management.md`). An animation pauses while a part is selected.

Checked with probes of the staged App: 48 MP photos upright and sideways, PNG, DNG, SVG, GIF, a 192 MP
photo, a narrow window and a comparison. For the photos, PNG and DNG the copied part was identical to the
same part of the whole copy. Core 1126, RasterHost 165, ParserHost 56 and ShellBroker 13 tests passed, with
the architecture `-SkipDist` rules, the image corpus and the format check. The probes called the selection
logic directly: drawing with a real mouse, the cursors, touch and pen, and pasting into other programs have
to be tried by hand.

## 2026-12-28 text in images (not yet tried by hand)

`T` or the menu recognizes the text of a still image and marks it for selection; with a part of the image
selected, its text is copied at once. RasterHost uses the recognizers of Windows
([details and limits](image-text-recognition.md)). No dependency was added.

Checked with probes of the staged App and generated pictures: Chinese, English and mixed text from 14 to 40
pixels, white on black, transparent, tilted by 4 degrees, sideways, a page of 12 MP, a 48 MP photo full of
labels and a screenshot of 1080 x 20,000 pixels. A small screenshot took 0.05 to 0.1 seconds (0.3 the first
time), the long one with 420 lines 4 seconds and the photo with 2,271 lines 7.5. After 24 readings the host
held as much memory and as many handles as before. Core 1151, RasterHost 174, ParserHost 56 and ShellBroker
13 tests passed, with the architecture `-SkipDist` rules, the image corpus and the format check. The probes
did not use a mouse or the clipboard: selecting by hand, touch and pasting have to be tried, and so do
photographed documents, a Windows with only one recognizer and other languages.

## 2026-12-28 text and table of contents of a PDF (not yet tried by hand)

The text of a PDF can be selected across lines, columns and pages and copied, and `O` or a button in the page
bar opens its table of contents ([how it works, limits](pdf-text-and-outline.md)). ParserHost reads both with
the Rust parser that serves the search, behind capability bit 24. No dependency was added. A left drag on text
selects now and no longer moves the pages; beside the text and with the middle button it still does. Jumps
over more than five views go straight there, because scrolling past hundreds of pages drew many of them first.

Checked with probes of the staged App and PDFs from a browser, TeX and two layout programs, in Chinese,
Japanese, Korean, German and English: columns, tables, vertical and turned text, mixed sizes, zoom, a narrow
window, a scan, 466 pages with 720 titles, 3,985 pages, and a file of 63 MB. Copying the 3,985 pages stopped
at its limit of 4 million characters after 2.1 seconds, during which the window waited at most 45 ms. The
probes found that a search beside an open document could exceed the 512 MiB of ParserHost with that file; since
ParserHost holds one parsed PDF at a time, it peaked at 374 MiB. Rust 478, Core 1199, RasterHost 178,
ParserHost 61 and ShellBroker 13 tests passed, with Clippy, the architecture `-SkipDist` rules, the image
corpus and the format check. The probes did not use a mouse or the clipboard: dragging by hand, touch and
pasting have to be tried.

## 2026-12-28 pages of a PDF as thumbnails (not yet tried by hand)

`P` or a button in the page bar opens the pages of a PDF as small pictures. They share the panel of the table
of contents, which shows one list at a time and stays open for the next PDF until the preview is closed.
RasterHost draws them one at a time, after the pages that are read, and hands them over like a copied image;
the bounds are in [handle-based preview inputs](handle-based-preview-inputs.md). No dependency was added. Files
that are still in the cloud have no thumbnails, because a page that takes too long would end the preview.

Checked with probes of the staged App on PDFs of 1, 2, 8 and 466 pages: after a jump by 300 pages the page was
drawn within 50 ms and the pictures in view within 100 ms more; looking through all 466 took 1.8 seconds with
no more than 344 MiB in RasterHost. Choosing a page, a held key, zoom, a narrow window, both themes, the next
file and a RasterHost that was ended meanwhile behaved as intended. Core 1274, RasterHost 179, ParserHost 61 and
ShellBroker 13 tests passed, with the architecture `-SkipDist` rules and the format check. The probes did not
use a mouse; clicking and scrolling by hand, pages that take seconds to draw, a second display with another
scale and files in the cloud have to be tried.

## 2026-12-28 file dialogs of other programs (not yet tried by hand)

Space previews the selected file in the Open, Save and folder dialogs of other programs, and the arrow keys
follow or move the selection there as in Explorer. The rules and bounds are in
[keyboard focus and key consumers](keyboard-focus-consumers.md#file-dialogs). The `windows` crate gained the
feature for UI Automation, a part of Windows; no dependency was added. The App did not change.

Checked on a separate desktop with the release DLL and real dialogs: 10 and 405 files, sorted both ways, grouped
by type, filtered, in the details, icon and list views, with one, three and all files selected. The first Space
named the file after about 80 ms and later ones after 45 ms; all 405 took up to 0.5 seconds. The next file took
up to 40 ms, the previous one up to 0.35 seconds when it was far outside the view. All 400 images were passed
once, in the order of the dialog. A program that was frozen cost at most 0.5 seconds and worked again
afterwards; old-style dialogs did nothing. The staged App and a real dialog stayed on the same file through six
steps, a second Space and a third, and went on in the order of names once the dialog was closed. Rust 482, Core
1274, RasterHost 179, ParserHost 61 and ShellBroker 13 tests passed, with Clippy, the architecture `-SkipDist`
rules and the format check.

That desktop has no foreground window and takes no keys, so the test named the dialog as the foreground window
and sent the message of the hook itself. Pressing Space by hand, typing in the name and search boxes, the focus
after closing, dialogs with hidden extensions, and other languages than English have to be tried.

## 2026-12-28 background of transparent images (not yet tried by hand)

`B`, a button in the image toolbar and the right-click menu put the window color, a checkerboard, white or black
behind the transparent parts of an image. The choice is remembered. The button shows only for images that have
such parts and only where the toolbar has room for it; the key and the menu work without it. How it is drawn is
described in [image color management](image-color-management.md). No dependency was added.

Checked with probes of the staged App at 100% scale on a PNG, an SVG, an animated GIF and a 4480x2400 PNG: fitted,
from 10% to 500%, panned, rotated, compared, in a slideshow, after reopening and after RasterHost was ended.
Opaque images show no button and no background. Looking for transparent pixels takes 0.35 ms for 1400x900 pixels
and 21 ms for 8000x6000. The first background came with the first frame drawn after its image. Core 1310,
RasterHost 185, ParserHost 61 and ShellBroker 13 tests passed, with the architecture `-SkipDist`
rules and the format check. The probes did not use a mouse; other display scales, HDR and pressing the key by
hand have to be tried.

## 2026-12-28 files with the same name in file dialogs (not yet tried by hand)

With extensions hidden, one selected item of a file dialog could open the preview with every file of that name,
as if all were selected, and "share all" would have offered them. Such files are now marked as uncertain from the
native line to the App: they can be looked at, but not shared together, and the arrow keys go on to the next
item. The files are limited to 512, and the time limit also ends the search for them. The rules are in
[keyboard focus and key consumers](keyboard-focus-consumers.md#file-dialogs).

Checked with the release DLL and real dialogs whose program hides extensions through a private registry file: one
of two items with the same name, both, and one with another file, in the icon and details views; 13 steps passed
every file once and kept the dialog on the same item. The staged App showed the group, the filmstrip of the whole
folder and no "share all". 405 selected files took 0.5 to 0.7 seconds as before. Rust 486, Core 1325,
RasterHost 185, ParserHost 61 and ShellBroker 13 tests passed, with Clippy, the architecture
`-SkipDist` rules and the format check. A Windows that really hides extensions, folders on a network and the
mouse have to be tried.

## 2026-12-30 grid of a selection (not yet tried by hand)

`Ctrl+Enter` or the file count opens the files of a selection as pictures over the whole preview, in place of the
small popup. Images, the first page of a PDF and a frame of a video have a picture; Office documents and text
show their symbol, or what Windows has stored for them. The grid keeps its place while a file opened from it is
shown, and Esc leads back to it. Two images chosen there are compared, and a slideshow starts with the marked one.
The thumbnail view of folders and archives takes its pictures from the same loader.

RasterHost makes at most one picture at a time and starts only when a grid is open. The rules and bounds are in
[HANDLE-based preview inputs](handle-based-preview-inputs.md) and the keys in
[keyboard focus and key consumers](keyboard-focus-consumers.md).

Checked in the staged App with 17 files of different types, 120 images, a video that was playing and an audio file
in a small window: opening, moving, Esc in every order, the size of the tiles, the scroll position, comparison
including an animation, the slideshow, and the grids of a folder and a ZIP file. Core 1359, RasterHost 185,
ParserHost 61 and ShellBroker 13 tests passed, with the architecture `-SkipDist` rules and the format check. The
mouse wheel, Ctrl with a click and dragging from the grid have to be tried by hand.

## 2026-12-30 files out of an archive (not yet tried by hand)

A row or tile of a listing can be dragged to another program, copied with `Ctrl+C`, or saved with `Ctrl+S`, its
button or its menu. The same works for a file from an archive that is being shown: drag the image or the badge in
the title bar, share it, or use the `…` menu. Its title now has the real name of the file instead of `entry`.
[ADR-0005](adr/0005-files-leaving-an-archive.md) describes the copies, their names, their mark and how long they
stay.

Checked in the staged App with a ZIP file that carries the mark of the internet: files in the root and in a folder,
a device name, a name with characters that turn the text, a nested archive, an entry of 70 MB, a shown PDF and a
shown image. Names, contents and marks were right, and the copies that nobody took were gone after closing. Core 1402,
RasterHost 185, ParserHost 61 and ShellBroker 13 tests passed, with the architecture `-SkipDist` rules and the
format check. The real drag with a mouse, `Ctrl+C`, the dialog of "Extract to", Windows Share and an installed
package have to be tried by hand.

## 2026-12-30 follow-up of the review of the grid and the copies

A second look at the two changes above found four faults, and all of them could be shown:

- A file that was dragged out and changed by the other program came out changed the next time as well. Every copy
  is now given away once.
- The limit of 32 files and 512 MiB began anew with every start, so three runs left 96 files. It now counts what
  lies on the disk.
- Cancelling "Extract to" left its copy behind for up to a day. It is now deleted at once.
- The grid of a selection showed the old picture, size and dimensions of a file that another program had changed.
  It now compares the size and time of the files in view when it opens again, when a tile comes back into view
  and when the window becomes active.

Tests cover the first three. The staged App was checked with files that were replaced, changed back and deleted
while the grid was hidden, open and scrolled away. Core 1406, RasterHost 185, ParserHost 61 and ShellBroker 13
tests passed, with the architecture `-SkipDist` rules and the format check. The dialog of "Extract to" and the
return from a real editor have to be tried by hand.

## 2026-12-30 folder and archive listings

The listing has one toolbar for the path, the filter, the sort order and the view. In a narrow window it takes two
rows, and the type and the date make room for the name and the size. A review of that change led to these fixes:

- After a click on a column, on a view or in the sort menu the focus stayed on a button, so an arrow opened the next
  file of Explorer in place of the listing. The rows get the focus now, unless the button was reached with Tab.
- Escape in the filter box cleared the text and kept the focus, so it never closed the preview. The rows get the
  focus here too, and a second Escape closes the preview.
- A folder that cannot be opened looked like an empty one. The native listing now reports `isUnreadable`, and the
  App says that the folder can't be read.
- The path of an archive inside of another archive began anew. It now shows the whole way and leads to every folder
  and archive on it, including the directories inside of an archive. It consists of display names only.
- A desktop test of the unfixed build showed that a click on the picture or the name of an entry did nothing, in
  folders, archives and the grid of a selection. Only the margin of a tile reacted. `CanDrag` was on the content of
  the rows since `b705229`: WinUI then gives the mouse to the content with each press, and the release cancels the
  click of the row. The containers carry it now (`ItemFileDrag`), which WinUI supports, and the architecture guard
  refuses it anywhere else. The handler for double clicks had no effect and is gone. The second half of a double
  click is ignored, because it would open whatever has come under the mouse.
- A desktop test with a real mouse then showed that a double click on a local folder still opened an entry of it. The
  folder gives the window another size and place, and the two clicks were compared by their place in the window. The
  place on the screen decides now, and the second click no longer selects the entry under the mouse either.

Tests cover the path with its way back and forth, the folder that cannot be opened and the double click. The staged
App was checked with real key messages, with the header and the rows at widths from 340 to 900 pixels, and with a
folder whose access was denied. Rust 487, Core 1415, RasterHost 185, ParserHost 61 and ShellBroker 13 tests passed,
with clippy, the architecture `-SkipDist` rules and the format check. Single clicks were confirmed with a real mouse,
and so was the place on the screen for double clicks. The selection after a double click and a drag to another window
still have to be tried by hand: WinUI takes no made-up mouse messages.

## 2026-12-31 several rows of a listing (not yet tried by hand)

One click opens a row, so `Ctrl`, `Shift` and `Ctrl+A` select rows as in Explorer. While more than one is selected,
the summary shows how many, and the toolbar has buttons to extract, copy and clear. They leave together by a drag,
`Ctrl+C`, `Ctrl+S`, the buttons or the menu. `Escape` first stops an extraction, then goes back to one row, and closes
the preview only after that. `Enter` opens the row with the focus.

- `ArchiveExtractPlan` decides where the entries of an archive go: safe names, one target for each, none over an
  existing file, and folders with all that is in them. An incomplete listing does not offer its folders.
- `ArchiveBatchWriter` writes them one after another as new files with the mark of the archive. It deletes what it
  made if it has to stop, and nothing else.
- A drag or a copy takes at most 1000 files and 512 MiB, "Extract to" 4 GiB. Entries over 64 MiB and encrypted ones
  are left out, and the App says how many.
- The count at the mouse is drawn when the button goes down, because a drag that has begun does not wait for it.

The staged App was checked with real key messages in both views, a ZIP file with 300 files in a folder and one entry
with a path that leads outside, a nested archive, an extraction that was stopped with `Escape`, one whose preview was
closed and one that was replaced by the next. Nothing of these three stayed on the disk. 300 files took about two
seconds. Clicks with `Ctrl` and `Shift`, the drag of several rows, the clipboard and the dialog for the folder have to
be tried by hand.

## 2026-12-31 save an image as shown (not yet tried by hand)

`Ctrl+S`, the menu or a button beside the selected part saves the shown image or that part as a new JPEG or PNG, turned
as in the view. `ShownImagePixels` reads the pixels for this and for a copy; `ImageSavePolicy` chooses the format and
a free name, `ImageFileWriter` writes ([details](image-color-management.md)). The dialog opens in the folder of the
image. The shown file is open without permission to write, so choosing it as the target ends with a notice.

Checked with probes of the staged App: 48 MP photos turned, on their side and with EXIF, DNG, a transparent PNG and
SVG, a GIF frame, a 300 MP photo and a part of each. A 48 MP JPEG took 0.6 to 0.8 seconds and a PNG 1.6 to 1.7, with
about 185 MB more in the App, which were given back afterwards. Saving over the shown file left it unchanged, a
preview closed meanwhile still gave the complete file, and no draft stayed behind. The dialog was opened and
canceled, for a photo and for one in an archive. Core 1446, RasterHost 217, ParserHost 61 and ShellBroker 13 tests
passed, with the architecture `-SkipDist` rules and the format check. Choosing a place, the button with a real mouse, folders on a network
and HEIC photos have to be tried by hand.

## 2026-12-31 cards for programs, fonts and unknown files (not yet tried by hand)

EXE and DLL files showed all fields as one column of text, fonts showed their license, and unknown files showed four
lines. All of them now show a card: icon, name and type, up to six facts in the language of the App, and the other
fields behind "Technical details", which starts folded. A click on a row copies its value, here and in the details
beside an image. A drag still selects a part, and a click that only ends a selection copies nothing.

- Rust fills `PreviewCard` with IDs and plain values (`preview/card.rs`). `PreviewCardPolicy` in the App owns the
  labels, units and dates, and leaves out a fact that it does not know.
- The version and the certificate of a large program lie behind the first 4 MiB. They are now read with a seek and
  limits of their own, so the program can be of any size.
- A signature is only reported as present and not verified. The App never calls a file safe.
- A font shows its own letters: Latin, Chinese and other scripts, emoji or symbols, whatever it covers. Rust draws
  them from the retained HANDLE at the size of the view. Only that font is used, so a character it lacks is left out
  instead of drawn with another font. WOFF and WOFF2 are packed and show no letters.
- The Shell is asked for the icon only (`SIIGBF_ICONONLY`), so no thumbnail handler reads an unknown file, and not at
  all for online-only files. Unknown files also offer "Open with...".

Checked with probes of the staged App in English and Chinese, light and dark: programs with and without a signature,
libraries, Latin, Chinese, symbol and emoji fonts, a font collection, files from a ZIP file, and 30 fonts opened at
intervals of 0 to 90 ms, which always ended with the letters of the last one. Tab reaches "Technical details", and Space
closes the preview unless Tab led to a button. Facts took 2 to 50 ms and letters 5 to 140 ms, emoji being the slowest.
Rust 508, Core 1473, RasterHost 217, ParserHost 62 and ShellBroker 13 tests passed, with clippy, the architecture
`-SkipDist` rules, the native smoke test and the format check. "Open with...", a click on a row, a high contrast theme and
online-only files have to be tried by hand.

## 2027-01-01 times inside archives and notes for a release (not yet tried by hand)

The regression before 1.2.0 found times of files inside archives that were wrong since the first version.

- ZIP: the date was computed with 365 days a year and 30 days a month and the time of day was dropped, so recent files
  showed 13 to 18 days early. `archive_time.rs` now reads the DOS date and time as local time with the daylight-saving
  rules of that date (`TzSpecificLocalTimeToSystemTimeEx`, one more feature of the `windows` crate, no new
  dependency). An exact time in UTC in the NTFS or extended timestamp field comes first.
- RAR 4 took the same local time for UTC. RAR 5 archives that keep the precise time in the extra area showed none.
- A time outside 1970 to 9999 is left out. A TAR file could claim one that the App cannot turn into a date.
- A release takes its notes from `docs/release-notes/<version>.md` when that file exists. Both languages are required.
- The message for a file that Windows cannot play named a video extension for audio files too.

Checked in the staged App with four files of known times, packed by PowerShell, .NET, the `tar` of Windows, 7-Zip and
WinRAR 7.30 (RAR 5 in two forms). WinRAR no longer writes RAR 4, so that file was built by hand and compared with the
times WinRAR shows for it. All eight archives show the time of the original to the minute; the build before showed
wrong times for ZIP and RAR 4 and none for RAR 5. A ZIP file with 10,000 entries opens 20 to 50 ms later. Rust 517,
Core 1473, RasterHost 217, ParserHost 62 and ShellBroker 13 tests passed, with clippy, the architecture `-SkipDist`
rules, the ABI and Rust contracts and the format check.

## 2026-11-06 release validation for 1.0.3

The clean `ad7c0382e45edddbcffe7c1257ca30c7ba9d66fc` checkout passed the
authoritative `tools/release.ps1 -ExpectedVersion 1.0.3` sequence with the
pinned local .NET SDK `10.0.302`. The final run passed the Rust format/Clippy
checks, native tests, Release build, solution tests, architecture guard, and
signed sideload packaging. The first full test pass observed the known
RasterHost HANDLE-budget fluctuation under `E26-04`; four focused reruns of
`Repeated_image_handle_previews_release_sources_without_linear_handle_growth`
then passed, and the subsequent full release run passed.

The local sideload artifacts are `artifacts/QuickLook.Next-1.0.3-win-x64.msix`
with SHA-256
`45432de783c24b875fd0ad4cb98f9c6133224e66285b1e0004ca2236bd9d568a` and
`artifacts/QuickLook.Next-Installer-1.0.3-win-x64.zip` with SHA-256
`d4a5cdd107c1b4f76b7b025132b3363f9fe62c2ebcbf308672085d1653932938`.

GitHub `v1.0.3` is already published from this commit and its Actions package,
publish, build-and-test, and website checks are successful. The remote installer
hash differs from the local rebuild because the packaging output is not byte
reproducible, so the published asset remains the workflow-produced artifact.

The Store-identity candidate was generated locally and passed the Store package
guards. It is x64, unsigned for Microsoft re-signing, version `1.0.3.0`, and
uses `Uranus92.QuickLookNext` with publisher
`CN=FDE9F71C-A397-410B-81EE-36E18F4325E5`. The candidate manifest records
MSIX SHA-256
`586a6848a42bde43f8353e9f19c3aecd469402b5d67d6d56bdda0a0ee9d538b1` and
MSIXUPLOAD SHA-256
`62d70c45472289cdd66416952111aa1dbe803179618a1b87ad725bd8d615729f`.
The authenticated GitHub Actions run
`42256375469` (`Microsoft Store Candidate #6`) then passed on rerun attempt 2
from the documentation commit `93274fa`. The workflow validated Partner Center
identity configuration, reran the release and Store guards, built the x64
candidate, attested its provenance, and uploaded the workflow artifact.
Partner Center upload, WACK, Store certification, Store-signed acquisition,
install/update/uninstall, and final listing evidence remain open because this
workflow stops at candidate packaging and artifact upload.

The following acceptance tracks remain intentionally uncovered for this batch.

- physical HDR-panel and visual-golden acceptance;
- loading cancellation timing, cloud/network placeholders, rapid-pressure input,
  and measured host-drain/resource-latency budgets;
- packaged UI/manual regression evidence for the newly rebuilt Store-identity
  package;
- Store-signed installation/update/uninstall evidence and Partner Center
  publication confirmation.

## 2026-11-07 physical HDR spot check

The installed `1.0.3` package was opened on the active HDR display with the
generated PQ/BT.2020 10-bit AVIF
`artifacts/hdr-manual-2026-11-07/pq-bt2020-test.avif`. Its SHA-256 is
`AAD935DAA2804C6CD1AC57AEEA22D0E5B8AB1AA740AF5162346ED9995B6C70F9`.
The App log reported `capability=HighDynamicRange; hdrEnabled=True`, and
RasterHost reported `hdrScRgbSurfaceSupported=True` together with
`sourceProfile=PqBt2020`, `sourceBitDepth=10`,
`sourceMetadataComplete=True`, `decodedHdrPayload=True`, and
`selectedFormat=R16G16B16A16_FLOAT_SCRGB`. The App attached the same FP16
surface with `hdr=True`.

The path and transport checks passed. The synthetic sample showed severe
magenta/white block artifacts in the preview, so visual-golden acceptance is
not passed. This sample is a generated smoke input rather than a licensed
reference image. The raw evidence remains in
`%LOCALAPPDATA%\\QuickLookNext\\logs\\app.log` and
`%LOCALAPPDATA%\\QuickLookNext\\logs\\raster-host.log`.

The artifact was then rebuilt with the HDR upload fix in
`src/QuickLook.Next.RasterHost/CompositionProducer.cs`. The FP16 upload path
now uses `width * bytesPerPixel` for `SysMemPitch`, so
`R16G16B16A16_FLOAT` rows use eight bytes per pixel while SDR rows continue to
use four. The separately installed local package `1.0.3.1` was reopened with
the same PQ sample. The complete test pattern rendered without duplicated rows
or magenta/white block artifacts. RasterHost again reported the same complete
PQ metadata and FP16 scRGB selection, and App attached the HDR surface.

The focused .NET test host could not connect within 90 seconds in the current
isolated SDK environment, so the manual retest and build logs are the evidence
for this fix. The pinned release SDK environment remains required for the
formal test gate.

The September 2026 HDR follow-up adds deterministic PQ/scRGB selection,
generation-tagged display refresh, HLG SDR fallback, and bounded hdr decision
diagnostics. See [hdr-validation-matrix.md](hdr-validation-matrix.md).
Release build/Core/RasterHost focused verification passed; the synthetic HDR
smoke retest now passes after the row-stride fix, while physical HDR-panel and
licensed visual-golden acceptance remain pending. An earlier run failed to create
the restricted token (CreateRestrictedToken, Win32 87). The full local architecture
sequence and restricted-host launch smoke passed on 2026-10-12; that earlier
failure remains historical evidence rather than a current verified blocker.

## 2026-11-08 release candidate validation for 1.0.4

Version `1.0.4` includes the FP16 HDR upload stride fix from commit `9f9ed0c`.
Rust format/Clippy and native tests passed, with 364 tests passed and one
ignored corpus test. The pinned .NET SDK `10.0.302` restored the locked solution
and produced a Release build with seven `NU1900` vulnerability-feed warnings.
The local release script's .NET format step was blocked by the isolated
BuildHost named-pipe permission error. A temporary validation copy skipped only
that formatter step. The solution build passed, while the Core, ParserHost,
RasterHost, and ShellBroker integration testhosts each failed to connect within
the 180-second environment timeout. No managed test assertion failure was
reported.

The attached user image was recorded as
`artifacts/hdr-manual-2026-11-07/user-downloaded-hdr-test.jpg`, SHA-256
`3268D7A568FBD63D1E0FDDC75B534B8ACCA2A45325631E696E7B7CDB058D7E72`.
It is an SDR JPEG sanity sample viewed on the active HDR display. The PQ/BT.2020
synthetic sample remains the HDR acceptance input, and the corrected local
preview showed no duplicated rows or magenta/white blocks after the row-pitch
fix.

The locally signed sideload package passed `tools/test-release-artifacts.ps1`.
The MSIX `artifacts/QuickLook.Next-1.0.4-win-x64.msix` has SHA-256
`0d7929beae3f0331774631761420cc5b450b747a0d273a3dac83d68d034479bd`.
The installer `artifacts/QuickLook.Next-Installer-1.0.4-win-x64.zip` has
SHA-256 `08c6a90fb844d28116ed75836861b26c087d07a267d433f11bbc37c38138d0d3`.

The local Microsoft Store candidate is unsigned for Microsoft re-signing,
version `1.0.4.0`, identity `Uranus92.QuickLookNext`, publisher
`CN=FDE9F71C-A397-410B-81EE-36E18F4325E5`, and publisher display name
`Uranus92`. Its MSIX SHA-256 is
`f1249ed996481b71937ac7eed4fdd5a565662e2d79eabbe6d899e5c63971c3eb` and its
MSIXUPLOAD SHA-256 is
`609027919df08fb47f6e7989b093cc1a9dced3e75376bd26327764efb770b2e1`.
The manifest is `artifacts/QuickLook.Next-Store-1.0.4.0-manifest.json`.

The authoritative GitHub Actions release workflow and the manually dispatched
Microsoft Store Candidate workflow still need to run from the release commit.
Those hosted Windows runs are the remaining release gates for the official
GitHub Release assets and the workflow-produced Store candidate. Partner Center
submission, WACK, Store-signed acquisition, install/update/uninstall, physical
HDR-panel acceptance, and licensed visual-golden comparison remain open.

The hosted gates then completed successfully. CI run `42393485170` passed, and
Release run `42393485169` passed in 20m 59s. GitHub published
[`v1.0.4`](https://github.com/SherlockChiang/QuickLook.Next/releases/tag/v1.0.4)
from `d099291`; the workflow installer asset SHA-256 is
`de3a815e47dbd0165b4c5445006ae4b99f58f76e0fff19e618fd5a966b040418`.
The release run also uploaded the SPDX manifest, release metadata, update feed,
and build attestation. The only hosted annotation was the repository's existing
Node.js 20 deprecation warning for the pinned artifact-upload action.

Microsoft Store Candidate run `42395758391` (#7) passed in 25m 0s from the same
commit and uploaded artifact `QuickLook.Next-Microsoft-Store-7` with GitHub
artifact digest
`sha256:ac8d4865b405d7eba8dec2d97c3ba8b2b8539e12af26e63b2af5417335d06a08`.
This workflow ends at unsigned candidate packaging, provenance attestation, and
artifact upload. Partner Center submission and all Store-signed acceptance
items remain open.

## Fixed And Hardened

- Update metadata rejects malformed shapes through one `FormatException`
  contract. Update checks share a five-second header/body deadline and cancel
  when settings closes; completion cannot update a closed settings window.
- UI heartbeat monitoring runs independently of the dispatcher, with a single
  queued acknowledgement. Text reveal waits for the latest committed render
  task and rejects canceled/stale completions. Filmstrip metadata uses bounded
  background snapshots; its cache performs no filesystem queries on the UI path.
- `tools/doctor.ps1` provides read-only pinned toolchain checks. Heartbeat,
  text readiness, and thumbnail snapshots have focused helper boundaries and
  behavior tests. Broader MainWindow/Rust splits remain evidence-driven work.
- Rust-first preview path: text, folders, archives, packages, mail, certificates,
  executables, torrents, and lightweight Office previews are handled by the
  native layer rather than the legacy .NET plugin pipeline.
- ParserHost targets `net10.0-windows` for its Win32/FFI transport, without
  Windows SDK or CsWinRT projection dependencies. Its output/test/release paths
  use that framework independently of App/RasterHost. The current non-PDB host
  payload is 24.23 MiB smaller; stale-output selection and restricted-host
  launch are covered. See `O26-04` and `verification-baseline.md` for evidence.
- Ordinary native CI tests include bounded reader properties for ZIP,
  Torrent/bencode, CFB/MSG and SQLite/WAL. Synthetic valid/mutated inputs check
  fragmented reads, typed length rejection, cancellation during actual I/O,
  fresh previews after cancellation and bounded JSON. Positive properties check
  extraction capacity, names/sizes, UTF-16 subjects and committed WAL pages.
  See CONTRIBUTING.md for seeds, budgets, replay and extended runs. Broader
  coverage-guided fuzzing and sanitizer execution remain open under `R26-P1-10`.
- The native crate compiler-enforces explicit unsafe operations and Clippy safety
  explanations across root, FFI, Win32 and tests, while preview modules forbid
  unsafe code. Raw-pointer packet writers and retained callback registration
  require unsafe Rust callers with alignment, disjointness and lifetime contracts.
  Compiler fixtures accept a documented call and reject five invalid uses of the
  actual attributes/writer modules. COM workers own thread-affine initialization;
  cached interfaces drop before the apartment on normal and unwinding exits.
  Managed intent callbacks contain exceptions; empty legacy output returns before
  copying to a null pointer. These checks do not establish foreign pointer
  provenance or eliminate the remaining fuzz/sanitizer work.
- The native preview implementation is being split by bounded format family: shared DTO/common
  helpers, folder listing, Text/Markdown/CSV/TSV, JPEG/PNG/GIF/WebP/TIFF image metadata,
  GIF/WebP/APNG animation classification, Torrent/bencode, executable/PE/CLR/AuthentiCode,
  MIME/mail plus seek-based Outlook CFB, EPUB/FB2 ebook parsing, media, archive, Office, package,
  and database families now live in focused submodules with their own tests. CHM, dump, and ELF
  have focused modules as well. Most path/HANDLE FFI families are isolated, including static
  image and waveform HANDLE adapters; animation ABI, decode implementation, and Explorer/hook
  ownership still share the native root. Schema v2 generates ABI constants and
  compile-time checks for all 73 project C exports and three callback types.
  Version/capability getters are constant-evaluated and runtime-tested against
  exact schema values. Function implementations and managed declarations remain
  handwritten. Schema bindings cover 70 P/Invokes in seven owners across App,
  ParserHost, RasterHost and ShellBroker, plus eight unmanaged callback
  definitions. Release metadata is checked without loading target assemblies,
  including fixed-arity exact-name Cdecl imports, PreserveSig, byte-array In/In-Out and
  scalar Out directions, native-sized types and one-byte callback bool returns.
  Eight raw callback parameter positions have explicit delegate mappings;
  these verify declaration compatibility, not the actual pointer value/lifetime.
  Shared raw-pointer adapter behavior is checked by an executable probe over the
  real `ffi::common`, `ffi::raster_packet`, `ffi::file_probe`,
  `ffi::thumbnail`, `ffi::path_preview`, and `ffi::routing` modules, including canaries,
  status/length semantics, packet bytes, path errors, text classification,
  thumbnail typed errors/cancellation, and panic containment. Observable
  substitutes check all twelve path exports, argument/renderer forwarding,
  pre/post-render cancellation, optional kind fallback and panic recovery;
  actual format parsers remain independently covered by Rust workspace tests.
  Three actual routing exports additionally check classifier arguments/results,
  optional extension/kind fallback versus invalid magic rejection, actual input
  limits and folder output/callback/panic behavior against observable providers.
  A separate HANDLE probe compiles the real `ffi::handle_preview`,
  `ffi::handle_container`, `ffi::handle_structured`, `ffi::database` and `native_input` modules
  with actual Win32 reopen ownership. Observable provider substitutes cover the
  four container and four structured exports'
  exact renderer/name/length/mtime/callback forwarding, all typed statuses,
  cancellation, canary-preserving output negotiation and panic recovery;
  real format-parser limits remain independently tested. Text-empty I/O versus
  cancellation is checked with a one-shot poll callback so the shared post-render
  cancellation check cannot mask an incorrect inner result.
  The database path/SQLite exports additionally cover distinct pinned main/WAL/SHM
  bytes, absent versus present-empty companions, all optional tuples, native
  failures and cleanup after a later reopen fails. Exact/one-byte-over real
  file lengths test all three actual byte limits. Both output protocols,
  legacy zero-on-cancellation, typed errors, cancellation precedence, panic
  containment and fresh recovery are checked with observable providers, not
  substitutes for the real SQLite/WAL parser tests.
  The shared/path/routing gates require 120 compiled mutations to fail, and the 18-group HANDLE
  boundary gate adds 112 compiled mutations (232 total across the current FFI
  behavior fixtures). The former helper test-name/line-budget, file-probe and
  thumbnail test-name, path-preview
  test-name/child-test-line-budget, HANDLE test-name/line-budget, and container
  pre-cancellation-test-name/line-budget/reader-status-call-shape checks, and
  structured pre-cancellation-test-name/line-budget/mail-forwarding rules,
  the routing line-budget rule, and database test-name/line-budget/reader-forwarding
  and equivalent limit-presence rules were
  removed after coverage was added; independent implementation bounds remain
  where applicable. Path-preview, routing, container, structured and database unit tests,
  module ownership and first-statement panic-boundary rules are retained.
  Wider source-guard migration remains `O26-06c`.
  The built win-x64 DLL export table is inspected without loading the DLL,
  including an explicit separate inventory of 19 incidental qcms 0.3.0 symbols.
  They are not supported QuickLook ABI entry points; unknown, missing, forwarded,
  unnamed exports or ordinal aliases fail the guard. PE names alone do not prove signatures.
- Syntax-highlight tokenization lives in the native layer: `ql_highlight_spans` returns bounded
  UTF-16-offset token spans for the managed text presenter to slice, with caps on input bytes and
  span count, and the App degrades to plain rendering if the native call is unavailable.
- RasterHost is lazy-started and scoped to surface-producing work: images, PDF
  page rasterization, shell thumbnails, and fallback media/image surfaces.
- Supervised RasterHost, ParserHost, and ShellBroker processes apply a shared
  process-wide error policy before any argument parsing or native initialization.
  They request WER no-UI reporting and fail closed against interactive system
  error dialogs with the process no-GP-fault-box mode. That guarantee takes
  priority over best-effort WER/local-dump capture; the RasterHost supervisor
  still records the exact decimal/hex exit code before scheduling a restart.
- Preview errors expose a generation-bound Copy Diagnostics action. It copies a
  sealed, maximum-1024-character JSON snapshot containing only a stable error
  code, lifecycle phase, correlation ID, application version, normalized format,
  and coarse size bucket. Paths, file names, localized messages, titles, and file
  contents are not inputs to the schema.
- Tray context menu handling is isolated in `TrayIconManager`. It uses a native
  popup menu because the preview window is normally hidden/no-activate, so a
  WinUI `MenuFlyout` anchored to the App XAML root is not reliable for tray
  right-clicks.
- WebView/WebView2 use is guarded out of the product path.
- Legacy `.NET Plugin.*` projects are kept as reference source only. They are
  not in the default solution, default plugin discovery path, or release package
  boundary.
- Legacy contracts are explicitly documented as reference/plugin contracts.
  `PreviewResult.Bgra` is marked obsolete and the hot path uses Rust/native JSON
  plus shared raster surfaces instead.
- Native Reader and XML preview boundaries are hardened:
  - ParserHost connects/authenticates its pipe before native ABI initialization. Supervisors use a
    15-second cold-start/ready budget and require the generation's ready task to complete before
    reuse, preventing idle prewarm from starting a real JSON request's five-second timer early.
  - ABI 2/3 text, executable, torrent, mail, SQLite snapshot, archive, ebook, and archive-entry previews
    accept authenticated ParserHost disk-file handles directly, validate exact lengths, and reopen
    them with independent file positions before Rust reads them.
  - Plain text, Markdown, CSV, TSV, executable metadata, torrent listings, mail metadata,
    database previews, archive listings, and ebook previews no longer create ParserHost input anchors or reopen the
    logical source path.
  - Executable reads remain capped at a cancellable 4 MiB prefix. Torrent reads are exact and
    cancellable with a 16 MiB cap before the existing depth-64/node-100000 bencode limits.
  - Mail uses `ql_preview_mail_handle` and capability bit 21. EML/MIME retains its cancellable
    256 KiB prefix, while Outlook MSG uses checked, on-demand CFB sector seeks against the exact
    source length. FAT/DIFAT/directory/mini-stream/property limits remain explicit and all physical
    CFB reads share a 1 MiB cumulative budget, so valid properties beyond 256 KiB remain visible
    without buffering the complete message.
  - Lazy PDF text search/copy uses `ql_extract_pdf_text_handle` and capability bit 22 over a
    reopen of the exact pinned PDF object. Rust owns page mapping and hard input, page,
    decompression, object, per-page text, and aggregate text bounds; malformed work remains inside
    the supervised 512 MiB ParserHost and does not delay raster first-page rendering.
  - SQLite uses the dedicated `PreviewOpenSqliteHandles` IPC envelope and
    `ql_preview_sqlite_handles` ABI entry point. The host adopts the main/WAL/SHM slots before
    validation and never creates an input anchor. Only the App derives `-wal`/`-shm` sibling names.
  - SQLite main-prefix parsing is capped at 1 MiB, WAL input at 64 MiB, and SHM input at 4 MiB. SHM
    is diagnostic only. WAL overlay validates header/frame salts and rolling checksums, stops at the
    first invalid frame, and applies only frames through the last valid commit marker.
  - Local SQLite files and existing companions are pinned read-only with `FILE_SHARE_READ` only.
    Sharing violations fail closed; only a missing optional companion is treated as absent.
  - Published direct HANDLE archive listings retain their owning source handle by parent preview
    request ID. This includes an EPUB presented as an archive when its already-open ZIP reader has
    no usable OPF. Entry extraction resolves that parent before the legacy path fallback and calls
     the dedicated archive-entry HANDLE ABI. Parent close, failed publication, replacement, and
     disconnect dispose retained owners and reject new leases; an in-flight extraction keeps its
     independently reopened lease until completion. Normal content ebook previews remain stateless.
  - Archive HANDLE inputs use a 16 TiB logical envelope because the readers seek over payload bytes
    instead of buffering the source. ZIP container validation limits central-directory work to
    32 MiB and declared entries to 100,000 before listing scans apply their existing
    10,000-record/5,000-item bounds. TAR/TGZ scans retain their 512 MiB decompressed-read,
    four-second, and cancellation limits. RAR4/RAR5 is a header-only, CRC-validating scanner with
    2 MiB per-header, 10,000-header, four-second, and 5,000 represented-item bounds. It performs
    checked `u64` seeks; caps normalized paths at 1,024 UTF-8 bytes/128 components and aggregate
    represented path strings at 2 MiB; never decompresses payloads; and publishes a browse-only listing.
    RAR4 legacy names preserve valid UTF-8 and use a deterministic Windows-1252 fallback when the
    byte sequence is not UTF-8; the same fallback applies when the optional Unicode name tail is unusable.
    The listing summary labels this boundary, and activating a RAR entry explains that entry content
    cannot be opened instead of failing silently.
    ZIP entry extraction retains 64 MiB compressed/uncompressed caps, a 1,000:1 expansion-ratio
    cap, and a four-second deadline; RAR entry extraction fails closed.
  - Ebook HANDLE inputs are capped at 256 MiB. EPUB processing limits central-directory work to
    32 MiB, ZIP entries to 8,192, cumulative decompression to 16 MiB, metadata XML to 2 MiB, chapter
     input to 768 KiB, retained chapters to ten, and retained text to 140 Ki characters. Missing or
     unusable OPF data reuses that same validated ZIP reader to publish a bounded archive listing with no root
    path; it never reopens the logical name through the path-based archive renderer.
  - The HANDLE ABI keeps stable capability bits for text (0), executable (1), torrent (2), SQLite
     snapshot (3), archive (4), Office (5), ebook (6), archive entry (7), static ICO (8), SVG (9),
     GIF static/animation (10), package preview (11), package icon extraction (12), and final local
     HANDLE probe (13), general raster image input (14), general GIF/WebP/APNG animation (15),
     Office layout image decode (16), Rust image waveform packets (17), caller-owned archive
     entry output (18), optional retained-HANDLE image metadata (19), optional direct GIF output
     (20), ParserHost mail input (21), PDF text (22), further Office pages (23), and open PDF
     documents (24).
     Bit 8 remains the published ICO-only static-image capability; bit 14 gates
     PNG/JPEG/BMP/TIFF/WebP native HANDLE fallback. Bit 15 is additive and optional for ABI 3
     consumers; the stable GIF export and bit 10 remain available as a compatibility fallback.
     Bit 17 is additive so WIC/system decoders can retain their bounded managed waveform fallback.
     Bit 18 is required by ParserHost and streams archive children directly into an App-owned
     zero-length output object.
     Bit 19 is optional for RasterHost and gates a parent-bound metadata sidecar without making an
     older ABI 3 raster DLL unusable.
     Bit 20 is optional for RasterHost; bit 21 is required by ParserHost before it calls the mail
     HANDLE entry point.
     Implemented HANDLE
     exports retain status codes through
    `LIMIT_EXCEEDED == -9`, exact output-size negotiation, panic containment, capability detection,
    and direct invalid-handle/file-position tests.
  - UTF-8 text preview truncation backs up to a valid char boundary.
  - UTF-16 BOM text truncation avoids dangling half code units.
  - Office preview text truncation is char-boundary safe.
  - Office hero and package icon raster candidates are rejected before full decode when either
    dimension exceeds 8,192 pixels or the source exceeds 16 million pixels. XHTML and FB2 output
    limits use incremental character accounting rather than rescanning the full output per XML event.
  - Local certificate previews read at most 1 MiB directly from the transferred file object and use
    the strict single-certificate DER/PEM loader without creating a ParserHost input anchor.
  - XML text extraction supports named entities and decimal/hex numeric
    character references.
- Archive/package internal reads now have a hard read cap in addition to ZIP
  metadata size checks. This covers Office XML parts, embedded Office images,
  MSIX/AppX manifests, and package icon extraction.
- UI strings now flow through `Strings/en-US/Resources.resw` via `UiStrings`,
  with fallback values for unpackaged/debug resource loading failures.
- Stable visible XAML labels use `x:Uid` resource entries for the title brand,
  preview detail labels, image zoom presets, and preview chrome actions.
- The title bar opens the shown file and holds one menu for every kind of preview
  (`FileCommandBar`). A right click on the preview opens the same menu.
- Folder/listing previews use reusable theme-aware multi-layer vector folder/archive icons in both
  rows and Hero surfaces, while asynchronously replacing real filesystem rows with Shell
  thumbnail/icon cache images when available. The archive icon is the folder with a zipper.
- Virtual archive entries use those multi-color vector fallbacks plus extension-aware glyphs for
  common images, media, archives, Office documents, code/text files, installers, certificates,
  torrents, and disk images.
- Native animated-frame presentation writes into the fixed WinRT pixel buffer without resizing it
  and releases the buffer stream before invalidation. GIF, animated WebP, and APNG now decode through
  retained HANDLE leases without reopening the logical path. Rust publishes tri-state animation
  metadata so confirmed static files are skipped while unknown metadata remains compatible with
  older native binaries. The animation follow-up uses a separate 20-second timeout and preserves
  the static preview if decoding times out. Rust writes the bounded frame packet directly into an
  unnamed RasterHost section; the App duplicates only `SECTION_MAP_READ`, validates the mapped
  packet once, retains that view for playback, and acknowledges the remote owner. It stores only
  delay/offset descriptors and writes each mapped frame span directly to `PixelBuffer`; no per-frame
  `byte[]` or `ToArray()` remains. Waveform reads and unmapping share one lifetime lock. The former
  `raster-animation` packet file is gone.
- App-process Windows Property Handler reads have been removed. Image metadata is now an optional
  RasterHost child bound to the exact retained image request. It runs bounded Rust metadata, the
  fixed System32 photo Property Handler over a read-only `IInitializeWithStream`, and WIC over
  independently reopened HANDLE streams in parallel, merging fields as
  `native > Property Handler > WIC`. The child carries no path, does not delay the first surface,
  may finish after parent close through its independent lease, and is canceled/drained on child
  close or disconnect. The Property Handler is activated directly from System32 without user COM
  registration; a provider that misses the 1.5-second budget and cannot drain in 250 ms fail-stops
  RasterHost. App `StorageFile.Properties`, `IInitializeWithFile`, parsing-name stores, and logical
  path fallback remain forbidden.
- Office and package Hero extraction use the same anonymous-section ownership contract in
  ParserHost. The App maps the exact bounded packet read-only and copies only its validated BGRA
  payload; close, publication failure, Host replacement, and disconnect release the owner. The
  former `parser-raster` handoff directory is no longer created.
- ShellBroker thumbnail handoffs release their broker-owned HANDLE and packet directory on explicit
  `CLOSE` and on abrupt pipe EOF. Channel teardown tolerates the expected broken-pipe flush while the
  independently duplicated App HANDLE remains readable.
- ShellBroker responses cross a testable Core parser before reaching App state. Request IDs, invariant
  numeric fields, 512-pixel dimensions, exact BGRA packet lengths, strict UTF-8 errors, and packet
  headers are validated; malformed control output or a bad packet recycles the broker instead of
  leaving an untrusted connection available for another request.
- Folder navigation and listing icon work use the active preview cancellation
  token/generation guard so stale results do not merge into a later preview.
- Autostart now prefers HKCU Run, uses Startup-folder shortcuts only as a
  fallback, and repairs stale QuickLookNext entries that point at an old exe.
- Cloud placeholders require localized user consent before content access. Hydration is bounded by a
  256 MiB application-read policy, a 45-second timeout covering stream open and reads, preview
  cancellation, and generation-guarded progress updates; declined, oversized, timed-out, or failed
  downloads remain metadata-only previews.
- Specialized/professional formats are covered in frequency order with bounded
  native metadata previews: fonts, SQLite/database headers, media container
  info in the playback chrome, ELF/minidump diagnostics, and safe Mail/CHM
  header previews.
- The EXIF location crash investigation is resolved at the UI boundary: the
  Google Maps action is a static XAML control instead of a dynamically-created
  button/resource lookup during EXIF row rendering. Coordinates inside mainland
  China are automatically converted from WGS84 to GCJ-02 before opening Google
  Maps; non-China coordinates are left unchanged.
- EXIF side-panel state/rendering is isolated in `ExifPreviewPresenter`, leaving
  `MainWindow` responsible for preview lifecycle and metadata loading rather
  than row/control construction. Info and EXIF share `PreviewDetailList`, a
  XAML-declared list. A click anywhere on a row copies its value, and a drag selects a
  part of it (`DetailRowTap`). The open tab and the EXIF scroll position stay while images are switched and end with the preview.

## Verification Commands

Run these from the repository root:

```powershell
cargo test --locked --manifest-path native\quicklook_next_native\Cargo.toml
dotnet msbuild native\QuickLook.Next.Native.proj -target:Build -verbosity:minimal
dotnet test tests\QuickLook.Next.Core.Tests\QuickLook.Next.Core.Tests.csproj -c Release
dotnet test tests\QuickLook.Next.ParserHost.IntegrationTests\QuickLook.Next.ParserHost.IntegrationTests.csproj -c Release
dotnet test tests\QuickLook.Next.RasterHost.IntegrationTests\QuickLook.Next.RasterHost.IntegrationTests.csproj -c Release
pwsh -NoProfile -File tools\smoke-native.ps1
pwsh -NoProfile -File tools\smoke-exif-map.ps1
dotnet build QuickLook.Next.slnx -c Release
pwsh -NoProfile -File tools\guard-performance-bounds.ps1
pwsh -NoProfile -File tools\guard-format-registry.ps1
pwsh -NoProfile -File tools\guard-stale-callbacks.ps1
pwsh -NoProfile -File tools\guard-architecture.ps1 -SkipDist
pwsh -NoProfile -File tools\benchmark-handle-handoff.ps1
pwsh -NoProfile -File tools\benchmark-office-pages.ps1
git diff --check
```

Useful targeted checks:

```powershell
rg -n "TrackPopupMenu|CreatePopupMenu|AppendMenu|DestroyMenu|TPM_|MF_CHECKED|MF_STRING" src\QuickLook.Next.App
rg -n "WebView|WebView2" src native tools README.md docs
rg -n "QuickLook.Next.Plugin." src tools README.md docs
rg -n "read_to_end\(&mut bytes\)" native\quicklook_next_native\src\preview.rs native\quicklook_next_native\src\preview
```

The tray popup search should only hit `src/QuickLook.Next.App/TrayIconManager.cs`.

The shared bounded-reader helpers now live in `preview/bounded.rs`. Its
`read_to_end` calls are limited to:

- `read_reader_prefix`, which reads through `take(max_bytes)`.
- `read_limited_to_end`, which reads through `take(max_size + 1)` and rejects
  payloads over the cap.

## Known Remaining Work

- Complete the evidence-first delivery baseline, then measure the input-to-first-paint path and
  mixed-format close/reopen resource recovery. Existing focused host leak tests are not a full
  packaged App performance baseline.
- Explorer selection COM queries run on a dedicated Rust STA worker with a bounded request queue
  and generation checks for close and switch events. Include its queue and selection latency in
  the packaged App performance baseline.
- Archive, Office, package, database, and media parser families are already separated. Further
  extraction should target the remaining decode/animation/Win32 ownership or App lifecycle
  boundaries when it improves testability, not just reduce root-file line counts. Consolidate
  duplicated structural guards without weakening their contracts.
- The final animated-frame upload still copies from the retained CPU section into
  `WriteableBitmap.PixelBuffer`. A future direct GPU shared-surface renderer is optional and should
  be justified by profiling before adding cross-process D3D synchronization.
- Expand the allowlisted Property Handler field mapping only when a concrete Windows metadata gap is
  demonstrated; keep every supplement inside RasterHost and HANDLE-stream based.
- Keep Office layout approximate and bounded. Word and PowerPoint previews show
  themes, master artwork, shapes, tables, charts, headers, and page breaks from
  the Rust parser (`preview/office/`), drawn page by page near the viewport by
  `OfficePageRenderer`. Up to 16 pages come with the initial HANDLE preview and the others,
  up to 10,000, on request (`OfficePageSource`, `ql_preview_office_pages_handle`). ParserHost keeps
  an open Word document parsed, with pagination checkpoints, so that later requests lay out only
  nearby pages (`preview/office/document/kept.rs`, `document/pages/resume.rs`).
  A page too large for one response keeps its place and a labeled simplified preview.
  The caption and accessible name both disclose the reduction.
  PDF, Word, and PowerPoint share one page bar and the same page keys, and
  `PageTurnTarget` keeps the page turned to as the current one while the view
  still scrolls there, so quick turns are all counted. In Word and PowerPoint a
  scroll that heads elsewhere gives that page up at once. Previously aimed offsets are tolerated
  only during an uninterrupted series of turns. Once settled, scrolling back to an older target
  gives control to the reader. This is intentionally
  not a full Office rendering engine. Full style parity, macros, animations, formula recalculation, and
  complete Office compatibility remain out of scope for the default preview
  boundary.
- Expand real-world smoke assets for larger PDFs, malformed archives, unusual
  APK/MSIX manifests, mixed-encoding text files, and complex Office files.
  Current smoke coverage includes UTF-16 text and corrupt ZIP fail-closed checks,
  but still needs more externally sourced real-world files.
- Push cancellation deeper into Rust/native decode/listing loops. The App passes
  a native cancellation callback and prevents stale merge/update work, but some
  third-party codec calls still contain non-interruptible spans once entered.
- Keep improving the primary image path:
  - The filmstrip fills the part on screen first, then 20 images on each side of the
    current one and one strip length around the visible part (`FilmstripThumbnailLoader`),
    with LRU eviction to bound memory in large folders.
    RasterHost now sends an optional 96x96 (at most 36 KiB) thumbnail after the
    current image's surface and readiness, sampled from its existing SDR pixels.
    The App validates dimensions/length and the current request before applying
    it. This active-request fallback is cleared on reset and is never cached under
    a newly resolved path. Neighbor lookups in the App remain Shell-cache-only.
    RasterHost makes the missing thumbnails of up to 20 local images on each side
    from HANDLEs; formats that Windows cannot decode keep an image placeholder.
  - Adjacent image prefetch decodes the next and previous image at window size, one at a time.
    Opening another image stops it, so quick Explorer selection changes do not keep decoding old
    images. The kept pixels are bounded and matched by HANDLE identity; see
    [HANDLE inputs](handle-based-preview-inputs.md#current-boundary).
  - Large image decode should keep checking the native cancellation callback
    around codec, resize, color-conversion, and final-copy boundaries.
- PDF surface caching intentionally keeps the visible range plus at most five
  offscreen page surfaces. Presenter viewport events are coalesced on the UI
  dispatcher, generations reject stale results, and RasterHost cancels older
  in-flight generations for the same request/page before starting a newer one;
  continue improving coalescing without returning to unbounded GPU retention.
- PDF pages are laid out by their own sizes (`PdfPageLayout`). RasterHost reports up to 20,000 of them
  with `PreviewReady`, within 200 ms and only when they differ; the App treats them as untrusted. Pages are
  requested at the pixels they cover on the display, including the reader's zoom, and are drawn
  again 120 ms after zooming or resizing has stopped, while the previous picture stays. One page has at
  most 12 megapixels (`PdfRenderBudget`), all pages drawn ahead share 28 (`PdfPageRaster`). The host
  holds every page twice (flip-model swap chain) and has a 1 GiB job limit: zooming a 200-page A4 document
  to the maximum peaked at about 720 MB. Beyond the page limit, deep zoom shows an enlarged picture;
  drawing only the visible region would lift that.
- Continue Shell icon coverage for virtual archive entries if a stable file type
  icon can be resolved without pretending the virtual item is a real path.
- Existing bounded MP4/media summaries, Outlook MSG property streams, and SQLite schema/row
  samples should not be confused with full professional-format engines. Broader extraction,
  including CHM topics, requires a concrete preview need and explicit bounds; no WebView fallback.
- Continue the HANDLE ABI migration only after each reader accepts a bounded `Read` or `Read + Seek`
  input. SQLite snapshots, archive listing/entry extraction, and ebooks now have explicit HANDLE
  boundaries. Office main/layout and follow-up hero extraction now share one retained HANDLE source;
  RasterHost ICO, SVG, general raster, and GIF/WebP/APNG animation previews now decode from
  independent leases on a retained HANDLE source without an input anchor. Local system-codec images
  now wrap an independently
  reopened source lease as a WinRT random-access stream and do not create an input anchor. Local PDF
  sessions now load and retain the exact HANDLE-backed WinRT stream through page rendering, with
  HANDLE-derived cache identity. PDF session close tracks and drains the underlying WinRT render
  task even when its cancelable waiter exits; document-owned streams and synchronization objects
  are released only after that drain. A render that cannot drain within 12 seconds terminates the
  RasterHost so the process boundary reclaims the non-cancelable Windows PDF operation safely.
  RasterHost no longer creates HANDLE input anchors; unsupported
  HANDLE kinds fail closed. Shell fallback remains path-based only for explicit cloud/legacy
  compatibility requests and should move to a broker if RasterHost is later sandboxed further.
- The legacy path entry points remain for cloud and explicit compatibility inputs. Local
  Archive/Ebook requests must stay on the HANDLE routes. For a normal local file, the App pins once,
  performs the initial authoritative `ql_probe_file_handle` routing probe against that object, and
  transfers the same object to ParserHost/RasterHost without a second format probe. Directories,
  cloud metadata, missing `HANDLE_PROBE` capability, and a pin failure are the explicit path
  compatibility cases. ParserHost and RasterHost no longer create HANDLE input anchors; both adopt
  unsupported HANDLE requests and fail closed without consulting logical path metadata.
  The extracted archive child's bounded App anchor remains because downstream routing still needs a
  logical filename, but Rust writes that same object through a caller-provided HANDLE; ParserHost
  publishes no temporary path or Host-owned file HANDLE and the App performs no intermediate copy.

## Why Legacy Plugin Source Remains

The old `.NET Plugin.*` source is retained as reference material for behavior
parity with classic QuickLook and for reviewing old provider assumptions. It is
not the default architecture for QuickLook.Next.

The intended boundary is:

- App + native Rust own lightweight preview decisions and structured preview
  data.
- RasterHost owns D3D/shared surface production and Windows PDF/image/media
  raster integrations.
- Legacy plugin contracts and projects remain available for comparison only and
  are guarded out of the default product/publish path.
