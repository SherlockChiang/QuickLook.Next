# Image Color Management

QuickLook.Next treats image preview decode as a bounded rasterization step. The native JPEG path applies embedded ICC profiles through `qcms` before converting to premultiplied BGRA.

Runtime fallback policy:

- JPEGs with ICC (`APP2`) or Adobe (`APP14`) markers prefer Windows system decode because `SystemImageDecoder` requests `ColorManagementMode.ColorManageToSRgb`.
- If system decode fails for ICC JPEGs, the Rust fallback rebuilds ordered ICC chunks and transforms RGBA pixels to sRGB with `qcms`.
- If the ICC profile is invalid or unsupported, Rust fallback fails closed rather than showing a potentially wrong-color preview.
- Adobe (`APP14`) JPEGs still require the system decoder after a WIC failure because their marker can describe non-ICC transform semantics.
- AVIF, HEIC/HEIF, and JXL are treated as system-required formats. If the platform codec is unavailable, Rust fallback is skipped.

Covered by corpus smoke:

- `testdata/image-corpus/external/jpeg-cmyk.jpg`: decoded by Rust native image path.
- `testdata/image-corpus/external/jpeg-wide-gamut-icc.jpg`: decoded by Rust native image path.
- Generated JPEG APP2 ICC marker corpus: ICC chunks are reassembled and invalid
  profiles are rejected by Rust native image path.
- Generated JPEG APP14 Adobe marker corpus: accepted by Rust native image path.

Not covered yet:

- Wide-gamut visual golden comparison.
- CMYK color transform validation beyond successful decode.

Design note: keep native decode bounded and predictable. ICC conversion happens before BGRA conversion so App/RasterHost continue to consume the same premultiplied BGRA surface format.

## HDR status

The production path now supports validated PQ sources on compatible HDR
displays. The App tracks the advanced-color capability of the display containing
the preview window, and RasterHost publishes
`R16G16B16A16_FLOAT_SCRGB` only when the display, source metadata, and FP16
producer all agree. SDR displays, SDR sources, unknown metadata, unavailable
codecs, and any upload/attach failure use the existing `B8G8R8A8_UNORM` path.

RasterHost probes a temporary FP16 scRGB composition swapchain during its
authenticated startup, decodes PQ pixels without Windows SDR color management,
converts them to premultiplied linear scRGB FP16, and keeps a bounded SDR
fallback in the same decoded packet. Display moves and advanced-color changes
send a generation-tagged refresh against the retained file HANDLE, so stale
surfaces are rejected and zoom/pan state is preserved.

Percentages mean physical screen pixels per source pixel, so 100% is one to one on
every display scale. The first surface is decoded for the physical pixels of the
window box. Static rasters stay within a 2048×2048 pixel budget; one edge may
reach 8192 pixels, so long screenshots keep usable width. The zoom range reaches
eight physical pixels per source pixel.

Once a zoom stretches that surface beyond 1.1 physical pixels per surface pixel,
one of two paths adds pixels:

- Sources that fit the whole-image budget are decoded again at a larger box
  (`TargetWidth`/`TargetHeight`), once per open. Later HDR refreshes keep that box.
- Larger sources keep their first surface, and the App asks for the visible part
  plus a panning margin (`preview.image.region.open`). RasterHost decodes only
  that rectangle, at most 12 megapixels for SDR and 6 for HDR and never above the
  source resolution, and the App lays it over the first surface. A region carries
  its own increasing generation: a newer one cancels the older, stale surfaces
  are released, and HDR refreshes drop it because the surface format changes.
  Formats that only the native decoder reads report `preview.image.region.error`,
  and the App falls back to the larger whole-image decode for that image.

Windows scales a photo before it applies the EXIF orientation. Scaled sizes are
therefore swapped for photos stored on their side, while region bounds always use
the upright image.

RasterHost reports whether an image has visibly transparent parts (`PreviewSurface.HasTransparency`).
For those the App can put a checkerboard, white or black behind the picture. A shared surface hides
everything the App itself draws below it, and only another shared surface shows through, so RasterHost
shares each pattern once when it is first needed (`preview.image.backdrop.open`): 512x512 pixels for the
checkerboard, one per square, and 8x8 for a plain color. The App enlarges them without smoothing and
keeps the squares at 8 DIPs at every zoom. The background is SDR and is never part of a copied image.
The compositor also takes a shared surface as opaque where it covers the whole view and then leaves out
what is below, so the picture is drawn at 99.9% opacity, which rounding removes in 8-bit SDR output.

Copying an image (`preview.image.pixels.open`) decodes the whole source again in
SDR, up to 50 megapixels, into a host-owned section that the App maps read-only.
The App turns it the way the view is rotated and hands a copy to the clipboard, so
the picture outlives the preview. A newer copy cancels the older one.

Saving an image as a new file reads the same pixels. The App encodes them with the JPEG (quality 0.95) or PNG
encoder of Windows, in sRGB and without a profile, because they have been converted already. The App does this
itself: the pixels are its own by then, and RasterHost never gets a file it could write to. `ImageFileWriter`
turns the pixels before the encoder gets them (the encoder needs 10 seconds to turn 48 megapixels), puts white
behind transparent parts for a JPEG, and writes a draft beside the target that takes the name when it is
complete. A JPEG keeps the time, camera, lens and exposure of the photo, but not the place. If an image or part is
larger than 50 megapixels, or only the native decoder reads it, the file can be smaller than the
original, and the notice then says so.

A selected part travels in the same request as an `ImageRegion` in pixels of the upright
source. Windows decoders then decode only that part, at the resolution of the file; a part
larger than 50 megapixels is scaled down to that budget. For formats that only the native
decoder reads, RasterHost cuts the part out of the largest decode the preview budget allows,
so an SVG part has fewer pixels than its nominal size. Host and App both check the region
against the budget, the host also against the real size of the source. The part of an
animation is cut from the frame on screen.

HLG metadata is recognized and preserved, but HLG output remains fail-closed to
SDR until the required OOTF/mastering-luminance mapping is implemented. No
physical HDR panel or visual golden result is claimed by the current automated
checks.

The deterministic and hardware acceptance cases are tracked in
hdr-validation-matrix.md. Automated policy, conversion, fallback, and
stale-generation checks pass; the hardware rows remain pending until a suitable
HDR panel and licensed PQ/HLG samples are available.

The shared image metadata contract carries explicit HDR transfer, primaries,
and completeness fields. They are preserved across the native,
property-handler, and Windows-codec merge paths. The policy selects an FP16
HDR surface only when all three fields are validated as BT.2020 plus PQ at 10
bits or above; HLG remains metadata-only until its OOTF mapping is implemented.

The Windows codec metadata reader now performs a bounded ISO-BMFF probe for
HEIF/AVIF-style containers. It accepts only an `nclx` colour description with
BT.2020 primaries and PQ (SMPTE ST 2084) or HLG (ARIB STD-B67), paired with a
validated 10/12-bit HEVC `hvcC` or AV1 `av1C` record. The probe is capped at 8 MiB,
rejects malformed boxes, and is skipped for non-ISO-BMFF inputs. PQ metadata
selects the FP16 decode path when display policy permits it; HLG metadata
remains a source signal with an SDR fallback.
