//! Bounded reading of PDF text: all of it for search, or page by page with its places for
//! selection, and the table of contents.

mod characters;
mod cmap;
mod content;
mod document;
mod font;
mod lines;
mod outline;
mod page;
#[cfg(test)]
mod tests;

use std::io::Read;

use lopdf::Error as PdfError;
use serde::Serialize;

pub(crate) use self::document::{
    close_pdf_document, open_pdf_document, pdf_document_info, pdf_document_pages,
};
use self::document::{OpenError, PdfDocument};
use super::ReaderPreviewError;
use crate::CancelCallback;

pub(crate) const MAX_PDF_TEXT_INPUT_BYTES: u64 = 128 * 1024 * 1024;
pub(crate) const MAX_PDF_TEXT_PAGES: usize = 2_048;
const MAX_PDF_OBJECTS: usize = 250_000;
const MAX_PDF_LOAD_STREAM_BYTES: usize = 16 * 1024 * 1024;
const MAX_PDF_PAGE_DECOMPRESSED_BYTES: usize = 8 * 1024 * 1024;
const MAX_PDF_TEXT_PAGE_BYTES: usize = 64 * 1024;
const MAX_PDF_TEXT_TOTAL_BYTES: usize = 1024 * 1024;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PdfTextModel {
    status: &'static str,
    page_count: usize,
    pages: Vec<PdfTextPage>,
    truncated: bool,
    failed_pages: usize,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PdfTextPage {
    page_index: usize,
    text: String,
    truncated: bool,
}

/// The text of all pages, which is the same that `pdf_document_pages` gives for each of them.
pub(crate) fn render_pdf_text_reader<R: Read>(
    reader: R,
    source_len: u64,
    cancel_cb: Option<CancelCallback>,
) -> Result<String, ReaderPreviewError> {
    let document = match PdfDocument::load(reader, source_len, cancel_cb) {
        Ok(document) => document,
        Err(OpenError::Failed(error)) => return Err(error),
        Err(OpenError::Encrypted) => {
            return serialize(&PdfTextModel {
                status: "encrypted",
                page_count: 0,
                pages: Vec::new(),
                truncated: false,
                failed_pages: 0,
            })
        }
    };

    let page_count = document.page_count();
    let mut pages = Vec::with_capacity(page_count.min(MAX_PDF_TEXT_PAGES));
    let mut remaining_text_bytes = MAX_PDF_TEXT_TOTAL_BYTES;
    let mut truncated = page_count > MAX_PDF_TEXT_PAGES;
    let mut failed_pages = 0usize;
    for page_index in 0..page_count.min(MAX_PDF_TEXT_PAGES) {
        check_cancelled(cancel_cb)?;
        if remaining_text_bytes == 0 {
            truncated = true;
            break;
        }
        let budget = remaining_text_bytes.min(MAX_PDF_TEXT_PAGE_BYTES);
        let (text, page_truncated) = match document.page_text(page_index, budget, cancel_cb) {
            Ok((_, page)) => (page.text, page.is_truncated),
            Err(ReaderPreviewError::Cancelled) => return Err(ReaderPreviewError::Cancelled),
            Err(error) => {
                failed_pages += 1;
                (
                    String::new(),
                    matches!(error, ReaderPreviewError::LimitExceeded),
                )
            }
        };
        truncated |= page_truncated;
        // What did not fit any more ends the search text, or later pages would fill the gap.
        remaining_text_bytes = if page_truncated && budget < MAX_PDF_TEXT_PAGE_BYTES {
            0
        } else {
            remaining_text_bytes.saturating_sub(text.len())
        };
        pages.push(PdfTextPage {
            page_index,
            text,
            truncated: page_truncated,
        });
    }

    let status = if failed_pages > 0 {
        "partial"
    } else if pages.iter().any(|page| !page.text.is_empty()) {
        "ready"
    } else {
        "noText"
    };
    serialize(&PdfTextModel {
        status,
        page_count,
        pages,
        truncated,
        failed_pages,
    })
}

fn serialize<T: Serialize>(model: &T) -> Result<String, ReaderPreviewError> {
    serde_json::to_string(model).map_err(|_| ReaderPreviewError::Malformed)
}

fn check_cancelled(cancel_cb: Option<CancelCallback>) -> Result<(), ReaderPreviewError> {
    if cancel_cb.is_some_and(|callback| callback()) {
        Err(ReaderPreviewError::Cancelled)
    } else {
        Ok(())
    }
}

fn map_pdf_error(error: PdfError) -> ReaderPreviewError {
    if is_limit_error(&error) {
        ReaderPreviewError::LimitExceeded
    } else {
        ReaderPreviewError::Malformed
    }
}

fn is_limit_error(error: &PdfError) -> bool {
    matches!(
        error,
        PdfError::Decompress(lopdf::DecompressError::MemoryLimitExceeded { .. })
    )
}
