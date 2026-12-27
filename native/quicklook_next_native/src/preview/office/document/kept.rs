//! Word documents that stay parsed while their preview is open. Its next pages then need neither
//! the file nor the pages before them.
use std::collections::BTreeMap;
use std::sync::{Mutex, MutexGuard, PoisonError};

use super::super::super::OpenPreview;
use super::WordDocument;

/// The App shows one preview. Others may be on their way out.
const MAX_OPEN_PREVIEWS: usize = 4;
/// All kept documents together; larger ones are read again for every request. ParserHost may use
/// 512 MiB, and it still has to parse the next file.
const MAX_KEPT_BYTES: usize = 96 * 1024 * 1024;

pub(super) static KEPT_DOCUMENTS: KeptDocuments = KeptDocuments::new();

struct Kept {
    source_len: u64,
    modified_unix: i64,
    bytes: usize,
    document: WordDocument,
}

pub(super) struct KeptDocuments(Mutex<Previews>);

struct Previews {
    last_id: u64,
    open: BTreeMap<u64, Option<Kept>>,
}

impl KeptDocuments {
    pub(super) const fn new() -> Self {
        Self(Mutex::new(Previews {
            last_id: 0,
            open: BTreeMap::new(),
        }))
    }

    fn previews(&self) -> MutexGuard<'_, Previews> {
        // Nothing under this lock leaves the map half changed.
        self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// A new preview, or 0 when too many are open.
    pub(super) fn open(&self) -> u64 {
        let mut previews = self.previews();
        if previews.open.len() >= MAX_OPEN_PREVIEWS {
            return 0;
        }
        previews.last_id += 1;
        let id = previews.last_id;
        previews.open.insert(id, None);
        id
    }

    /// Ends a preview and frees its document. One that is being laid out is freed after that.
    pub(super) fn close(&self, id: u64) {
        let closed = self.previews().open.remove(&id);
        drop(closed);
    }

    /// Hands out the document of a preview unless its file has changed. It is gone until `keep`,
    /// so a second request at the same time, or one after a panic, reads the file again.
    pub(super) fn take(&self, preview: OpenPreview) -> Option<WordDocument> {
        let kept = self.previews().open.get_mut(&preview.id)?.take()?;
        let is_same =
            (kept.source_len, kept.modified_unix) == (preview.source_len, preview.modified_unix);
        is_same.then_some(kept.document)
    }

    /// Keeps the document until the next request, if the preview is still open and there is room.
    pub(super) fn keep(&self, preview: OpenPreview, document: WordDocument) {
        let bytes = document.retained_bytes();
        let mut previews = self.previews();
        let others = previews.open.iter().filter(|(id, _)| **id != preview.id);
        let taken: usize = others
            .filter_map(|(_, kept)| kept.as_ref())
            .map(|kept| kept.bytes)
            .sum();
        if taken + bytes > MAX_KEPT_BYTES {
            return;
        }
        if let Some(slot) = previews.open.get_mut(&preview.id) {
            *slot = Some(Kept {
                source_len: preview.source_len,
                modified_unix: preview.modified_unix,
                bytes,
                document,
            });
        }
    }
}
