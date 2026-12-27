//! Lifetime of an Office preview whose pages arrive over several calls.

use super::common::ffi_void_boundary;
use crate::preview;

/// Starts a preview whose Word document may stay parsed between calls to
/// `ql_preview_office_pages_handle`. Returns its ID for those calls, or 0 when too many previews
/// are open; the pages are the same without one, only slower. End it with
/// `ql_close_office_pages`.
#[no_mangle]
pub extern "C" fn ql_open_office_pages() -> u64 {
    let mut open_pages = 0;
    ffi_void_boundary(|| open_pages = preview::open_office_pages());
    open_pages
}

/// Ends the preview and frees what it kept. Unknown IDs are ignored, and pages may still be on
/// their way on another thread.
#[no_mangle]
pub extern "C" fn ql_close_office_pages(open_pages: u64) {
    ffi_void_boundary(|| preview::close_office_pages(open_pages));
}

#[cfg(test)]
mod tests {
    use super::{ql_close_office_pages, ql_open_office_pages};

    #[test]
    fn office_page_previews_have_ids_of_their_own() {
        let (first, second) = (ql_open_office_pages(), ql_open_office_pages());
        assert_ne!(first, 0);
        assert_ne!(second, 0);
        assert_ne!(first, second);
        for id in [first, second, second, 0, u64::MAX] {
            ql_close_office_pages(id);
        }
    }
}
