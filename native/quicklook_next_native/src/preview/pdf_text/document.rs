//! PDF documents that stay parsed while their preview is open, so that the text of a page is there
//! as soon as someone points at it.

use std::collections::BTreeMap;
use std::io::Read;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};

use lopdf::{Dictionary, Document, LoadOptions, Object, ObjectId};
use serde::Serialize;

use super::font::Fonts;
use super::lines::{PageText, TextLine};
use super::outline::{read_outline, OutlineItem};
use super::page::{read_page, PageGeometry};
use super::{
    check_cancelled, map_pdf_error, serialize, ReaderPreviewError, MAX_PDF_LOAD_STREAM_BYTES,
    MAX_PDF_OBJECTS, MAX_PDF_TEXT_INPUT_BYTES, MAX_PDF_TEXT_PAGE_BYTES,
};
use crate::CancelCallback;

/// The App shows one preview. Others may be on their way out.
const MAX_OPEN_DOCUMENTS: usize = 3;
/// What is left of one document without its pictures and fonts.
const MAX_KEPT_STREAM_BYTES: usize = 64 * 1024 * 1024;
/// More than a window can show, at a size at which text can be selected.
pub(crate) const MAX_PDF_PAGES_PER_REQUEST: u32 = 8;
/// An answer with more text than this ends early, so that it fits into one message to the App.
const MAX_PDF_TEXT_REQUEST_BYTES: usize = 256 * 1024;

static OPEN_DOCUMENTS: OpenDocuments = OpenDocuments::new();

pub(super) struct PdfDocument {
    document: Document,
    pages: Vec<ObjectId>,
    fonts: Fonts,
}

/// Why a readable file has no text to offer.
pub(super) enum OpenError {
    Encrypted,
    Failed(ReaderPreviewError),
}

impl From<ReaderPreviewError> for OpenError {
    fn from(error: ReaderPreviewError) -> Self {
        Self::Failed(error)
    }
}

impl PdfDocument {
    pub(super) fn load<R: Read>(
        reader: R,
        source_len: u64,
        cancel_cb: Option<CancelCallback>,
    ) -> Result<Self, OpenError> {
        if source_len > MAX_PDF_TEXT_INPUT_BYTES {
            return Err(ReaderPreviewError::LimitExceeded.into());
        }
        check_cancelled(cancel_cb)?;
        let options = LoadOptions::with_max_decompressed_size(MAX_PDF_LOAD_STREAM_BYTES);
        let mut document =
            Document::load_from_with_options(reader, options).map_err(map_pdf_error)?;
        check_cancelled(cancel_cb)?;
        if document.objects.len() > MAX_PDF_OBJECTS {
            return Err(ReaderPreviewError::LimitExceeded.into());
        }
        if document.is_encrypted() && document.decrypt("").is_err() {
            return Err(OpenError::Encrypted);
        }
        drop_pictures_and_fonts(&mut document);
        let pages = document.page_iter().collect();
        Ok(Self {
            document,
            pages,
            fonts: Fonts::default(),
        })
    }

    pub(super) fn page_count(&self) -> usize {
        self.pages.len()
    }

    pub(super) fn page_text(
        &self,
        index: usize,
        max_bytes: usize,
        cancel_cb: Option<CancelCallback>,
    ) -> Result<(PageGeometry, PageText), ReaderPreviewError> {
        let page = *self.pages.get(index).ok_or(ReaderPreviewError::Malformed)?;
        let geometry = PageGeometry::of(&self.document, page);
        let text = read_page(
            &self.document,
            &self.fonts,
            page,
            &geometry,
            max_bytes,
            cancel_cb,
        )?;
        Ok((geometry, text))
    }

    fn stream_bytes(&self) -> usize {
        let sizes = self.document.objects.values().map(|object| match object {
            Object::Stream(stream) => stream.content.len(),
            _ => 0,
        });
        sizes.sum()
    }
}

/// They are most of a file, and nothing here reads them.
fn drop_pictures_and_fonts(document: &mut Document) {
    let mut font_files = Vec::new();
    let mut note = |dictionary: &Dictionary| {
        for key in [b"FontFile".as_slice(), b"FontFile2", b"FontFile3"] {
            font_files.extend(dictionary.get(key).and_then(Object::as_reference));
        }
    };
    for object in document.objects.values_mut() {
        match object {
            Object::Dictionary(dictionary) => note(dictionary),
            Object::Stream(stream) => {
                let kind = stream.dict.get(b"Subtype").and_then(Object::as_name);
                if kind.is_ok_and(|kind| kind == b"Image") {
                    stream.content = Vec::new();
                }
            }
            _ => {}
        }
    }
    for id in font_files {
        if let Some(Object::Stream(stream)) = document.objects.get_mut(&id) {
            stream.content = Vec::new();
        }
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct InfoModel {
    page_count: usize,
    outline: Vec<OutlineItem>,
    is_outline_truncated: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PageModel {
    page_index: usize,
    /// In points, as the page is shown.
    width: f64,
    height: f64,
    text: String,
    lines: Vec<TextLine>,
    truncated: bool,
    failed: bool,
}

/// Parses a document and keeps it. Returns the ID for its pages, which `close_pdf_document` ends.
pub(crate) fn open_pdf_document<R: Read>(
    reader: R,
    source_len: u64,
    cancel_cb: Option<CancelCallback>,
) -> Result<u64, ReaderPreviewError> {
    let document =
        PdfDocument::load(reader, source_len, cancel_cb).map_err(|error| match error {
            OpenError::Encrypted => ReaderPreviewError::Malformed,
            OpenError::Failed(error) => error,
        })?;
    OPEN_DOCUMENTS.open(document)
}

pub(crate) fn close_pdf_document(id: u64) {
    OPEN_DOCUMENTS.close(id);
}

/// The number of pages and the table of contents, as JSON.
pub(crate) fn pdf_document_info(id: u64) -> Result<String, ReaderPreviewError> {
    let document = OPEN_DOCUMENTS.get(id)?;
    let (outline, is_outline_truncated) = read_outline(&document.document, &document.pages);
    serialize(&InfoModel {
        page_count: document.page_count(),
        outline,
        is_outline_truncated,
    })
}

/// The text of some pages and where it is, as JSON. A page that cannot be read says so. There is
/// at least one page if the first one exists, and fewer than asked for if they have much text.
pub(crate) fn pdf_document_pages(
    id: u64,
    first_page: u32,
    page_count: u32,
    cancel_cb: Option<CancelCallback>,
) -> Result<String, ReaderPreviewError> {
    if !(1..=MAX_PDF_PAGES_PER_REQUEST).contains(&page_count) {
        return Err(ReaderPreviewError::LimitExceeded);
    }
    let document = OPEN_DOCUMENTS.get(id)?;
    let first = first_page as usize;
    let last = (first + page_count as usize).min(document.page_count());
    let mut pages: Vec<PageModel> = Vec::new();
    let mut text_bytes = 0;
    for page_index in first..last {
        check_cancelled(cancel_cb)?;
        text_bytes += pages.last().map_or(0, |page| page.text.len());
        if text_bytes > MAX_PDF_TEXT_REQUEST_BYTES - MAX_PDF_TEXT_PAGE_BYTES {
            break;
        }
        pages.push(
            match document.page_text(page_index, MAX_PDF_TEXT_PAGE_BYTES, cancel_cb) {
                Ok((geometry, text)) => PageModel {
                    page_index,
                    width: hundredths(geometry.width),
                    height: hundredths(geometry.height),
                    text: text.text,
                    lines: text.lines,
                    truncated: text.is_truncated,
                    failed: false,
                },
                Err(ReaderPreviewError::Cancelled) => return Err(ReaderPreviewError::Cancelled),
                Err(_) => PageModel {
                    page_index,
                    width: 0.0,
                    height: 0.0,
                    text: String::new(),
                    lines: Vec::new(),
                    truncated: false,
                    failed: true,
                },
            },
        );
    }
    serialize(&pages)
}

fn hundredths(value: f64) -> f64 {
    (value * 100.0).round() / 100.0
}

struct OpenDocuments(Mutex<Documents>);

struct Documents {
    last_id: u64,
    open: BTreeMap<u64, Arc<PdfDocument>>,
}

impl OpenDocuments {
    const fn new() -> Self {
        Self(Mutex::new(Documents {
            last_id: 0,
            open: BTreeMap::new(),
        }))
    }

    fn documents(&self) -> MutexGuard<'_, Documents> {
        // Nothing under this lock leaves the map half changed.
        self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn open(&self, document: PdfDocument) -> Result<u64, ReaderPreviewError> {
        if document.stream_bytes() > MAX_KEPT_STREAM_BYTES {
            return Err(ReaderPreviewError::LimitExceeded);
        }
        let mut documents = self.documents();
        if documents.open.len() >= MAX_OPEN_DOCUMENTS {
            return Err(ReaderPreviewError::LimitExceeded);
        }
        documents.last_id += 1;
        let id = documents.last_id;
        documents.open.insert(id, Arc::new(document));
        Ok(id)
    }

    fn get(&self, id: u64) -> Result<Arc<PdfDocument>, ReaderPreviewError> {
        let documents = self.documents();
        let document = documents.open.get(&id).map(Arc::clone);
        document.ok_or(ReaderPreviewError::Malformed)
    }

    /// A document whose pages are being read is freed after that.
    fn close(&self, id: u64) {
        let closed = self.documents().open.remove(&id);
        drop(closed);
    }
}
