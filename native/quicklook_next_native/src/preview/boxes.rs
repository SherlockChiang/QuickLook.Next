//! Budgeted random access to large files, and the box structure of MP4, MOV and CR3 files.

use std::io::{ErrorKind, Read, Seek, SeekFrom};

use super::bounded::preview_cancelled;
use super::common::{read_u32_be, read_u64_be};
use super::types::ReaderPreviewError;

pub(super) const MAX_READ_BYTES: usize = 256 * 1024;
const MAX_BOXES: usize = 128;

pub(super) type Cancel = Option<extern "C" fn() -> bool>;
pub(super) type Outcome<T> = Result<T, ReaderPreviewError>;

pub(super) struct Source<'a, R> {
    reader: &'a mut R,
    pub(super) length: u64,
    reads_left: u32,
    cancel: Cancel,
}

impl<'a, R: Read + Seek> Source<'a, R> {
    pub(super) fn new(reader: &'a mut R, length: u64, reads: u32, cancel: Cancel) -> Self {
        Self {
            reader,
            length,
            reads_left: reads,
            cancel,
        }
    }

    /// Up to `len` bytes; short at the end of the file and empty once the read budget is spent.
    pub(super) fn read(&mut self, offset: u64, len: usize) -> Outcome<Vec<u8>> {
        if preview_cancelled(self.cancel) {
            return Err(ReaderPreviewError::Cancelled);
        }
        let available = self.length.saturating_sub(offset);
        let len = (len.min(MAX_READ_BYTES) as u64).min(available) as usize;
        if len == 0 || self.reads_left == 0 {
            return Ok(Vec::new());
        }
        self.reads_left -= 1;
        self.reader
            .seek(SeekFrom::Start(offset))
            .map_err(|_| ReaderPreviewError::Io)?;
        let mut bytes = vec![0u8; len];
        match self.reader.read_exact(&mut bytes) {
            Ok(()) => Ok(bytes),
            Err(error) if error.kind() == ErrorKind::UnexpectedEof => {
                Err(ReaderPreviewError::LengthMismatch)
            }
            Err(_) => Err(ReaderPreviewError::Io),
        }
    }
}

pub(super) struct MediaBox {
    pub(super) kind: [u8; 4],
    pub(super) start: u64,
    pub(super) end: u64,
}

/// The boxes directly inside a range. A box that claims more than its parent ends the list.
pub(super) fn read_boxes<R: Read + Seek>(
    source: &mut Source<R>,
    mut offset: u64,
    end: u64,
) -> Outcome<Vec<MediaBox>> {
    let mut boxes = Vec::new();
    while offset < end && boxes.len() < MAX_BOXES {
        let header = source.read(offset, 16)?;
        let (Some(size), Some(kind)) = (read_u32_be(&header, 0), header.get(4..8)) else {
            break;
        };
        let (header_size, size) = match size {
            0 => (8, end - offset),
            1 => (16, read_u64_be(&header, 8).unwrap_or(0)),
            size => (8, u64::from(size)),
        };
        let Some(next) = offset.checked_add(size).filter(|next| *next <= end) else {
            break;
        };
        if size < header_size {
            break;
        }
        boxes.push(MediaBox {
            kind: kind.try_into().unwrap_or_default(),
            start: offset + header_size,
            end: next,
        });
        offset = next;
    }
    Ok(boxes)
}
