# Lumpeek

[Project website](https://sherlockchiang.github.io/QuickLook.Next/) · [简体中文](README_CN.md)

**Select a file in Windows Explorer. Press Space. See it instantly.**

[![Latest release](https://img.shields.io/github/v/release/SherlockChiang/QuickLook.Next?display_name=tag&sort=semver)](https://github.com/SherlockChiang/QuickLook.Next/releases/latest)
![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows)
![Architecture](https://img.shields.io/badge/architecture-x64-555555)
[![Microsoft Store](https://img.shields.io/badge/Microsoft%20Store-listing-107C10?logo=microsoft)](https://apps.microsoft.com/detail/9PM0XKBFJC6R)

The Microsoft Store listing uses Microsoft's Store identity and signing. The
GitHub release channel below provides signed sideload packages and direct
downloads.

<a href="https://apps.microsoft.com/detail/9PM0XKBFJC6R?hl=en-us&amp;gl=US">
  <img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="Get Lumpeek from the Microsoft Store" />
</a>

![Lumpeek illustration showing the Space key and a file preview](website/public/hero.png)

Lumpeek is an independent Windows file previewer. Press Space on a photo, browse the filmstrip, zoom in to check focus, and inspect EXIF data and the RGB waveform in the same window. The Rust core identifies file formats and extracts metadata. Separate helper processes handle complex files, and Windows composites the image on the GPU.

Earlier builds were named QuickLook Next. The repository, package identities, and installer filenames stay the same so existing installations can update in place.

[Explore the immersive project website →](https://sherlockchiang.github.io/QuickLook.Next/)

## Get Started

1. Download `QuickLook.Next-Installer-*-win-x64.zip` from the [latest release](https://github.com/SherlockChiang/QuickLook.Next/releases/latest).
2. Extract the ZIP and run `Install.cmd` (`Install-ZH-CN.cmd` provides Chinese instructions).
3. Approve the administrator prompt, finish installation, and launch **Lumpeek** from Start.
4. Select a file in Windows Explorer and press **Space**.

The installer contains a signed MSIX and its project development certificate. Windows needs administrator approval to trust this certificate for sideloading. This is development signing rather than commercial Authenticode trust, so Windows may still warn about the installer script.

## Why Lumpeek?

- **One-key previews:** open or close the preview with `Space`, then follow Explorer selections with the arrow keys. It also works in the Open and Save dialogs of other programs.
- **Rich image viewing:** zoom to the original pixels and pan, rotate the view, compare two images side by side, put a checkerboard, white or black behind transparent images, copy or save the picture or a part of it, select and copy the text in it, inspect EXIF and color details, view waveforms, and browse neighboring images in a filmstrip.
- **Useful document views:** read PDF, Markdown, source code, virtualized CSV tables, and approximate Office layouts.
- **Structured data:** browse bounded SQLite table data in switchable sheets with sticky headers and honest partial-data labels.
- **Broad format coverage:** preview archives, media, fonts, certificates, executables, ebooks, mail, folders, and more.
- **Safer parsing:** complex parsers and raster decoders run in restricted, cancellable helper processes.
- **Clear cloud behavior:** online-only files show a download state before previewing; unsupported content is not disguised as a large file icon.
- **Windows-aware UI:** high contrast, reduced motion, keyboard navigation, and multi-monitor DPI behavior are respected.

## Shortcuts

| Action | Shortcut |
| --- | --- |
| Open or close preview | `Space`. After using playback controls, Space plays or pauses and `Esc` closes the preview |
| Close preview | `Esc` |
| Open the file in its program | `Enter`, or the Open button in the title bar |
| Copy the path of the file | `Ctrl+Shift+C` |
| Move the file to the Recycle Bin | `Delete`, after a confirmation |
| More commands: copy the file, open with another program, reveal in Explorer | The `…` button in the title bar, or right-click the preview |
| Reload current preview | `F5` |
| Enter or leave fullscreen | `F11` |
| Follow the previous or next Explorer item | Arrow keys |
| Zoom image | Mouse wheel or `+` / `-` |
| Reset image view | `Home` or `Ctrl+0` |
| Browse neighboring images | `Left` / `Right` while the image preview is focused |
| Rotate the image view | `R` / `Shift+R` |
| Change the background of a transparent image | `B`, the button in the image toolbar or the right-click menu: window color, checkerboard, white, black. The choice is remembered |
| Compare two images side by side | `C`, or the button in the image toolbar. `Left` / `Right` change the image on the right, `Esc` ends the comparison |
| Move only one of two compared images | Hold `Ctrl` while dragging or using the mouse wheel |
| Copy the image | `Ctrl+C`, or right-click the image |
| Copy a part of the image | `S` and drag, or drag with `Shift` held. `Enter`, `Ctrl+C` or a double-click copies it, `Esc` cancels |
| Save the image as shown, turned or cropped, as a new file | `Ctrl+S`, the button beside the selected part or the right-click menu. JPEG or PNG; the original is never changed |
| Copy text from an image | `T`, then drag over the text and press `Ctrl+C`. With a part of the image selected, `T` copies the text in it. Windows recognizes the text on this computer, in the languages installed in Windows |
| Seek in audio or video | `Left` / `Right` (5 s), `Shift+Left` / `Shift+Right` (30 s) |
| Play or pause, mute | `P` or click the picture. Space also works after interacting with the player. Press `M` to mute |
| Change playback speed | `[` / `]` |
| Copy the current video frame (up to 4096 px per side) | `Ctrl+C` or right-click the picture |
| Step through a video by one frame | `,` / `.` |
| Show a video in full screen | Double-click the picture or `F11`; `Esc` returns to the window |
| Move between PDF pages | `Left` / `Up` / `Page Up` and `Right` / `Down` / `Page Down` |
| Jump to a page in a multi-page PDF, Word document, or PowerPoint presentation | Click the page number or press `Ctrl+G`, type the page number and press `Enter` |
| Find text in a PDF | `Ctrl+F`, then `F3` / `Shift+F3` for the next / previous match. Select and copy text from the match excerpt |
| Copy text from a PDF | Drag over the text, double-click a word or triple-click a line, then press `Ctrl+C`. `Shift` + click extends the selection, `Ctrl+A` selects the whole document. Scanned pages have no text to select |
| Pages of a PDF as thumbnails | `P` or the grid button beside the page number, if there is more than one page. Click a page to go there |
| Table of contents of a PDF | `O` or the list button beside the page number, once the PDF has one. Click a title to go there |
| Zoom a PDF | `Ctrl` + mouse wheel, `Ctrl` + `+` / `-`, or pinch; `Ctrl+0` fits the window again |
| Move a zoomed PDF | Drag beside the text or with the middle mouse button, `Shift` + arrow keys, or `Shift` + mouse wheel sideways |

Space and Enter activate buttons reached with Tab. Hovering over a video does not change the shortcut. Switching files restores Space to closing the preview. Closing a preview hides the window; Lumpeek remains available from the system tray.

Hover over the video timeline to preview a frame without seeking. If Windows cannot extract the picture, the time is still shown.

Select multiple files in Explorer or on the desktop and press Space. Cycle through the selection with the arrows beside the file count or `Ctrl+PageUp` / `Ctrl+PageDown`. Press `Ctrl+Enter` or click the count to see all of them as thumbnails with their type, size and dimensions. PDFs show their first page and videos a frame. Use the arrow keys and `Enter` to open a file and `Esc` to come back to the grid, which keeps its scroll position. `Ctrl` + wheel or the slider changes the thumbnail size. Press `C` or click the compare button to pick two images and view them side by side; the play button starts a slideshow from the marked image. Up to 512 items are checked. A partial label indicates omissions such as virtual items or a selection over the limit. You can also drop one or more files onto an open preview window.

Drag an image that is shown whole, the file type badge in the title bar, an item in the selection grid, or a thumbnail vertically out of the filmstrip to copy the local original to another app or folder. An enlarged image is panned instead, and a horizontal drag scrolls the strip. Files from archives leave as a copy.

**Take files out of an archive** — Drag a file from the list, the thumbnails or its open preview straight into a chat or a folder. `Ctrl+C` copies the selected file, and the extract button or `Ctrl+S` saves it where you choose.

**Several at once** — In a folder or archive, click files with `Ctrl` or `Shift` held, or press `Ctrl+A`, to select them without opening them. Then drag them out together, press `Ctrl+C` to copy them, or in an archive press `Ctrl+S` to extract them into a folder. Folders in an archive come with everything in them, existing files are never replaced, and `Esc` stops the extraction. A plain click opens one item as before. Extraction works for unencrypted files up to 64 MiB in supported local archives. Files from a downloaded archive keep the Windows mark for files from the internet.

Use the title bar’s `…` menu or right-click the preview to open Windows Share for the current item or the complete local selection. While you drag a file upwards, a tray also appears at the top of the preview: let go there to share the file.

**Full-screen slideshow** — Select at least two local images, preview one of them and click Play beside the file count. Playback loops from the current image, skipping other file types and online-only images. Press Space to pause or resume, use Left and Right to change slides, and press Esc or F11 to return to the current image in the preview window. Move the pointer to show the controls and click the interval to cycle between 3, 5 (default) and 10 seconds.

**Folders and archives** — Click a folder or archive in the path to jump back to it. Use the controls beside the filter to switch between list and thumbnail views or sort either view by name, date modified, type or size. Click Back or press `Alt+Left` to restore the previous filter, sort, selection and scroll position. `Backspace` also works outside text fields. Left and Right cycle through images in the filtered, sorted directory. Use `Ctrl+PageUp` / `Ctrl+PageDown` to browse all file types in that order, skipping folders and encrypted entries. After going back, press `Alt+Right` or click Forward to revisit the child. Thumbnails cover images, the first page of PDFs and, in folders, video frames. For supported local archives, they are generated on demand for unencrypted images and PDFs of up to 8 MiB. Other entries keep their type icons.

## Supported Content

| Category | Preview experience |
| --- | --- |
| Images | JPEG, PNG, APNG, GIF, WebP, BMP, and TIFF; system-codec fallback for formats such as HEIC and AVIF; the embedded preview of camera RAW files (CR2, CR3, NEF, ARW, DNG, RAF, ORF, RW2, PEF) |
| PDF and Office | Zoomable PDF pages of any size with selectable text and table of contents, and approximate DOCX, XLSX, and PPTX previews |
| Text and data | Plain text, source code, configuration files, Markdown, CSV, TSV, and SQLite table sheets |
| Archives and packages | Bounded listings, metadata summaries, package icons, and safe nested-entry previews for supported containers |
| Audio and video | Formats supported by Windows Media Foundation, including AVCHD camera recordings (MTS, M2TS), with length, frame rate and codecs; audio shows a waveform that runs along with playback, click or drag it to seek |
| Specialist formats | Letter samples of fonts, a summary card for EXE and DLL files, and metadata of certificates, ELF, minidumps, Torrent, mail, ebooks, CHM, and disk images |
| Folders | Bounded directory listings with safe, prioritized thumbnail loading |

Some formats depend on optional Windows codecs. Office previews do not run Microsoft Office, macros, formula recalculation, embedded scripts, or a browser engine, so exact layout fidelity varies with document complexity.
Legacy binary Office files (`.doc`, `.xls`, and `.ppt`) show file information. For a content preview, save them as `.docx`, `.xlsx`, or `.pptx`.

## Cloud Files

Lumpeek distinguishes already-downloaded cloud files from online-only placeholders:

- Hydrated OneDrive and other cloud files receive the same full preview as local files.
- Online-only files first show a visible download state.
- After hydration, Lumpeek probes the real content and opens the correct preview.
- Downloads are cancellable and time out instead of leaving a hidden background read running.
- If availability cannot be verified safely, non-image formats stay in a metadata view instead of falling back to a Shell icon.

## Verify a Download

Each release includes a SHA-256 file next to the Installer ZIP:

```powershell
$zip = Get-Item .\QuickLook.Next-Installer-*-win-x64.zip
Get-FileHash $zip.FullName -Algorithm SHA256
Get-Content "$($zip.FullName).sha256"
```

Continue only when the hashes match and both files came from this repository's Releases page.

## Requirements

- Windows 10 version 1809 or later, or Windows 11.
- x64 processor.
- Windows File Explorer for global Space-key integration.
- A GPU and driver supported by the Windows composition stack.

The package includes the required Windows App SDK runtime components. Optional image and media formats may still require codecs from Windows or the Microsoft Store.

## Troubleshooting

### Space does nothing

- Confirm Lumpeek is running and its tray icon is present.
- Bring Windows Explorer to the foreground and select a file.
- Finish renaming files or typing in an Explorer text field; Lumpeek intentionally leaves Space alone there.
- In an Open or Save dialog, click a file in the list first: while you type the file name, Space is a space. Lumpeek cannot tell where files are in search results, Home, libraries and old-style or custom dialogs, so it does nothing there.
- Exit other preview tools that may also be listening for Space.

### A preview shows metadata or a partial result

- The file may still be downloading from cloud storage.
- Windows may not have the optional codec required by the format.
- A parser may have reached a documented size, row, page, or time limit.
- SQLite previews sample bounded rows and mark incomplete sheets as partial.

### Report a problem

[Open an issue](https://github.com/SherlockChiang/QuickLook.Next/issues) with your Windows and Lumpeek versions, file type and approximate size, expected and actual behavior, reproduction steps, and relevant logs. Do not upload private sample files. See [`CONTRIBUTING.md`](CONTRIBUTING.md) for the current contribution status and maintainer engineering process.

<details>
<summary><strong>Build from source</strong></summary>

You need Windows x64 with the Desktop C++/MSVC toolchain, the .NET SDK selected by [`global.json`](global.json), and the Rust MSVC toolchain selected by [`rust-toolchain.toml`](rust-toolchain.toml).

```powershell
.\build.ps1                       # Sync VERSION and make a Release build
.\build.ps1 0.3.1                 # Set/sync a version, then build
.\build.ps1 -Bump Patch -Test     # Increment the patch version and run all tests
.\build.ps1 -Bump Patch -Package  # Bump, test, and create local installer artifacts
.\build.ps1 -NoRestore            # Fast repeat after dependencies are restored
.\build.ps1 -Bump Patch -Install  # Test, sign, and update the current-user MSIX
```

`VERSION` is authoritative. The build entry synchronizes it with the native crate manifest and
lock file before compiling, and prints the resulting App executable path. It creates local binaries
only by default. The explicit `-Install` path enables all tests, requires the initialized fixed
certificate in `.signing/`, stops the running App, and updates the current user's package. Repeated
`-Package` runs the same test, signing, and packaging path without installing or stopping the App.
`VERSION` always contains a three-part semantic version such as `0.3.1`; a local MSIX uses a
four-part version such as `0.3.1.1`. Repeated packages of the same semantic version receive
increasing MSIX revisions (`X.Y.Z.N`) without changing `VERSION`. Revisions are ordered by channel:
local builds use `1..32767`, beta packages use
`32768..65534`, and the stable package uses `65535`. A later beta or stable package can therefore
upgrade a same-base local build; after installing a beta or stable package, bump the patch version
before installing another local build. `tools/release.ps1` remains the authoritative formal signing
and packaging entry point; release artifacts are written to `artifacts/`.

</details>

<details>
<summary><strong>Architecture and releases</strong></summary>

- `QuickLook.Next.App`: WinUI 3 shell, presenters, input, and process supervision.
- `quicklook_next_native`: Rust probing, Explorer integration, parsers, thumbnails, and image decoding.
- `QuickLook.Next.ParserHost`: isolated structured parsing for archives, Office files, ebooks, executables, and related formats.
- `QuickLook.Next.RasterHost`: isolated image, PDF, and system-codec rendering through shared GPU surfaces.
- App/host IPC uses authenticated current-user-only named pipes with cancellation and stale-result guards.

Pull requests run CI; contribution and verification requirements are defined in [`CONTRIBUTING.md`](CONTRIBUTING.md). A tested commit whose subject starts with `release:` runs the stable packaging workflow. Published assets include signed packages, checksums, release metadata, update metadata, build manifests, and an SBOM.

See [`AGENTS.md`](AGENTS.md), the [`architecture decision records`](docs/adr/README.md), and
[`docs/review-readiness.md`](docs/review-readiness.md) for engineering boundaries and verification details.

</details>

## Security

Do not file a public issue for an undisclosed vulnerability. Follow [`SECURITY.md`](SECURITY.md) for private reporting and sensitive-sample handling.

## License

Lumpeek's original source code and assets are available under the [MIT License](LICENSE).
Bundled third-party components remain subject to their respective licenses and notices.
