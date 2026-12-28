//! PDF documents that stay open for text selection and the table of contents.

use super::common::{ffi_boundary, ffi_void_boundary, write_v2_out};
use super::handle_preview::{reader_preview_status, reopen_handle_input_v2};
use crate::{
    cancel_requested, preview, CancelCallback, QL_ERROR_CANCELLED, QL_ERROR_INVALID_ARGUMENT, QL_OK,
};

/// Parses a PDF from a borrowed Windows file handle and keeps it, without its pictures and fonts.
/// `out_document` receives the ID for the other calls, or 0 on failure. End it with
/// `ql_close_pdf_document`.
///
/// # Safety
/// `source_handle` must be a valid borrowed disk-file HANDLE whose length is
/// `expected_length`; `logical_name_utf8` must be readable for `logical_name_len` bytes, and
/// `out_document` must be exclusively writable. The caller retains ownership of the source
/// HANDLE, which nothing uses after this call.
#[no_mangle]
pub unsafe extern "C" fn ql_open_pdf_document_handle(
    source_handle: isize,
    expected_length: u64,
    logical_name_utf8: *const u8,
    logical_name_len: usize,
    out_document: *mut u64,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    ffi_boundary(|| {
        if out_document.is_null() {
            return QL_ERROR_INVALID_ARGUMENT;
        }
        // SAFETY: The caller supplies an aligned writable scalar, checked non-null above.
        unsafe { *out_document = 0 };
        // SAFETY: The caller lends live input/HANDLE for this call; reopening creates an owned file.
        let input = unsafe {
            reopen_handle_input_v2(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                cancel_cb,
            )
        };
        let file = match input {
            Ok((file, ..)) => file,
            Err(status) => return status,
        };
        match preview::open_pdf_document(file, expected_length, cancel_cb) {
            Ok(document) => {
                // SAFETY: Checked non-null above, and still exclusive to this call.
                unsafe { *out_document = document };
                QL_OK
            }
            Err(error) => reader_preview_status(error),
        }
    })
}

/// The number of pages and the table of contents of an open document, as JSON.
///
/// # Safety
/// `out_required` must be writable, and a non-null `out_buf` must be writable for `out_cap`
/// bytes. The two must not overlap.
#[no_mangle]
pub unsafe extern "C" fn ql_pdf_document_info(
    document: u64,
    out_buf: *mut u8,
    out_cap: usize,
    out_required: *mut usize,
) -> i32 {
    // SAFETY: The export forwards its caller's disjoint writable outputs.
    ffi_boundary(|| unsafe {
        document_json(out_buf, out_cap, out_required, None, || {
            preview::pdf_document_info(document)
        })
    })
}

/// The text of `page_count` pages from the 0-based `first_page` on and where it is, as JSON.
/// There may be fewer pages at the end of the document.
///
/// # Safety
/// The outputs have the requirements of `ql_pdf_document_info`.
#[no_mangle]
pub unsafe extern "C" fn ql_pdf_document_pages(
    document: u64,
    first_page: u32,
    page_count: u32,
    out_buf: *mut u8,
    out_cap: usize,
    out_required: *mut usize,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    // SAFETY: The export forwards its caller's disjoint writable outputs.
    ffi_boundary(|| unsafe {
        document_json(out_buf, out_cap, out_required, cancel_cb, || {
            preview::pdf_document_pages(document, first_page, page_count, cancel_cb)
        })
    })
}

/// Ends the document and frees it. Unknown IDs are ignored, and pages may still be on their way on
/// another thread.
#[no_mangle]
pub extern "C" fn ql_close_pdf_document(document: u64) {
    ffi_void_boundary(|| preview::close_pdf_document(document));
}

/// # Safety
/// The outputs have the requirements of `ql_pdf_document_info`. The caller must contain this
/// function in `ffi_boundary`.
unsafe fn document_json(
    out_buf: *mut u8,
    out_cap: usize,
    out_required: *mut usize,
    cancel_cb: Option<CancelCallback>,
    render: impl FnOnce() -> Result<String, preview::ReaderPreviewError>,
) -> i32 {
    if out_required.is_null() {
        return QL_ERROR_INVALID_ARGUMENT;
    }
    // SAFETY: The caller supplies an aligned writable scalar, checked non-null above.
    unsafe { *out_required = 0 };
    if out_buf.is_null() && out_cap != 0 {
        return QL_ERROR_INVALID_ARGUMENT;
    }
    if cancel_requested(cancel_cb) {
        return QL_ERROR_CANCELLED;
    }
    match render() {
        // SAFETY: The outputs are exclusive and disjoint; the JSON is separately Rust-owned.
        Ok(json) => unsafe { write_v2_out(json.as_bytes(), out_buf, out_cap, out_required) },
        Err(error) => reader_preview_status(error),
    }
}

#[cfg(test)]
mod tests;
