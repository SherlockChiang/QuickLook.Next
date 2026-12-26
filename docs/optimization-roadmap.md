# QuickLook.Next Optimization Roadmap

This document captures the next practical optimization targets after the
Rust-first rewrite work. Items are ordered by user-visible impact and fit with
the current architecture boundary. The newer product-level PRD is
`docs/prd-next-preview-optimization.md` provides product context. The active
execution order is the September evidence-first queue in
`docs/implementation-todo.md`; use `docs/verification-baseline.md` for current
validation evidence instead of inferring completion from this historical list.

## Completed Foundation

1. Rust-native image metadata
   - JPEG/PNG/GIF/WebP/TIFF metadata now comes from bounded Rust HANDLE readers.
   - RasterHost concurrently supplements only missing fields through a fixed System32
     `IInitializeWithStream` Property Handler and a HANDLE-backed WIC stream.
   - Field precedence is `native > Property Handler > WIC`; first paint never waits for the sidecar.

2. HANDLE handoff data movement
   - Local ParserHost and RasterHost inputs now retain/reopen exact file HANDLEs instead of copying
     complete input anchors.
   - `tools/benchmark-handle-handoff.ps1` keeps the reopen-versus-anchor-copy comparison reproducible.

## Highest Priority

1. Deeper native image decode cancellation
   - Keep the existing cancel-aware ABI and generation callback checks at decode,
     resize/color-conversion, and final-copy boundaries.
   - Reduce or isolate remaining non-interruptible spans inside third-party codec
     calls so quick selection changes stop consuming CPU sooner.

2. Image sidecar scheduling
   - Keep first paint isolated from slower side work.
   - Delay EXIF metadata and filmstrip work slightly after the raster is shown.
   - Prioritize current/nearby thumbnails before far folder entries.

3. Space key responsiveness
   - Treat pending preview transitions as an active preview so Space can cancel
     slow opens before the window is fully revealed.
   - Keep delayed Explorer switch work canceled when a close arrives.

## Performance Targets

- PDF page close should cancel in-flight renders for pages that are no longer
  requested, not only release the old surface later.
- PDF request tracking should distinguish requested, rendering, rendered, and
  released pages to avoid churn during rapid scroll.
- Shell thumbnail work should become generation/cancel aware before entering the
  STA worker queue where possible.
- Image decode timeouts should be tuned for QuickLook interaction: prefer fast
  first paint or thumbnail fallback over waiting several seconds for a full
  decode path.
- App-side bitmap writes and thumbnail batches should stay small enough to avoid
  UI-thread stalls.

## Feature Coverage Targets

- Media metadata: bounded MP4/MOV/MKV/MP3/FLAC/WAV container summaries with
  duration, codec, resolution, bitrate, rotation, and creation time.
- SQLite/database preview: header, schema summary, table list, columns, and
  bounded row counts without executing arbitrary user SQL.
- Font metadata: TTF/OTF/WOFF/WOFF2 family, style, version, glyph count, naming,
  and license summaries.
- Mail/CHM/minidump: prioritize bounded headers and diagnostics before richer
  extraction.

## Office Targets

Office preview stays approximate, bounded, and focused on recognizing a file at
a glance. The owner asked for Word and PowerPoint previews that look like the
document (2026-12), so the parser now covers what decides that first look:

- PPTX: master and layout artwork, placeholders, theme colours and fonts,
  gradients, preset and custom shapes, cropped pictures, tables, simple charts,
  and the saved drawing of SmartArt.
- DOCX: sections and page sizes, styles, numbering, tables, headers and footers,
  columns, floating objects, and page breaks close to Word's own.
- Both load further pages while scrolling and turn pages like PDF. A single page
  that exceeds the response budget shows a simplified layout or text excerpt.
  The main Word text part is limited to 16 MiB unpacked.
- Out of scope: EMF/WMF pictures, picture effects, animations, exact line
  breaking, change tracking, and legacy binary `.doc`/`.ppt` content.
- XLSX: parse `styles.xml` number formats so dates, currency, percentages, and
  common numeric formats preview honestly.

## Maintainability Targets

- Continue moving image sidecar logic out of `MainWindow.xaml.cs` into focused
  presenters/controllers.
- Extract preview routing from `PreviewPathAsync` so App code dispatches already
  structured preview decisions instead of owning routing policy.
- Keep diagnostics precise enough to explain slow previews by phase: probe,
  native parse, RasterHost decode, metadata, filmstrip, and presentation.

## Guardrails

- Do not reintroduce WebView/WebView2 preview rendering.
- Do not add default-path .NET preview plugins.
- Keep all archive, Office, media, and professional-format parsing bounded.
- Prefer Rust for preview decisions and structured data unless the work genuinely
  requires WinUI, Windows shell UI, AppWindow behavior, XAML controls, or Windows
  raster APIs.
