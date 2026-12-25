//! Finds the JPEG preview that cameras store inside RAW files. Sensor data is never decoded:
//! this module only walks bounded directories and reports where the largest preview is.

use std::collections::{HashSet, VecDeque};
use std::io::{Read, Seek};
use std::path::Path;

use serde::Serialize;

use super::boxes::{read_boxes, Cancel, MediaBox, Outcome, Source, MAX_READ_BYTES};
use super::common::{read_u16_be, read_u16_endian, read_u32_be, read_u32_endian, read_u64_be};
use super::image_metadata::{
    merge_missing_metadata, parse_tiff_exif_metadata, parse_tiff_gps_metadata, ExifMetadata,
};

const EXTENSIONS: &[&str] = &[
    "arw", "cr2", "cr3", "dng", "nef", "orf", "pef", "raf", "rw2",
];
const MAX_READS: u32 = 2048;
const MAX_DIRECTORIES: usize = 32;
const MAX_ENTRIES: usize = 512;
const MAX_CANDIDATES: usize = 32;
const MAX_JPEG_SEGMENTS: usize = 256;
const CANON_METADATA_UUID: &[u8; 16] =
    b"\x85\xc0\xb6\x87\x82\x0f\x11\xe0\x81\x11\xf4\xce\x46\x2b\x6a\x48";

/// Byte range of a baseline or progressive JPEG and the orientation that shows it upright.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct EmbeddedPreview {
    pub(super) offset: u64,
    pub(super) length: u64,
    pub(super) width: u32,
    pub(super) height: u32,
    pub(super) orientation: u16,
}

#[derive(Default)]
struct Findings {
    /// Unverified byte ranges that may hold a JPEG.
    candidates: Vec<(u64, u64)>,
    orientation: Option<u16>,
    /// Largest image described by the file, normally the sensor image.
    size: Option<(u32, u32)>,
    metadata: ExifMetadata,
}

impl Findings {
    fn add_candidate(&mut self, offset: u64, length: u64) {
        if offset > 0 && length > 0 && self.candidates.len() < MAX_CANDIDATES {
            self.candidates.push((offset, length));
        }
    }

    fn add_size(&mut self, width: u32, height: u32) {
        let area = |(width, height): (u32, u32)| u64::from(width) * u64::from(height);
        if area((width, height)) > self.size.map_or(0, area) {
            self.size = Some((width, height));
        }
    }
}

/// Metadata for a camera RAW file, or None when the name or content is not one of them.
pub(super) fn read_camera_raw_metadata<R: Read + Seek>(
    reader: &mut R,
    length: u64,
    logical_name: &str,
    cancel: Cancel,
) -> Outcome<Option<ExifMetadata>> {
    let Some(extension) = Path::new(logical_name)
        .extension()
        .and_then(|value| value.to_str())
        .map(str::to_ascii_lowercase)
        .filter(|value| EXTENSIONS.contains(&value.as_str()))
    else {
        return Ok(None);
    };
    let mut source = Source::new(reader, length, MAX_READS, cancel);
    let mut findings = Findings::default();
    let magic = source.read(0, 32)?;
    if tiff_endian(&magic).is_some() {
        if let Some(metadata) = parse_tiff_exif_metadata(&source.read(0, MAX_READ_BYTES)?) {
            findings.metadata = metadata;
        }
        walk_tiff(&mut source, &magic, &mut findings)?;
    } else if magic.starts_with(b"FUJIFILMCCD-RAW ") {
        let header = source.read(84, 8)?;
        if let (Some(offset), Some(length)) = (read_u32_be(&header, 0), read_u32_be(&header, 4)) {
            findings.add_candidate(offset.into(), length.into());
        }
    } else if magic.get(4..12) == Some(b"ftypcrx ") {
        walk_cr3(&mut source, &mut findings)?;
    } else {
        return Ok(None);
    }

    let mut best: Option<(EmbeddedPreview, Vec<u8>)> = None;
    for (offset, length) in std::mem::take(&mut findings.candidates) {
        let Some((preview, exif)) = read_jpeg(&mut source, offset, length, findings.orientation)?
        else {
            continue;
        };
        let area = |item: &EmbeddedPreview| u64::from(item.width) * u64::from(item.height);
        if best
            .as_ref()
            .is_none_or(|(known, _)| area(&preview) > area(known))
        {
            best = Some((preview, exif));
        }
    }

    let mut metadata = std::mem::take(&mut findings.metadata);
    // These described whichever small thumbnail the first directory holds.
    if let (Some(width), Some(height)) = (metadata.width.take(), metadata.height.take()) {
        findings.add_size(width, height);
    }
    metadata.bit_depth = None;
    metadata.color_type = None;
    metadata.compression = None;
    metadata.photometric_interpretation = None;
    metadata.horizontal_resolution = None;
    metadata.vertical_resolution = None;
    if let Some((preview, exif)) = best {
        if let Some(mut embedded) = parse_tiff_exif_metadata(&exif) {
            if let (Some(width), Some(height)) = (embedded.width.take(), embedded.height.take()) {
                findings.add_size(width, height);
            }
            embedded.horizontal_resolution = None;
            embedded.vertical_resolution = None;
            merge_missing_metadata(&mut metadata, embedded);
        }
        findings.add_size(preview.width, preview.height);
        metadata.embedded_preview = Some(preview);
    }
    (metadata.width, metadata.height) = findings.size.unzip();
    metadata.format = Some(format!("RAW ({})", extension.to_ascii_uppercase()));
    Ok(Some(metadata))
}

/// 1 for little endian, 2 for big endian. Olympus and Panasonic replace the usual 42.
fn tiff_endian(magic: &[u8]) -> Option<u8> {
    match magic.get(0..4)? {
        b"II*\0" | b"IIRO" | b"IIRS" | b"IIU\0" => Some(1),
        b"MM\0*" | b"MMOR" => Some(2),
        _ => None,
    }
}

struct Directory {
    base: u64,
    endian: u8,
    bytes: Vec<u8>,
    count: usize,
}

struct Entry<'a> {
    tag: u16,
    kind: u16,
    count: u32,
    value: &'a [u8],
}

impl Directory {
    fn read<R: Read + Seek>(
        source: &mut Source<R>,
        base: u64,
        offset: u64,
        endian: u8,
    ) -> Outcome<Option<Self>> {
        let Some(start) = base.checked_add(offset) else {
            return Ok(None);
        };
        let count = match read_u16_endian(&source.read(start, 2)?, 0, endian) {
            Some(count) if (1..=MAX_ENTRIES).contains(&usize::from(count)) => usize::from(count),
            _ => return Ok(None),
        };
        // The next directory offset follows the entries and may be cut off.
        let bytes = source.read(start.saturating_add(2), count * 12 + 4)?;
        Ok((bytes.len() >= count * 12).then_some(Self {
            base,
            endian,
            bytes,
            count,
        }))
    }

    fn entries(&self) -> impl Iterator<Item = Entry<'_>> {
        self.bytes[..self.count * 12]
            .chunks_exact(12)
            .map(|entry| Entry {
                tag: read_u16_endian(entry, 0, self.endian).unwrap_or(0),
                kind: read_u16_endian(entry, 2, self.endian).unwrap_or(0),
                count: read_u32_endian(entry, 4, self.endian).unwrap_or(0),
                value: &entry[8..12],
            })
    }

    fn next(&self) -> u32 {
        read_u32_endian(&self.bytes, self.count * 12, self.endian).unwrap_or(0)
    }

    fn raw_offset(&self, entry: &Entry) -> u32 {
        read_u32_endian(entry.value, 0, self.endian).unwrap_or(0)
    }

    /// A single SHORT, LONG or IFD value.
    fn number(&self, entry: &Entry) -> Option<u32> {
        match (entry.kind, entry.count) {
            (3, 1) => read_u16_endian(entry.value, 0, self.endian).map(u32::from),
            (4 | 13, 1) => read_u32_endian(entry.value, 0, self.endian),
            _ => None,
        }
    }
}

fn walk_tiff<R: Read + Seek>(
    source: &mut Source<R>,
    header: &[u8],
    findings: &mut Findings,
) -> Outcome<()> {
    let Some(endian) = tiff_endian(header) else {
        return Ok(());
    };
    let mut pending = VecDeque::from([read_u32_endian(header, 4, endian).unwrap_or(0)]);
    let mut seen = HashSet::new();
    let mut exif = None;
    while let Some(offset) = pending.pop_front() {
        if offset == 0 || seen.len() >= MAX_DIRECTORIES || !seen.insert(offset) {
            continue;
        }
        let Some(directory) = Directory::read(source, 0, offset.into(), endian)? else {
            continue;
        };
        let first = seen.len() == 1;
        let (mut jpeg_offset, mut jpeg_length) = (None, None);
        let (mut strip_offset, mut strip_length, mut compression) = (None, None, None);
        let (mut width, mut height) = (None, None);
        for entry in directory.entries() {
            match entry.tag {
                0x0100 => width = directory.number(&entry),
                0x0101 => height = directory.number(&entry),
                0x0103 => compression = directory.number(&entry),
                0x0111 => strip_offset = directory.number(&entry),
                0x0117 => strip_length = directory.number(&entry),
                0x0201 => jpeg_offset = directory.number(&entry),
                0x0202 => jpeg_length = directory.number(&entry),
                0x0112 if first => {
                    findings.orientation = directory
                        .number(&entry)
                        .and_then(|value| u16::try_from(value).ok());
                }
                // Panasonic keeps its preview as one opaque value.
                0x002E if first => {
                    findings.add_candidate(directory.raw_offset(&entry).into(), entry.count.into());
                }
                0x014A if matches!(entry.kind, 4 | 13) => {
                    let count = entry.count.min(MAX_DIRECTORIES as u32) as usize;
                    if count == 1 {
                        pending.push_back(directory.raw_offset(&entry));
                    } else {
                        let table = source.read(directory.raw_offset(&entry).into(), count * 4)?;
                        pending.extend(
                            (0..table.len() / 4)
                                .filter_map(|index| read_u32_endian(&table, index * 4, endian)),
                        );
                    }
                }
                0x8769 => exif = directory.number(&entry),
                _ => {}
            }
        }
        if let (Some(width), Some(height)) = (width, height) {
            findings.add_size(width, height);
        }
        if let (Some(offset), Some(length)) = (jpeg_offset, jpeg_length) {
            findings.add_candidate(offset.into(), length.into());
        }
        // Lossless JPEG sensor data uses the same compression; read_jpeg() rejects it later.
        if let (Some(6 | 7), Some(offset), Some(length)) = (compression, strip_offset, strip_length)
        {
            findings.add_candidate(offset.into(), length.into());
        }
        pending.push_back(directory.next());
    }

    if let Some(directory) = match exif {
        Some(offset) => Directory::read(source, 0, offset.into(), endian)?,
        None => None,
    } {
        if let Some(note) = directory.entries().find(|entry| entry.tag == 0x927C) {
            let offset = directory.raw_offset(&note).into();
            walk_olympus_note(source, offset, endian, findings)?;
        }
    }
    Ok(())
}

/// Olympus and OM System describe their preview only in the maker note, relative to its start.
fn walk_olympus_note<R: Read + Seek>(
    source: &mut Source<R>,
    offset: u64,
    endian: u8,
    findings: &mut Findings,
) -> Outcome<()> {
    let header = source.read(offset, 16)?;
    let (base, directory) = if header.starts_with(b"OLYMPUS\0") {
        (offset, 12)
    } else if header.starts_with(b"OM SYSTEM\0") {
        (offset, 16)
    } else if header.starts_with(b"OLYMP\0") {
        (0, offset + 8)
    } else {
        return Ok(());
    };
    let Some(note) = Directory::read(source, base, directory, endian)? else {
        return Ok(());
    };
    let Some(settings) = note.entries().find(|entry| entry.tag == 0x2020) else {
        return Ok(());
    };
    let Some(settings) = Directory::read(source, base, note.raw_offset(&settings).into(), endian)?
    else {
        return Ok(());
    };
    let find = |tag| {
        settings
            .entries()
            .find(|entry| entry.tag == tag)
            .and_then(|entry| settings.number(&entry))
    };
    if let (Some(start), Some(length)) = (find(0x0101), find(0x0102)) {
        findings.add_candidate(settings.base.saturating_add(start.into()), length.into());
    }
    Ok(())
}

fn walk_cr3<R: Read + Seek>(source: &mut Source<R>, findings: &mut Findings) -> Outcome<()> {
    let length = source.length;
    let Some(movie) = read_boxes(source, 0, length)?
        .into_iter()
        .find(|item| &item.kind == b"moov")
    else {
        return Ok(());
    };
    for item in read_boxes(source, movie.start, movie.end)? {
        match &item.kind {
            b"uuid" if source.read(item.start, 16)? == CANON_METADATA_UUID => {
                for part in read_boxes(source, item.start + 16, item.end)? {
                    let size = usize::try_from(part.end - part.start).unwrap_or(usize::MAX);
                    let parsed = match &part.kind {
                        // Main directory, EXIF directory and GPS directory, each a small TIFF.
                        b"CMT1" | b"CMT2" => {
                            parse_tiff_exif_metadata(&source.read(part.start, size)?)
                        }
                        b"CMT4" => parse_tiff_gps_metadata(&source.read(part.start, size)?),
                        _ => None,
                    };
                    let Some(mut parsed) = parsed else { continue };
                    if &part.kind == b"CMT1" {
                        findings.orientation = parsed.orientation;
                    }
                    if let (Some(width), Some(height)) = (parsed.width.take(), parsed.height.take())
                    {
                        findings.add_size(width, height);
                    }
                    merge_missing_metadata(&mut findings.metadata, parsed);
                }
            }
            b"trak" => {
                if let Some((offset, size)) = first_sample(source, item)? {
                    findings.add_candidate(offset, size);
                }
            }
            _ => {}
        }
    }
    Ok(())
}

/// Position of a track's first sample. Canon stores each image as a track with one sample.
fn first_sample<R: Read + Seek>(
    source: &mut Source<R>,
    track: MediaBox,
) -> Outcome<Option<(u64, u64)>> {
    let mut parent = track;
    for kind in [b"mdia", b"minf", b"stbl"] {
        let Some(child) = read_boxes(source, parent.start, parent.end)?
            .into_iter()
            .find(|item| &item.kind == kind)
        else {
            return Ok(None);
        };
        parent = child;
    }
    let (mut offset, mut size) = (None, None);
    for item in read_boxes(source, parent.start, parent.end)? {
        let bytes = match &item.kind {
            b"stsz" | b"stco" | b"co64" => source.read(item.start, 16)?,
            _ => continue,
        };
        match &item.kind {
            b"stsz" => {
                size = read_u32_be(&bytes, 4)
                    .filter(|size| *size > 0)
                    .or_else(|| read_u32_be(&bytes, 12));
            }
            b"stco" => offset = read_u32_be(&bytes, 8).map(u64::from),
            _ => offset = read_u64_be(&bytes, 8),
        }
    }
    Ok(offset.zip(size.map(u64::from)))
}

/// Accepts only JPEGs that ordinary decoders can show, and returns their EXIF block if any.
fn read_jpeg<R: Read + Seek>(
    source: &mut Source<R>,
    offset: u64,
    length: u64,
    container_orientation: Option<u16>,
) -> Outcome<Option<(EmbeddedPreview, Vec<u8>)>> {
    let Some(end) = offset
        .checked_add(length)
        .filter(|end| *end <= source.length)
    else {
        return Ok(None);
    };
    if source.read(offset, 2)? != [0xFF, 0xD8] {
        return Ok(None);
    }
    let mut exif = Vec::new();
    let mut position = offset + 2;
    for _ in 0..MAX_JPEG_SEGMENTS {
        let header = source.read(position, 10)?;
        let (Some([0xFF, marker]), Some(size)) = (header.get(0..2), read_u16_be(&header, 2)) else {
            return Ok(None);
        };
        match marker {
            0xFF => {
                position += 1;
                continue;
            }
            0xC0..=0xC2 => {
                let (Some(8), Some(height), Some(width)) = (
                    header.get(4).copied(),
                    read_u16_be(&header, 5),
                    read_u16_be(&header, 7),
                ) else {
                    return Ok(None);
                };
                if width == 0 || height == 0 || !matches!(header.get(9), Some(1 | 3)) {
                    return Ok(None);
                }
                let own = parse_tiff_exif_metadata(&exif).and_then(|value| value.orientation);
                let preview = EmbeddedPreview {
                    offset,
                    length,
                    width: width.into(),
                    height: height.into(),
                    orientation: upright_orientation(own, container_orientation, height > width),
                };
                return Ok(Some((preview, exif)));
            }
            // Lossless, hierarchical and arithmetic frames are sensor data. Scans need a frame.
            0xC3 | 0xC5..=0xC7 | 0xC9..=0xCB | 0xCD..=0xCF | 0xD0..=0xDA => return Ok(None),
            0xE1 if exif.is_empty() && header.get(4..10) == Some(b"Exif\0\0") => {
                exif = source.read(position + 10, usize::from(size).saturating_sub(8))?;
            }
            _ => {}
        }
        position += 2 + u64::from(size);
        if size < 2 || position >= end {
            return Ok(None);
        }
    }
    Ok(None)
}

/// The preview's own orientation describes its pixels best. Otherwise the file's applies, unless
/// the camera already stored the preview upright.
fn upright_orientation(own: Option<u16>, container: Option<u16>, portrait: bool) -> u16 {
    if let Some(own) = own.filter(|value| (2..=8).contains(value)) {
        return own;
    }
    match container {
        Some(5..=8) if portrait => 1,
        Some(value @ 1..=8) => value,
        _ => 1,
    }
}

#[cfg(test)]
mod tests {
    use std::io::Cursor;

    use super::super::types::ReaderPreviewError;
    use super::*;

    /// SOI, optional EXIF with an orientation, a frame header and padding up to `length`.
    fn jpeg(
        marker: u8,
        width: u16,
        height: u16,
        orientation: Option<u16>,
        length: usize,
    ) -> Vec<u8> {
        let mut bytes = vec![0xFF, 0xD8];
        if let Some(orientation) = orientation {
            let tiff = Tiff::new().tag(0x0112, 3, 1, orientation.into()).build(8);
            bytes.extend([0xFF, 0xE1]);
            bytes.extend(((tiff.len() + 8) as u16).to_be_bytes());
            bytes.extend(b"Exif\0\0");
            bytes.extend(tiff);
        }
        bytes.extend([0xFF, marker, 0, 17, 8]);
        bytes.extend(height.to_be_bytes());
        bytes.extend(width.to_be_bytes());
        bytes.extend([3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        bytes.resize(length, 0);
        bytes
    }

    #[derive(Clone, Default)]
    struct Tiff {
        entries: Vec<(u16, u16, u32, u32)>,
        next: u32,
    }

    impl Tiff {
        fn new() -> Self {
            Self::default()
        }
        fn tag(mut self, tag: u16, kind: u16, count: u32, value: u32) -> Self {
            self.entries.push((tag, kind, count, value));
            self
        }
        fn next(mut self, offset: u32) -> Self {
            self.next = offset;
            self
        }
        fn directory(&self) -> Vec<u8> {
            let mut bytes = (self.entries.len() as u16).to_le_bytes().to_vec();
            for (tag, kind, count, value) in &self.entries {
                bytes.extend(tag.to_le_bytes());
                bytes.extend(kind.to_le_bytes());
                bytes.extend(count.to_le_bytes());
                bytes.extend(value.to_le_bytes());
            }
            bytes.extend(self.next.to_le_bytes());
            bytes
        }
        fn build(&self, offset: u32) -> Vec<u8> {
            let mut bytes = b"II*\0".to_vec();
            bytes.extend(offset.to_le_bytes());
            bytes.resize(offset as usize, 0);
            bytes.extend(self.directory());
            bytes
        }
    }

    fn place(file: &mut Vec<u8>, offset: usize, bytes: &[u8]) {
        if file.len() < offset + bytes.len() {
            file.resize(offset + bytes.len(), 0);
        }
        file[offset..offset + bytes.len()].copy_from_slice(bytes);
    }

    fn read(name: &str, bytes: &[u8]) -> Option<ExifMetadata> {
        read_camera_raw_metadata(&mut Cursor::new(bytes), bytes.len() as u64, name, None).unwrap()
    }

    #[test]
    fn largest_displayable_preview_wins_over_thumbnails_and_sensor_data() {
        // Nikon and Sony style: a small first directory, previews and sensor data in subdirectories.
        let mut file = Tiff::new()
            .tag(0x0100, 4, 1, 160)
            .tag(0x0101, 4, 1, 120)
            .tag(0x0112, 3, 1, 8)
            .tag(0x014A, 4, 2, 200)
            .next(400)
            .build(8);
        place(
            &mut file,
            200,
            &[300u32.to_le_bytes(), 350u32.to_le_bytes()].concat(),
        );
        let preview = Tiff::new().tag(0x0201, 4, 1, 5000).tag(0x0202, 4, 1, 900);
        place(&mut file, 300, &preview.directory());
        let sensor = Tiff::new()
            .tag(0x0100, 3, 1, 6048)
            .tag(0x0101, 3, 1, 4024)
            .tag(0x0103, 3, 1, 7)
            .tag(0x0111, 4, 1, 7000)
            .tag(0x0117, 4, 1, 900);
        place(&mut file, 350, &sensor.directory());
        let thumbnail = Tiff::new()
            .tag(0x0201, 4, 1, 6000)
            .tag(0x0202, 4, 1, 900)
            .next(8); // A loop back to the first directory.
        place(&mut file, 400, &thumbnail.directory());
        place(&mut file, 5000, &jpeg(0xC0, 6000, 4000, None, 900));
        place(&mut file, 6000, &jpeg(0xC2, 160, 120, None, 900));
        place(&mut file, 7000, &jpeg(0xC3, 6048, 4024, None, 900));

        let metadata = read("DSC_0001.NEF", &file).unwrap();
        assert_eq!(
            metadata.embedded_preview,
            Some(EmbeddedPreview {
                offset: 5000,
                length: 900,
                width: 6000,
                height: 4000,
                orientation: 8,
            })
        );
        assert_eq!((metadata.width, metadata.height), (Some(6048), Some(4024)));
        assert_eq!(metadata.format.as_deref(), Some("RAW (NEF)"));
        assert_eq!(read("photo.tif", &file), None);
        assert_eq!(read("photo.cr2", b"not a camera file"), None);
    }

    #[test]
    fn canon_strip_panasonic_value_and_fuji_header_are_found() {
        let mut canon = Tiff::new()
            .tag(0x0103, 3, 1, 6)
            .tag(0x0111, 4, 1, 1000)
            .tag(0x0112, 3, 1, 6)
            .tag(0x0117, 4, 1, 500)
            .build(16);
        place(&mut canon, 1000, &jpeg(0xC0, 5472, 3648, None, 500));
        let preview = read("a.cr2", &canon).unwrap().embedded_preview.unwrap();
        assert_eq!((preview.offset, preview.length), (1000, 500));
        assert_eq!((preview.width, preview.orientation), (5472, 6));

        let mut panasonic = Tiff::new().tag(0x002E, 7, 500, 1000).build(8);
        panasonic[2] = 0x55;
        place(&mut panasonic, 1000, &jpeg(0xC0, 1920, 1440, Some(6), 500));
        let preview = read("a.rw2", &panasonic).unwrap().embedded_preview.unwrap();
        assert_eq!((preview.width, preview.orientation), (1920, 6));

        let mut fuji = b"FUJIFILMCCD-RAW 0201".to_vec();
        fuji.resize(84, 0);
        fuji.extend(1000u32.to_be_bytes());
        fuji.extend(500u32.to_be_bytes());
        place(&mut fuji, 1000, &jpeg(0xC0, 4416, 2944, Some(3), 500));
        let metadata = read("a.raf", &fuji).unwrap();
        let preview = metadata.embedded_preview.unwrap();
        assert_eq!((preview.offset, preview.orientation), (1000, 3));
        assert_eq!(metadata.width, Some(4416));
    }

    #[test]
    fn olympus_preview_is_relative_to_the_maker_note() {
        for (header, directory) in [
            (&b"OLYMPUS\0II\x03\0"[..], 12),
            (&b"OM SYSTEM\0\0\0II\x04\0"[..], 16),
        ] {
            let mut file = Tiff::new().tag(0x8769, 4, 1, 100).build(8);
            file[2..4].copy_from_slice(b"RO");
            place(
                &mut file,
                100,
                &Tiff::new().tag(0x927C, 7, 900, 200).directory(),
            );
            place(&mut file, 200, header);
            let note = Tiff::new().tag(0x2020, 13, 1, 100);
            place(&mut file, 200 + directory, &note.directory());
            let settings = Tiff::new().tag(0x0101, 4, 1, 800).tag(0x0102, 4, 1, 500);
            place(&mut file, 300, &settings.directory());
            place(&mut file, 1000, &jpeg(0xC0, 3200, 2400, None, 500));
            let preview = read("a.orf", &file).unwrap().embedded_preview.unwrap();
            assert_eq!((preview.offset, preview.width), (1000, 3200));
        }
    }

    fn media_box(kind: &[u8; 4], payload: &[u8]) -> Vec<u8> {
        let mut bytes = ((payload.len() + 8) as u32).to_be_bytes().to_vec();
        bytes.extend(kind);
        bytes.extend(payload);
        bytes
    }

    fn track(offset: u64, size: u32) -> Vec<u8> {
        let sizes = [[0; 4], size.to_be_bytes(), 1u32.to_be_bytes()].concat();
        let offsets = [&[0; 4][..], &1u32.to_be_bytes(), &offset.to_be_bytes()].concat();
        let table = [media_box(b"stsz", &sizes), media_box(b"co64", &offsets)].concat();
        let table = media_box(b"stbl", &table);
        media_box(b"trak", &media_box(b"mdia", &media_box(b"minf", &table)))
    }

    #[test]
    fn canon_movie_container_uses_the_jpeg_track() {
        let main = Tiff::new()
            .tag(0x0100, 3, 1, 6000)
            .tag(0x0101, 3, 1, 4000)
            .tag(0x0112, 3, 1, 8)
            .build(8);
        let exif = Tiff::new().tag(0x8827, 3, 1, 400).build(8);
        let canon = [
            CANON_METADATA_UUID.to_vec(),
            media_box(b"CMT1", &main),
            media_box(b"CMT2", &exif),
        ]
        .concat();
        let movie = [
            media_box(b"uuid", &canon),
            track(2000, 700),
            track(3000, 700),
        ]
        .concat();
        let mut file = media_box(b"ftyp", b"crx \0\0\0\x01crx isom");
        file.extend(media_box(b"moov", &movie));
        place(&mut file, 2000, &jpeg(0xC0, 6000, 4000, None, 700));
        place(&mut file, 3000, &[1; 700]);

        let metadata = read("IMG_0001.CR3", &file).unwrap();
        let preview = metadata.embedded_preview.unwrap();
        assert_eq!((preview.offset, preview.length), (2000, 700));
        assert_eq!((preview.width, preview.orientation), (6000, 8));
        assert_eq!((metadata.iso, metadata.height), (Some(400), Some(4000)));
    }

    #[test]
    fn orientation_follows_the_pixels_that_are_shown() {
        assert_eq!(upright_orientation(Some(6), Some(1), false), 6);
        assert_eq!(upright_orientation(Some(1), Some(6), false), 6);
        assert_eq!(upright_orientation(None, Some(6), true), 1);
        assert_eq!(upright_orientation(None, Some(3), true), 3);
        assert_eq!(upright_orientation(None, Some(99), false), 1);
        assert_eq!(upright_orientation(None, None, false), 1);
    }

    #[test]
    fn hostile_files_end_quickly_without_a_preview() {
        // A range past the end, a truncated directory and a directory that claims too many entries.
        for (offset, length) in [(1000, u32::MAX), (u32::MAX, 10), (0, 100), (8, 0)] {
            let file = Tiff::new()
                .tag(0x0201, 4, 1, offset)
                .tag(0x0202, 4, 1, length)
                .build(8);
            assert_eq!(read("a.arw", &file).unwrap().embedded_preview, None);
        }
        assert!(read("a.dng", b"II*\0\x08\0\0\0\xFF\xFF").is_some());
        assert!(read("a.dng", b"II*\0").is_some());

        // Endless chains of directories and JPEG segments stop at their limits.
        let mut chain = b"II*\0\x08\0\0\0".to_vec();
        for index in 0..4000u32 {
            let next = 8 + (index + 1) * 18;
            chain.extend(Tiff::new().tag(0x8769, 4, 1, 8).next(next).directory());
        }
        assert_eq!(read("a.pef", &chain).unwrap().embedded_preview, None);
        let mut segments = Tiff::new()
            .tag(0x0201, 4, 1, 100)
            .tag(0x0202, 4, 1, 40_000)
            .build(8);
        place(&mut segments, 100, &[0xFF, 0xD8]);
        for index in 0..9000 {
            place(&mut segments, 102 + index * 4, &[0xFF, 0xE0, 0, 2]);
        }
        segments.resize(41_000, 0);
        assert_eq!(read("a.nef", &segments).unwrap().embedded_preview, None);

        let mut boxes = media_box(b"ftyp", b"crx \0\0\0\x01");
        boxes.extend([0, 0, 0, 1]);
        boxes.extend(b"moov");
        boxes.extend(u64::MAX.to_be_bytes());
        assert_eq!(read("a.cr3", &boxes).unwrap().embedded_preview, None);
        boxes.truncate(16);
        boxes.extend(media_box(b"moov", &[0; 4096]));
        assert_eq!(read("a.cr3", &boxes).unwrap().embedded_preview, None);
    }

    #[test]
    fn every_truncation_of_a_valid_file_is_safe() {
        let mut file = Tiff::new()
            .tag(0x0112, 3, 1, 6)
            .tag(0x0201, 4, 1, 200)
            .tag(0x0202, 4, 1, 120)
            .build(8);
        place(&mut file, 200, &jpeg(0xC0, 640, 480, Some(6), 120));
        for length in 0..file.len() {
            if let Some(metadata) = read("a.arw", &file[..length]) {
                assert_eq!(metadata.embedded_preview, None, "length {length}");
            }
        }
        assert!(read("a.arw", &file).unwrap().embedded_preview.is_some());
    }

    #[test]
    fn cancellation_stops_the_walk() {
        extern "C" fn cancelled() -> bool {
            true
        }
        let file = Tiff::new().tag(0x0112, 3, 1, 6).build(8);
        let length = file.len() as u64;
        let result =
            read_camera_raw_metadata(&mut Cursor::new(file), length, "a.arw", Some(cancelled));
        assert_eq!(result, Err(ReaderPreviewError::Cancelled));
    }
}
