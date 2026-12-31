# Handle-based preview inputs

## Goal

Remove path re-resolution from untrusted preview processing. The App opens the selected file once,
pins that file object with a read-only handle, and duplicates only that handle into the selected host.
Renaming, deleting, replacing, or redirecting the original path must not change the bytes parsed by a
request that is already in progress.

## Current boundary

- Animation frame packets and ParserHost hero rasters are returned in host-owned, unnamed
  page-file-backed sections. The App duplicates each remote section with `SECTION_MAP_READ`, maps
  only the claimed bounded packet length, validates the packet header, dimensions, and exact layout,
  then acknowledges the transfer. These handoffs publish no path and perform no temporary-file
  write; an already-mapped App view remains valid after the Host releases its owner.
- Local ParserHost and RasterHost previews normally enter through `PreviewOpenHandle`. Database
  previews use the dedicated `PreviewOpenSqliteHandles` message so an SQLite main file and its
  optional WAL/SHM companions have explicit, independently owned slots.
- ParserHost text previews (plain text, Markdown, CSV, and TSV), executable metadata, torrent
  listings, archive listings, Office previews, ebook previews, and package previews pass the received file handle directly to the
  Rust ABI. They do not create a `parser-input` anchor or reopen the logical path.
- ParserHost establishes and authenticates its pipe before loading the native ABI. The App grants
  cold start/ready negotiation a 15-second budget and considers a generation reusable only after
  `ParserReady`, so idle prewarm cannot race a real preview into the five-second per-request budget.
  The restricted-host smoke writes valid JSON to a physical `.bin`, supplies a nonexistent logical
  `.json`, and requires exact text plus `json` language output.
- A normal ebook preview is stateless and releases its adopted input after the bounded call. A
  successfully published local archive listing instead retains its source handle under the parent
  preview request ID, because an item click may need to extract an entry from that exact file
  object. This also applies when an EPUB with no usable OPF is presented as an archive listing from
   its already-open ZIP reader. Only ZIP-compatible listings advertise entry preview; TAR/TGZ/GZip
   listings remain browse-only. The retained owner is released on `PreviewClose`, failure,
   replacement, or host disconnect.
- ParserHost database previews also pass their received handles directly to Rust without creating a
  `parser-input` anchor. The App is the only component allowed to derive and open `main-wal` and
  `main-shm`; neither ParserHost nor Rust resolves companion paths from `LogicalPath`.
- A successfully published local package preview retains its source under the parent preview ID.
  Package icon Hero extraction acquires an independent lease and calls the package icon HANDLE ABI.
  Supplied parent IDs fail closed when stale, closed, or of the wrong kind; only parentless
  compatibility requests may use the path export. Package and Office Hero raster packets are
  written directly by Rust into a bounded ParserHost-owned anonymous section. ParserHost retains
  the section until `HeroRasterExtractClose`, failed publication, replacement, or disconnect; the
  App duplicates only read access and copies only the validated BGRA payload into its final image.
- New Rust Office layouts publish normalized `imageRef` plus `imageByteLength` metadata and do not
  embed `imageBase64` in the 4 MiB control message. ParserHost binds the exact published ref/length
  whitelist to the retained Office parent. `OfficeImageOpen` acquires an independent read-only
  lease and calls `ql_extract_office_layout_image_handle`; a stale or wrong-kind parent, an
  unpublished ref, or a ref outside `word/media`, `ppt/media`, or `xl/media` fails closed. Rust
  writes the checked `[width, height, premultiplied BGRA]` packet directly into a bounded anonymous
  section. The App captures the request Host generation, duplicates only `SECTION_MAP_READ`, maps
  the exact claimed packet length, and always sends `OfficeImageClose`. ParserHost releases child
  sections and leases on close, parent replacement/close, failed publication, or disconnect; no
  Office-image temporary directory exists. The Presenter starts these requests only when a page is
  materialized, deduplicates them by ref, allows at most two decodes concurrently, releases the
  pictures of pages that scrolled away, cancels stale sessions, and uploads validated BGRA to `WriteableBitmap`. The C# contract keeps
  `ImageBase64` only as a one-version compatibility fallback for older native JSON.
- Word and PowerPoint previews send their first pages with `PreviewReady` and the others on request.
  `OfficePagesOpen` names the retained Office parent and a page range, never a path. ParserHost
  acquires an independent read-only lease and calls `ql_preview_office_pages_handle`; the pictures of
  those pages join the parent's whitelist before `OfficePagesReady` is sent. A stale parent, a parent
  that already sent every page, or a range outside the limits fails closed. `OfficePagesClose` and the
  end of the parent cancel the layout and release its lease. A Word document stays parsed until its
  parent ends, see [Pages on request](#pages-on-request).
- Local certificate previews read at most 1 MiB from offset zero of the transferred HANDLE with
  `RandomAccess.ReadAsync`, then parse one DER/PEM certificate with the .NET span loader. They are
  stateless and release the input after publication without creating a `parser-input` anchor.
  PKCS#7 `.p7b`/`.p7c` bundles return a stable unsupported status; certificate parsing itself is
  synchronous and is contained by the ParserHost timeout rather than cooperative cancellation.
- RasterHost local image previews retain the received file object by parent request ID and acquire an
   independent read-only lease for `ql_decode_image_handle`; they do not create a `raster-inputs`
  anchor. Rust validates the logical basename and actual format, bounds SVG input to 16 MiB, disables
   external SVG image resolution, and returns a bounded premultiplied BGRA packet. Decode failure is
   terminal and cannot fall back through the logical path. The owner is released on close, failure,
   replacement, or disconnect while an already-acquired lease remains independently valid. SVG
   cancellation is observed between decode stages; `usvg` parsing and `resvg` rendering are not
   cooperatively interruptible, so these bounds do not provide a hard CPU-time cutoff.
- While a local image or PDF is shown, the App keeps an owner of its file object
  (`RasterActivePreview`), for a PDF with delete sharing like the host itself. If RasterHost ends and
  is started again, the App duplicates that object into the new host with `PreviewOpenHandle` under
  the same request ID. For an image it sets `RetainOnly`: the host retains the source, decodes
  nothing and sends no reply, so sharpening, HDR refresh and copying work again. A PDF is opened
  again; the App holds page requests back until `PreviewReady` or `PreviewError`, ends a host that
  sends neither within 5 s, and ignores the repeated page sizes. What was on screen stays, and only
  requests that the lost host left unanswered are made again. The logical path is never reopened.
  This happens only after the first `PreviewReady` and once per preview, because the file itself may
  be what ended the host. A PDF page that timed out is given up and does not count, up to eight times
  per preview: the other pages go on in a new host. After a second loss, images stay as they are and
  PDF pages report a failure until the file is opened again. Compatibility opens by path are not
  handed over.
- GIF, animated WebP, and APNG follow-ups resolve the parent preview ID to that retained source,
  acquire a separate animation lease, and call the capability-gated
  `ql_decode_animation_frames_handle`. The legacy `ql_decode_gif_frames_handle` export and bit 10
  remain available for ABI-compatible GIF fallback. Closing or replacing the parent prevents
  new leases while a decode that already acquired one remains valid. Rust writes the bounded frame
  packet directly into a RasterHost-owned anonymous section. The App maps one read-only duplicate,
  validates the exact packet once, retains that mapping for the playback lifetime, and writes each
  frame span directly into the fixed WinRT pixel buffer without creating per-frame managed arrays.
  Frame reads, waveform scans, and unmapping share one lifetime gate. RasterHost retains its owner
  until `PreviewAnimationFramesClose`, failed publication, replacement, or disconnect; the App
  mapping remains independently valid after that close, and no `raster-animation` temporary path
  exists. The Rust file probe publishes tri-state `isAnimated`
  metadata:
  `true` and `false` are authoritative, while `null` lets older native binaries or probe-budget
  exhaustion conservatively reach the decoder. Animation follow-ups have a separate 20-second
  timeout; a timeout closes only the follow-up and leaves the already-published static preview alive.
- Local system-codec images create a WinRT random-access stream over an independently reopened lease
  of the retained source HANDLE. PNG/JPEG/BMP/TIFF/WebP may fall back to Rust decoding through the
  same retained object; AVIF/HEIC/JXL and Adobe-marker JPEG remain system-codec-only. These requests
  do not create a `raster-inputs` anchor and cannot fall back to a Shell/path provider. Local PDF
  sessions similarly call `PdfDocument.LoadFromStreamAsync` over an independently reopened HANDLE
  stream and retain that stream until page operations drain on close. Their page-cache identity comes
  from the disk-file volume/index, exact length, last-write time, and change time rather than the
  logical path.
  RasterHost no longer materializes any HANDLE input under `raster-inputs`; unsupported HANDLE kinds
  fail closed after adoption. Shell thumbnails remain available only to explicit path-based
  cloud/legacy compatibility requests and never receive a path derived from a HANDLE request.
  Replacing the original path after local handoff cannot change the rendered bytes.
- RasterHost may publish a `PreviewImageThumbnail` after the image surface and readiness. This
  at-most-96x96 BGRA sidecar samples the already-decoded SDR pixels without opening a path or
  decoding another input. The control channel carries at most 36 KiB of thumbnail pixels;
  full preview pixels still use shared surfaces. Publication checks cancellation and the active
  request under the surface gate. The App validates dimensions and exact byte length, rejects
  stale request IDs, and retains only the active request's fallback until reset. It never inserts
  those pixels into a cache keyed by a later path snapshot.
- The filmstrip asks the Shell cache first and never lets the Shell generate a thumbnail inside the
  App. For local files that Explorer has not drawn yet, the App sends `PreviewNeighborThumbnail`,
  nearest first and one at a time, for at most 20 images on each side. The HANDLE rules, the 64 MiB
  input limit and the Windows-only decoder are those of a prefetch below. RasterHost answers with
  one `PreviewNeighborThumbnailReady` holding at most 96x96 BGRA pixels or nothing, uses one slot of
  its own, stops after 4 s or when another image is opened, and keeps no pixels. The App caches the
  result under the file's path, time and length, and does not send a failed file again until it
  changes. Cloud placeholders are never hydrated. Files without a result keep the placeholder.
- The grid of a selection and the thumbnail view of a listing use the same message with an `Edge` of
  256, for the tiles in view and one at a time together with the filmstrip. Only these grids start
  RasterHost for it. `Edge` accepts 0 and 16 to 256, and 96 if it is missing. A reply then holds at
  most 256x256 BGRA pixels, which are 256 KiB, and for an image also its full size. With 0 the host
  reads only that size from the header, because Windows already had a picture. A PDF is accepted here
  but not as a prefetch: the host opens the HANDLE for this one request, draws the first page and
  closes the document. The App checks the pixels and the size, and keeps at most 128 tiles. Frames of
  videos come from the App's own `VideoFrameReader`, as in the timeline. Inside archives, images and
  PDFs of up to 8 MiB are extracted for a tile and deleted again; videos keep their symbol there.
- While the list of pages of a PDF is open, the App sends `PreviewPageThumbnailOpen` for the pages in
  and near its visible part, one at a time and those in view first. It names the open document by its
  request ID and transfers no HANDLE. RasterHost waits until no page of the preview is due, draws at
  most 640 pixels on each edge without touching the page caches, and answers with
  `PreviewImagePixelsReady`, whose anonymous section lives until `PreviewImagePixelsClose`. The App
  checks the size against the frame it asked for and keeps at most 96 pictures besides those in the
  list. A page that cannot be drawn stays blank and is not asked for again. A page that takes more
  than 12 s ends the host and counts as a page given up, so the document is handed to the next host.
  PDFs that come from the cloud have no such list, because they cannot be handed over.
- After an image is shown, the App may send `PreviewImagePrefetch` for its two neighbors, one at a
  time. The App opens each neighbor read-only with delete sharing, probes that HANDLE, and
  duplicates it into the host; cloud placeholders and animated images are skipped. RasterHost
  adopts the HANDLE before validating the message and always answers with one
  `PreviewImagePrefetchReady`. A prefetch never creates a session, surface, or `PreviewError`. It
  uses only the Windows decoder, accepts inputs up to 64 MiB, and has one slot of its own that an
  abandoned decode keeps until it returns. It stops after 2 s, when a newer prefetch arrives, or
  when another image is opened. RasterHost keeps at most four decoded images and 96 MiB, including
  the current image, until eviction or idle trim. An entry holds pixels, not a HANDLE, and matches
  only the HANDLE-derived identity above plus logical name, target box, and HDR choice. A normal
  open still pins and sends its own HANDLE; without a match it decodes that HANDLE as before. A
  prefetch timeout does not recycle the host, and the App does not send a failed path again in
  that session.
- For an audio file the App sends `PreviewAudioWaveformOpen`, which starts RasterHost if needed. The
  player opens the file by itself and never waits for the answer. The HANDLE is opened with delete
  sharing and adopted before validation; cloud placeholders are skipped. RasterHost decodes with the
  Windows Media Foundation codecs, which it loads only then because the N editions of Windows lack
  them. The answer covers 10 s before and 20 s after the requested start, with 40 loudness bytes per
  second. While playback goes on, `PreviewAudioWaveformContinue` asks the same decoder for the next
  20 s. Every seek of the player sends a new open with the same start: Windows only estimates
  positions in some MP3 and FLAC files, and only a decoder that starts where the player did makes
  the same error. RasterHost keeps one such file open until its end, `PreviewAudioWaveformClose`, or
  another preview. A request stops after 10 s or when a newer one arrives, and always gets one
  `PreviewAudioWaveformReady` with at most 2048 bytes or nothing. Decoded sound never leaves the
  host.
- Optional image metadata is a separate parent-bound child request. RasterHost immediately acquires
  an independent metadata lease from the retained local image and calls capability bit 19
  `ql_preview_image_metadata_handle`; the logical basename is only a format hint and is never
  resolved as a path. The Rust reader is cancellable, reads bounded prefixes, and returns at most
  1 MiB of typed JSON. In parallel, RasterHost may supplement missing fields through the fixed
  System32 `PhotoMetadataHandler.dll` using `IInitializeWithStream`/`IPropertyStore`, and through a
  WIC `BitmapDecoder` over another independently reopened HANDLE stream. The Property Handler
  receives a bounded read-only COM stream; the basename only validates an image extension and is
  never opened. Direct `LoadLibraryEx(..., LOAD_LIBRARY_SEARCH_SYSTEM32)` plus
  `DllGetClassObject` avoids per-user COM registration and path-initialized activation. Field
  precedence is Rust native, then the Property Handler, then WIC. All three optional readers run
  under the 1.5-second metadata budget; a Property Handler call that cannot drain within 250 ms
  fail-stops only RasterHost. The first surface and `PreviewReady` do not wait for this sidecar. An
  accepted child may finish after its parent closes because it owns an independent reopened HANDLE,
  while child close and pipe teardown cancel and drain it. App-process `StorageFile.Properties`,
  `IInitializeWithFile`, parsing-name Property Stores, and logical-path fallback remain forbidden.
- Local archive entry extraction sends an optional parent preview request ID. ParserHost resolves
  that ID to the retained archive source handle before considering the legacy path fallback, and the
  Rust archive-entry HANDLE ABI reopens the same file object. Before sending the request, the App
  creates the final zero-length child anchor and duplicates its writable HANDLE into ParserHost.
  Rust streams at most 64 MiB directly into that caller-owned object; ParserHost closes every
  writable duplicate before replying, and the App transitions its original HANDLE to a strict
  read-only anchor without a second file copy. ParserHost creates no archive-entry temp file or
  writable extraction root.
- Cloud fail-closed compatibility inputs remain path-based and recycle the host when canceled while
  opening.
- ParserHost no longer materializes any `PreviewOpenHandle` input under `parser-input`; that writable
  directory is no longer created. Certificate inputs use the bounded managed HANDLE reader, SQLite
  uses its dedicated multi-HANDLE message, and every other supported local ParserHost kind uses the
  Rust HANDLE ABI. Unsupported HANDLE kinds fail closed after adoption without consulting the
  logical path. Explicit cloud/legacy `PreviewOpen` requests remain path-based compatibility inputs.
- For a normal local file, the App pins once before routing and uses `ql_probe_file_handle` as the
  single authoritative probe. ParserHost/RasterHost then receive that same pinned file object; there
  is no earlier path probe or second post-routing format probe. Directories and cloud metadata remain
  path-shaped by design. A native build without `HANDLE_PROBE`, or a local object that cannot be
  pinned, uses the logged legacy compatibility path. A HANDLE-probe failure after pinning fails
  closed. The HANDLE probe reads from an independent reopened file position and uses the logical
  basename only for extension routing. `PreviewOpenHandle` still carries path-shaped `LogicalPath`
  and `FileProbe.Path` metadata, but neither string provides file authority.

## Target protocol invariants

The final boundary uses handle-backed open messages whose numeric handles are valid in the receiving
host process:

```text
PreviewOpenHandle
  RequestId
  SourceHandle
  SourceLength
  LogicalPath
  FileProbe
  TargetWidth
  TargetHeight

PreviewOpenSqliteHandles
  RequestId
  MainHandle
  MainLength
  WalHandle
  WalLength
  ShmHandle
  ShmLength
  LogicalPath
  FileProbe

ArchiveEntryExtract
  RequestId
  ArchivePath
  EntryPath
  OutputHandle
  OutputCapacity
  ParentPreviewRequestId

PreviewImageMetadataOpen
  RequestId
  PreviewRequestId

PreviewImageMetadataReady
  RequestId
  PreviewRequestId
  ImageMetadata

PreviewImageMetadataClose
  RequestId
```

The App must:

1. Open the source with `GENERIC_READ` and the minimum required sharing flags. Local preview pins,
   including SQLite main/WAL/SHM pins, use `FILE_SHARE_READ` only. An existing companion that cannot
   be pinned is an error; only file-not-found/path-not-found means that optional companion is absent.
2. Probe metadata from that same file object, not by reopening the path.
3. Duplicate the read-only handle into the authenticated destination host.
4. Send the host-local handle, bounded metadata, and a logical filename used for extension routing
   and UI. Any path-shaped compatibility field is untrusted metadata, never file authority.
5. Dispose its source handle after duplication; the receiving host owns the duplicated object.
6. For an actual SQLite main file, and only in the App, try the exact sibling names formed by
   appending `-wal` and `-shm`. Do not derive companions when the selected input is itself a WAL/SHM
   file. A missing optional slot is encoded only as `(handle, length) == (0, 0)`; a nonzero handle
   with zero length is a present, empty file.
7. For an archive child, create a new zero-length output object under the App-owned anchor root,
   duplicate its writable HANDLE into ParserHost, and recycle ParserHost if delivery fails after
   duplication. Do not accept a Host path or Host-owned file HANDLE in the success response.

The host must:

1. Adopt every transferred handle immediately into an owning `SafeFileHandle`, before validating
   the request ID, probe, kind, lengths, cancellation state, or duplicate-request state. For
   `PreviewOpenSqliteHandles`, adoption covers main, WAL, and SHM slots as one ownership transfer.
2. Reject zero, invalid, non-disk, or structurally unexpected inputs. The App must only duplicate
   handles it opened read-only.
3. Derive length from the handle and compare it with the bounded probe metadata.
4. Never recover or trust a source path from the logical filename.
5. Dispose stateless preview handles on success, error, cancellation, timeout, disconnect, and stale
   request rejection. A published interactive archive listing is the deliberate exception: retain
   its owning source handle by request ID until `PreviewClose`, replacement, failure, or disconnect,
   and never expose that handle or a host-local source path to the App.
6. Recycle the host if a multi-handle duplication or control-channel send fails after any remote
   handle has been created. Process teardown is the reliable rollback for a partially transferred
   SQLite snapshot.
7. Adopt an archive output HANDLE before validating its message, require an initial length of zero
   and capacity no greater than 64 MiB, close all writable duplicates before the success response,
   and return only the exact written length and logical entry name.

For a normal local file, steps 1–5 are one identity-preserving sequence: the initial routing probe is
step 2, and the same pinned object continues into ParserHost/RasterHost. Directory routing, cloud
metadata, a missing `HANDLE_PROBE` capability, or a pin failure are explicit legacy path
compatibility cases. The HANDLE handoff accepts only the kind and exact length verified from the
pinned file object.

## Native ABI 3 HANDLE contract

ABI 2 introduced `ql_capabilities`; ABI 3 retains those assignments and adds optional data-plane
capabilities. Their stable assignments are:

```text
bit 0  HANDLE_TEXT
bit 1  HANDLE_EXECUTABLE
bit 2  HANDLE_TORRENT
bit 3  HANDLE_SQLITE_SNAPSHOT
bit 4  HANDLE_ARCHIVE
bit 5  HANDLE_OFFICE
bit 6  HANDLE_EBOOK
bit 7  HANDLE_ARCHIVE_ENTRY
bit 8  HANDLE_STATIC_IMAGE (ICO)
bit 9  HANDLE_SVG
bit 10 HANDLE_GIF (static and animation)
bit 11 HANDLE_PACKAGE
bit 12 HANDLE_PACKAGE_ICON
bit 13 HANDLE_PROBE
bit 14 HANDLE_RASTER_IMAGE (PNG/JPEG/BMP/TIFF/WebP native fallback; system codecs use the same HANDLE)
bit 15 HANDLE_ANIMATION (GIF/WebP/APNG animation packets; additive and optional for ABI 3 consumers)
bit 16 HANDLE_OFFICE_LAYOUT_IMAGE (parent-bound Office imageRef decode)
bit 17 HANDLE_IMAGE_WAVEFORM (static raster packet with Rust-generated RGB density)
bit 18 HANDLE_ARCHIVE_ENTRY_OUTPUT (caller-owned bounded archive-entry output object)
bit 19 HANDLE_IMAGE_METADATA (optional parent-bound Rust metadata sidecar)
bit 20 DIRECT_GIF_ANIMATION_OUTPUT (optional exact-size callback output; stable GIF exports remain fallback)
bit 21 HANDLE_MAIL (bounded RFC 5322/EML and seek-based Outlook MSG metadata)
bit 22 HANDLE_PDF_TEXT (lazy bounded page-mapped text for PDF search and copy)
bit 23 HANDLE_OFFICE_PAGES (parent-bound further pages of a Word or PowerPoint preview)
bit 24 HANDLE_PDF_DOCUMENT (an open PDF for its table of contents and the places of its text)
bit 25 HANDLE_FONT (facts about a font and a picture of its letters)
```

The cross-language ABI inventory has one reviewed source of truth:
`native/abi-contract.json` (schema v2; native ABI remains version 3). Run
`tools/generate-native-abi.ps1` after changing the version, capabilities, statuses,
export signature or callback types. It regenerates
`native/quicklook_next_native/src/abi_generated.rs` and
`src/QuickLook.Next.Core/NativeAbi.Generated.cs`, plus production-compiled Rust
function-pointer checks in `abi_signatures_generated.rs`. Do not edit these files by hand.
The checks cover all 73 project exports, three nullable callback types and exact
constant-evaluated version/capability values. Discovery also has a runtime test.
`tools/generate-native-abi.ps1 -Check` performs an exact-content comparison, and the architecture
guard runs malformed-schema/compiler fixtures and inspects the already built win-x64 DLL's
PE export table without loading it. The DLL's 19 incidental qcms 0.3.0 symbols
have a separate exact-name/locked-version inventory; they are not supported
QuickLook ABI calls. Missing/extra names, forwarders, unnamed exports, ordinal
aliases and non-executable export RVAs fail this check.
Managed aggregate capability groups, resource limits, validation methods, and native P/Invoke
declarations remain handwritten. PE names cannot validate signature or marshalling.
The schema's seven managed owners list the exact 72 imports and eight callback
definitions in four Release assemblies. `tools/test-managed-native-abi.ps1`
decodes compiled metadata without loading the assemblies/dependencies, checking
fixed-arity exact-name Cdecl binding, PreserveSig, native-sized integer types, scalar Out
slots, explicit byte-array input/In-Out directions and one-byte bool callbacks.
Output In-Out also preserves initialized bytes if marshalling copies instead of
pinning. SafeFileHandle remains an accepted HANDLE representation with CLR lifetime
protection. Raw callback parameters have eight explicit positions tied to typed
delegate metadata; neither this mapping nor metadata proves their actual address,
rooting, aliasing or no-unwind behavior. Existing lifecycle/ownership and packet
tests remain required. Compiler-built metadata fixtures exercise incompatible
declarations without ever invoking their imports. The shared `ffi::common` and
`ffi::raster_packet` helpers also have executable canary/status/panic probes and
compiled mutation checks; their old test-name and line-budget guards were
removed. Wider guard replacement remains `O26-06c`.

The corresponding implemented entry points share the validated/reopened HANDLE adapter: `ql_preview_text_handle`,
`ql_preview_executable_handle`, `ql_preview_torrent_handle`, `ql_preview_mail_handle`, `ql_preview_sqlite_handles`,
`ql_preview_archive_handle`, `ql_preview_office_handle`, `ql_preview_office_pages_handle`,
`ql_extract_office_image_handle`,
`ql_extract_office_layout_image_handle`, `ql_preview_ebook_handle`,
`ql_extract_archive_entry_to_output_handle`, `ql_decode_image_handle` for capability-gated raster
packets, `ql_decode_image_with_waveform_handle` for single-pass RGB density, and
`ql_decode_animation_frames_handle` for GIF/WebP/APNG animation packets, plus
`ql_preview_image_metadata_handle` for the optional retained-image metadata child.
`ql_extract_pdf_text_handle` is a lazy ParserHost follow-up over an App-retained reopen of the
same pinned PDF object. Rust caps input at 128 MiB, object count at 250,000, extraction at 2,048
pages, per-page decompression at 8 MiB, per-page text at 64 KiB, and aggregate text at 1 MiB.
It uses `lopdf 0.47` with default features disabled: the crate is MIT licensed, actively
maintained, adds no native runtime, and provides the decompression-limited object parser
needed to avoid an ad-hoc one; the text of the pages is read by `preview::pdf_text`. Brotli streams
use the same decompressed output limits.
The tradeoff is additional Rust code size and transient
ParserHost memory only after a user invokes PDF search or copy; the raster first-page path is
unchanged.
`ql_open_pdf_document_handle` parses the same file once more for selecting text and the table of
contents, from a second App-retained reopen of the pinned object. It returns an ID, and
`ql_pdf_document_info`, `ql_pdf_document_pages` and `ql_close_pdf_document` take that ID instead of a
HANDLE, which ParserHost closes as soon as the document is parsed. At most three documents are open,
each with at most 64 MiB of unpacked streams, and one answer holds at most 8 pages and 256 KiB of text.
The App lets ParserHost hold one parsed PDF at a time
([PDF text and table of contents](pdf-text-and-outline.md)).
`ql_preview_font_handle` reads at most 128 MiB of a font. `ql_render_font_sample_handle` draws letters
of a complete one as a premultiplied BGRA packet, at most 1,920 pixels wide. ParserHost keeps the font's
HANDLE for that single follow-up, `HeroRasterExtract` of the kind `font`, which needs the parent request
and never falls back to a path. Only characters that the font covers are drawn, with no other font, no
image, and no link. `skrifa` reads the names, characters, and axes. `resvg` already linked it for text in
SVG files, so the binary gains no new crate.
`ql_extract_archive_entry_handle` remains as an ABI-compatible legacy temp-path export but is not
used by ParserHost.
`ql_decode_gif_frames_handle` and `ql_decode_gif_frames_sized_cancelable` remain the stable GIF
entry points. Capability bit 20 permits RasterHost to use the additive exact-size direct-output
variants; an ABI 3 library without that bit stays on the stable entry points.
Package parsing and retained Hero extraction use `ql_preview_package_handle` and
`ql_extract_package_icon_handle`. The authoritative local routing probe uses
`ql_probe_file_handle` against the same pinned object later handed to the Host.
Plain text, Markdown, CSV, and TSV share one Reader parser; executable parsing reads a cancellable
4 MiB prefix and, where they lie behind it, at most 1 MiB of the resource tree, 64 KiB of the version
and 256 KiB of the certificate table; torrent parsing performs an exact, cancellable read capped at 16 MiB before
the existing bounded bencode parser runs. Mail, archive, and ebook routes use bounded, cancellable
`Read + Seek` pipelines. ParserHost requires bit 21 before advertising local mail support, so an
older ABI 3 DLL cannot reach a missing mail entry point.

IPC ownership transfer and Rust FFI borrowing are two separate boundaries:

- App-to-Host `DuplicateHandle` creates a new process-local HANDLE. The receiving Host adopts that
  duplicate immediately into an owning `SafeFileHandle` and closes it on every terminal path. The
  App may close its original source HANDLE after duplication; for archive output it deliberately
  retains its original writer while ParserHost owns only the transferred duplicate.
- Host-to-Rust calls do not transfer ownership. ParserHost/RasterHost keeps its owning
  `SafeFileHandle` valid for the complete call, Rust treats the raw input or output value as
  borrowed, and Rust closes only the independent HANDLE returned by `ReOpenFile`. The Host remains
  responsible for closing the HANDLE it adopted from IPC.

The contract is:

1. The caller owns the source handle and must keep it valid for the complete FFI call.
2. Rust validates the raw value with `GetFileType == FILE_TYPE_DISK` and `GetFileSizeEx` before
   constructing any Rust handle type with a valid-handle precondition.
3. The exact length must match `expected_length`.
4. Rust uses `ReOpenFile(GENERIC_READ, FILE_SHARE_READ)` to obtain an owned handle with an independent
   file position. Rust closes only that reopened handle and never changes or closes the caller's
   handle.
5. `logical_name` is reduced to a non-empty basename, is limited to 1,020 UTF-8 bytes, and is used
   only for title and format routing. It is never opened as a path.
6. Buffer-returning calls require a writable `out_required`, initialize it to zero, and set it to
   the exact byte count once the result size is known. A null output buffer with zero capacity is a
   valid size query; insufficient capacity returns `BUFFER_TOO_SMALL` with that exact count. A null
   buffer paired with nonzero capacity is `INVALID_ARGUMENT`.
7. Streaming archive output instead requires writable `out_written`, which is initialized to zero
   and receives the exact length only on `OK`. Source and output HANDLE values must differ. The
   output must be a zero-length writable disk file, its capacity must satisfy
   `0 < output_capacity <= 64 MiB`, and the caller must lend it exclusively during extraction.
   Rust duplicates it within ParserHost with identical access, restores the shared cursor before
   returning and closes only its duplicate. This requires no write grant on the App's directory.
8. The Rust body is contained by `catch_unwind`. This converts Rust unwinds to `INTERNAL`; it cannot
   make invalid pointers, Windows structured exceptions, process aborts, or foreign callback
   exceptions safe.

Stable ABI 2/3 HANDLE statuses are:

```text
 0  OK
-1  INVALID_ARGUMENT
-2  BUFFER_TOO_SMALL
-3  CANCELLED
-4  MALFORMED
-5  IO
-6  INVALID_HANDLE
-7  LENGTH_MISMATCH
-8  INTERNAL
-9  LIMIT_EXCEEDED
```

These statuses apply only to HANDLE entry points. Existing path entry points retain their
legacy, per-function return conventions until each one is migrated.

## Archive HANDLE and retained-source contract

`ql_preview_archive_handle` accepts the selected archive object, its exact length, and a logical
basename. The logical name selects ZIP/TAR/GZip routing and supplies UI labels only. It is never
opened. Because archive readers seek over payload bytes rather than buffering the complete source,
the archive-specific HANDLE envelope accepts local files up to 16 TiB. Every parser inside that
envelope remains independently bounded: ZIP central-directory work is capped at 32 MiB; ZIP
preflight rejects more than 100,000 declared entries; metadata scans stop at 10,000 entries; and at
most 5,000 listing items are represented. RAR4/RAR5 uses a header-only scanner with a 2 MiB
per-header cap, 10,000-header cap, four-second deadline, checked `u64` seeks, and signature/CRC
validation. Normalized RAR paths are capped at 1,024 UTF-8 bytes and 128 components before parent
synthesis, and all represented path/name/parent strings share a 2 MiB budget. It never decompresses
RAR payloads and advertises `CanPreviewEntries=false`.
Archive-entry extraction keeps the existing 64 MiB compressed and uncompressed limits, expansion
ratio limit of 1,000, four-second deadline, cancellation checks, and checked streaming writes into
the caller's explicit 64 MiB output capacity.
RAR entry extraction is intentionally rejected; its preview is a browse-only metadata listing.

After a valid direct HANDLE archive listing is published, ParserHost retains the owning source
handle under the preview request ID. This includes the reader-based archive fallback for an EPUB
without a usable OPF. `ArchiveEntryExtract.ParentPreviewRequestId` is optional for protocol
compatibility; a click in a direct HANDLE listing, identified by its empty `RootPath`, sends it.

The thumbnail grid uses only that retained-parent route for archive images. A realized tile for an
unencrypted image of up to 8 MiB may request one bounded extraction, with a single in-flight reader.
The App disposes its read-only temporary anchor after the thumbnail attempt. Recycled containers
cancel outstanding requests. Returning to the listing reopens its original input through the normal
preview pipeline and resolves rows against the new listing. A nested archive is revisited through
its parent entry. History never retains an extracted file or uses its temporary path to reopen it.
The next image of an archive takes the same way: the archive opens again out of sight and its entry is
extracted from that request. A host may still hold the previous entry for a moment, so
`TemporaryEntryCleanup` tries its deletion again and a later start removes what an ended run left.

Anchored compatibility listings remain parentless and path-based. ParserHost validates a supplied
parent; only an absent parent ID may use the legacy `ArchivePath` fallback. Both branches call
`ql_extract_archive_entry_to_output_handle`; the
parentless compatibility branch first opens the archive path into a bounded read-only HANDLE.
A supplied but missing, closed, or wrong-kind parent fails closed instead of falling back to a
path. `PreviewClose`, failed publication, source replacement, and pipe teardown dispose the retained
owner and reject new child leases. An extraction that already acquired a lease uses its own reopened
read-only handle and may finish; releasing that lease closes the last reference.

`ArchiveEntryExtract` transfers an App-created, zero-length output disk HANDLE and a 64 MiB capacity.
ParserHost adopts that HANDLE before validating any other field. Rust validates both raw handles
before constructing Rust ownership wrappers. The source has an independent read cursor. A local
same-access duplicate of the output shares the caller's cursor for the exclusive duration of the
call. Rust streams ZIP bytes in 64 KiB chunks with checked cumulative length and checks that the
cursor is restored before reporting success. Extraction errors, cancellation, and post-write
length-validation failures trigger best-effort truncation and cursor restoration and leave
`out_written == 0`. Panic containment
is not transactional, so the App discards its anchor after every non-`OK` result. On success
ParserHost closes its writable duplicate before returning only the exact byte length and logical
entry name. The App then replaces its writer with a read-only pinned HANDLE and uses that same file
object for downstream probing.

## Ebook HANDLE contract

`ql_preview_ebook_handle` shares the path and HANDLE reader implementation. Local HANDLE ebook
inputs are capped at 256 MiB. ZIP central-directory work is capped at 32 MiB, EPUBs are capped at
8,192 ZIP entries and 16 MiB of cumulative decompressed content, container/OPF XML at 2 MiB, and
each chapter at 768 KiB. At most ten chapters and 140 Ki characters are retained in the result.
The OPF fallback scan and contents list remain bounded, and cancellation is checked during reader
and decompression work.

When an EPUB has no usable OPF, the ebook pipeline reuses the same validated, already-open ZIP reader
to publish a bounded archive listing with an empty `RootPath`. It never calls the path-based
`render_archive(logical_name)` fallback and never treats the logical name as path authority.
ParserHost retains that parent source for entry clicks exactly as it does for a direct archive
preview. FB2 and binary ebook metadata use the same reopened file object and the size/modified
metadata obtained from that object.

## Mail HANDLE contract

`ql_preview_mail_handle` accepts the exact local mail object, a basename hint, its authoritative
length, and cancellation callback. Local mail inputs use the shared 256 MiB ParserHost envelope.
RFC 5322, EML, EMLX, and MBOX inspection remains a cancellable 256 KiB prefix operation with the
existing header, MIME recursion, attachment-name, decoded-body, and retained-text limits.

An Outlook MSG signature selects the seek-based Compound File Binary reader instead of treating
that prefix as the complete document. The reader validates the 512-byte CFB header, v3/v4 sector
geometry, byte order, and every checked sector range against the authoritative HANDLE length. It
retains at most 16 FAT sectors, eight DIFAT sectors, 16 directory sectors/256 entries, 16 mini-FAT
sectors, a 256 KiB mini-stream, and the existing bounded regular/mini property chains. Physical
source reads are cached by sector and share a 1 MiB cumulative budget; cancellation is checked
before and after source reads. A legal MAPI property sector may therefore live beyond 256 KiB
without causing the whole MSG or a large attachment payload to be buffered. The logical name is
never opened, and a HANDLE error never falls back to the path renderer.

## SQLite snapshot contract

`ql_preview_sqlite_handles` receives the main handle plus optional WAL and SHM handles. It never
opens `logical_name` or uses it to locate companions. Each present handle is independently validated,
length-checked, and reopened before Rust constructs an owning file object. Optional tuples have the
same representation as the IPC message: only `(0, 0)` is absent.

The SQLite reader has three separate budgets:

- The main database preview prefix is at most 1 MiB.
- A WAL input is read exactly and cancellably, with a 64 MiB hard limit.
- An SHM input is limited to 4 MiB and is diagnostic only. SQLite's WAL-index is transient,
  native-endian state and is never a correctness source for the preview snapshot.

When a WAL is present, Rust validates the 32-byte WAL header, magic/checksum byte order, page size,
salt values, frame boundaries, and the rolling checksum. It scans frames with cancellation checks,
stops at the first incomplete or invalid frame, and overlays only frames through the last valid
commit marker. Frames after that marker are uncommitted and do not affect the preview. A later valid
frame for the same page replaces the earlier one. Malformed headers, incompatible page sizes, and
over-limit inputs fail closed rather than falling back to path-based parsing.

These rules follow SQLite's documented
[database/WAL format](https://www2.sqlite.org/fileformat2.html) and
[WAL-index format](https://sqlite.org/walformat.html).

## Office HANDLE and layout-image contract

Office main previews, embedded-image Hero extraction, and layout-image follow-ups share one retained
parent source object. The main call uses `ql_preview_office_handle`; a published Office preview
retains its owner until close, replacement, failure, or disconnect. Hero extraction acquires an
independent read-only lease before calling `ql_extract_office_image_handle`. A supplied but missing
or stale Hero parent fails closed without reopening the App-supplied path. Parentless path
extraction remains only for explicit legacy/cloud compatibility; a supplied parent ID never falls
back to that path.

The Rust layout JSON contains only canonical `imageRef` and bounded `imageByteLength` metadata for
new embedded images. ParserHost validates at most 96 different refs per response, wherever they are
nested in pages, shared layers, tables, columns, headers, and drawings, and adds exactly those to the
retained parent's whitelist. Later pages can only add entries, at most 8,192 in total, and a ref whose
length changed rejects the whole response. Child raster requests use three control messages:

```text
OfficeImageOpen
  RequestId
  ParentPreviewRequestId
  ImageRef
  TargetWidth
  TargetHeight

OfficeImageReady
  RequestId
  SectionHandle
  PacketLength
  Width
  Height

OfficeImageClose
  RequestId
```

`OfficeImageOpen` never accepts path authority. ParserHost requires a live Office parent, an exact
whitelisted ref/length pair, a canonical package-relative ref under the format's media root, and
dimensions no greater than 2,048. It reopens an independent lease on the retained source and calls
`ql_extract_office_layout_image_handle`, which revalidates the disk HANDLE and exact source length,
ZIP structure, media root/ref, declared entry size, detected image format, 16 MiB uncompressed-entry
limit, 8,192-pixel/16-million-source-pixel limits, and the requested 2,048-pixel output boundary.
The caller's file position is unchanged.

These image limits were 18 refs, 768 KiB, and 1,024 pixels while layout pictures still travelled as
Base64 inside the 4 MiB control message. They no longer do, so the source limit follows the media
limit of the other Office paths and the output limit a picture that fills a sharp page. The layout
JSON has budgets of its own instead: 4,000 elements per page, 1,000,000 XML elements per file, and
1,536 KiB of JSON per response, which ends before the page that would exceed it.

### Pages on request

A document used to end at 40 pages and a presentation at 100 slides. Now `PreviewReady` brings the
first 16, and further ones follow as they come near the viewport:

```text
OfficePagesOpen
  RequestId
  ParentPreviewRequestId
  FirstPage   (from 1)
  PageCount   (at most 32)

OfficePagesReady
  RequestId
  Layout      (the pages, their shared artwork, and the page count and sizes of the document)

OfficePagesClose
  RequestId
```

- The first request of a preview reads the document from the retained HANDLE, lays all of it out and
  keeps the pages of its window. Every page is where any other request has it because the source is the
  same. Presentations read only the slides of a window, every time.
- A Word document then stays in ParserHost for the next requests of the same preview, so that they need
  neither the file nor the pages before them. `RetainedPreviewSource` gets an ID from
  `ql_open_office_pages` with the first request, passes it with each one and ends it with
  `ql_close_office_pages` when it is disposed. The native side drops a document when the length or the
  modified time of its HANDLE differs. ID 0, an unknown ID and a second request at the same time read
  the file again, and so does the request after a panic. An ID gives no access to a file: every
  request still brings its leased HANDLE.
- What stays is the XML with its compact node tree and a checkpoint about every 64 pages: the page that
  was being filled, the list numbers and the page sizes. A request starts at the last checkpoint before
  its window and stops after it. A cancelled layout keeps the checkpoints it reached. Checkpoints take
  at most 8 MiB per document, and at most four previews with 96 MiB together are kept; what does not
  fit is laid out from further ahead or read again. A long text set in columns has checkpoints only
  after its page breaks, where no column is open.
- `tools/benchmark-office-pages.ps1` compares both ways and checks that they return the same pages. In
  documents of 1,500 to 5,000 pages, a request after the first took 0.5 to 3 ms instead of 50 to 90 ms.
- The first response lays out at most 256 Word pages. For longer documents `totalIsEstimate` gives
  the App a provisional scroll extent only. The first successful follow-up supplies the preview count
  for the header, details, page bar and accessibility information. Late answers from old files are ignored.
- A new window starts at the first missing visible page. Prefetch follows the scrolling direction in
  whole batches: every request is a round trip, and presentations open the file for each, so few large
  ones are cheaper than many small ones. Backwards a batch holds no more pages than the last answers could carry, because an
  answer drops the end of its range, which is what lies next to the viewport. A request that already
  brings the missing page is left to finish.
- When the host declines a batch or a prefetch, those pages wait until visible. Each then gets one
  individual request. A failed visible single page stays failed until the reader moves away and
  returns. Malformed answers and transport exceptions never trigger an immediate retry of that page.
- When a PowerPoint slide runs out of XML nodes after earlier slides, the response ends before it.
  The next window reads it with a fresh budget. If it already starts a window, it keeps the readable
  content and is marked simplified. Missing or oversized slide parts also keep a marked placeholder.
- Word and PowerPoint windows budget 1.5 MiB of native layout JSON and account for escaping on the
  managed pipe. If the first page alone is too large, Rust drops artwork without content, the
  largest first and only as much as it has to, so that light text keeps its plain dark backdrop. A
  shape with text keeps its filled box. For separate text frames, the nearest underlying fill
  covering at least half the frame is also kept, including on the master. Complex paths may become
  rectangles. If that is not enough, a 4 KiB plain-text excerpt remains.
  `simplified` marks a reduced page in its caption and accessible name. A later oversized page starts its own window. The pipe limit stays at 4 Mi characters.
- At most 10,000 pages can be reached. An answer may hold fewer pages than asked for, but never none
  while the first of them exists; the App asks again from where it ended. `OfficePagesJson` checks the
  range, the page numbers, and the counts on both sides of the pipe.
- ParserHost lays out one request at a time and accepts at most four per parent. The App keeps one in
  flight, cancels it when the viewport moved elsewhere, discards late answers, and keeps at most 96
  pages near the viewport.
- Previews from a path have no parent to ask. They bring up to 100 pages, and the App says so when the
  document has more.

ParserHost allocates an unnamed page-file section sized for the requested checked raster packet and
Rust writes `[u32 width][u32 height][premultiplied BGRA]` into its writable mapping. Only the
host-local section value and bounded metadata cross the control pipe. The App binds the response to
the captured ParserHost process/generation, duplicates `SECTION_MAP_READ`, maps exactly
`PacketLength`, validates both headers and exact `8 + width * height * 4` geometry, copies the BGRA,
and closes the remote request in `finally`. Explicit child close, parent close/replacement,
publication failure, and pipe teardown release the Host section and retained lease. No
`parser-office-image`, `office-image`, or other image-packet temp directory participates.

Office page virtualization remains the demand boundary: `OfficePageSource` asks for pages around the
viewport, `OfficePreviewPresenter` hosts at most 64 of them and requests a ref only while materializing
a page, and `OfficeImageLoader` caches one load per ref for duplicate placements,
asks for a sharper copy when a page is shown larger, gates native decode at two concurrent requests,
keeps at most 256 MiB of pixels, drops pictures whose pages left the viewport, and cancels the session
when the preview is cleared or replaced. The result is uploaded directly into a `WriteableBitmap`. `OfficeLayoutItem.ImageBase64` remains deserializable
only so an App paired with the immediately previous native JSON can render it; current Rust output
does not serialize that field, including the maximum 96-image layout case.

Remaining migration order:

1. Move explicit cloud/legacy Shell paths through a separately reviewed broker if RasterHost is
   later sandboxed beyond their required Shell access.

Shell thumbnail extraction is path/PIDL-based and should remain in a separate, more narrowly scoped
broker rather than weakening every parser host.

## Archive entry lifecycle

Local archive extraction no longer reopens `listing.RootPath`: it resolves the parent preview request
to the retained archive source handle. The App creates the final child anchor first, transfers only
a writable duplicate to ParserHost, and Rust streams directly into it. The successful response
contains no Host file HANDLE or temporary path. After ParserHost closes write authority, the App
transitions its original object to read-only and duplicates that pinned child into the destination
preview host using `PreviewOpenHandle`. Extension routing uses the sanitized archive entry name only.
The temporary file has that name as well (`ArchiveExportName`), so the title and other programs show it.

To leave the archive, an entry is copied from the same pinned object by `ArchiveEntryExports`. The copy has its
own folder and lifetime and carries the `Zone.Identifier` mark of the archive. The temporary file behind a preview
is never offered. [ADR-0005](adr/0005-files-leaving-an-archive.md) has the rules.

This preserves the parent archive identity through extraction and the child identity through
handoff while eliminating the previous Rust temp path, ParserHost reopen, and App `CopyTo`/flush.

## Sandbox sequence

1. Complete handle-based input for ParserHost. (Complete.)
2. Enable a write-restricted ParserHost with dedicated output and pipe ACLs. (Complete.)
3. Keep D3D surface duplication App-pulled so RasterHost never opens the App process. (Complete.)
4. Move Shell thumbnails to a broker. (Complete for preview fallback.)
5. Test low integrity, then AppContainer without network capabilities.

Never relaunch a less-restricted host after a parser crash, timeout, invalid output, or malformed-file
failure. Compatibility fallback is allowed only before any untrusted input is opened.
