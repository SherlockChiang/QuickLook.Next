//! Font facts and letter samples over borrowed Windows file handles.

use super::common::ffi_boundary;
use super::handle_preview::{preview_handle_v2, reader_preview_status, reopen_handle_input_v2};
use super::raster_packet::write_raster_packet_v2;
use crate::{
    cancel_requested, preview, CancelCallback, QL_ERROR_CANCELLED, QL_ERROR_INVALID_ARGUMENT,
};

/// Render the facts of a font from a borrowed Windows file handle.
///
/// # Safety
/// The pointer, buffer, lifetime, and ownership requirements are identical to
/// `ql_preview_text_handle`.
#[no_mangle]
pub unsafe extern "C" fn ql_preview_font_handle(
    source_handle: isize,
    expected_length: u64,
    logical_name_utf8: *const u8,
    logical_name_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_required: *mut usize,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    // SAFETY: The export forwards its caller's live HANDLE/input and disjoint writable outputs.
    ffi_boundary(|| unsafe {
        preview_handle_v2(
            source_handle,
            expected_length,
            logical_name_utf8,
            logical_name_len,
            out_buf,
            out_cap,
            out_required,
            cancel_cb,
            |mut file, logical_name, size, modified_unix| {
                preview::render_font_reader(&mut file, logical_name, size, modified_unix, cancel_cb)
                    .map_err(reader_preview_status)
            },
        )
    })
}

/// Draw letters of a font, `target_width` pixels wide, from a borrowed Windows file handle.
/// Output layout is `[width:u32 LE][height:u32 LE][premultiplied BGRA bytes]`.
///
/// # Safety
/// The pointer, buffer, lifetime, and ownership requirements are identical to
/// `ql_preview_text_handle`.
#[no_mangle]
pub unsafe extern "C" fn ql_render_font_sample_handle(
    source_handle: isize,
    expected_length: u64,
    logical_name_utf8: *const u8,
    logical_name_len: usize,
    target_width: u32,
    out_buf: *mut u8,
    out_cap: usize,
    out_required: *mut usize,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    // SAFETY: The caller lends live HANDLE/input ranges and disjoint exclusive output/scalar storage.
    ffi_boundary(|| unsafe {
        if out_required.is_null() {
            return QL_ERROR_INVALID_ARGUMENT;
        }
        *out_required = 0;
        if out_buf.is_null() && out_cap != 0 {
            return QL_ERROR_INVALID_ARGUMENT;
        }
        if target_width == 0 || target_width > preview::MAX_FONT_SAMPLE_WIDTH {
            return QL_ERROR_INVALID_ARGUMENT;
        }
        let (mut file, _, _, _) = match reopen_handle_input_v2(
            source_handle,
            expected_length,
            logical_name_utf8,
            logical_name_len,
            cancel_cb,
        ) {
            Ok(input) => input,
            Err(status) => return status,
        };
        let (width, height, bgra) = match preview::render_font_sample_bgra_reader(
            &mut file,
            expected_length,
            target_width,
            cancel_cb,
        ) {
            Ok(image) => image,
            Err(error) => return reader_preview_status(error),
        };
        if cancel_requested(cancel_cb) {
            return QL_ERROR_CANCELLED;
        }
        write_raster_packet_v2(width, height, &bgra, out_buf, out_cap, out_required)
    })
}

#[cfg(test)]
mod tests {
    use super::{ql_preview_font_handle, ql_render_font_sample_handle};
    use crate::preview::MAX_FONT_SAMPLE_WIDTH;
    use crate::{QL_ERROR_CANCELLED, QL_ERROR_INVALID_ARGUMENT, QL_ERROR_INVALID_HANDLE};

    extern "C" fn cancelled() -> bool {
        true
    }

    #[test]
    fn font_handle_exports_check_their_arguments_before_the_handle() {
        let mut required = usize::MAX;
        // SAFETY: required is aligned/writable; every call is rejected before it reads its inputs.
        unsafe {
            let status = ql_preview_font_handle(
                0,
                0,
                std::ptr::null(),
                0,
                std::ptr::null_mut(),
                0,
                &mut required,
                Some(cancelled),
            );
            assert_eq!(status, QL_ERROR_CANCELLED);
            assert_eq!(required, 0);
        }

        let name = b"sample.ttf";
        let mut sample = |width: u32, out_cap: usize, cancel| {
            // SAFETY: name outlives the call, and no output is written for a rejected call.
            unsafe {
                ql_render_font_sample_handle(
                    0,
                    0,
                    name.as_ptr(),
                    name.len(),
                    width,
                    std::ptr::null_mut(),
                    out_cap,
                    &mut required,
                    cancel,
                )
            }
        };
        assert_eq!(sample(0, 0, None), QL_ERROR_INVALID_ARGUMENT);
        assert_eq!(
            sample(MAX_FONT_SAMPLE_WIDTH + 1, 0, None),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(sample(640, 1, None), QL_ERROR_INVALID_ARGUMENT);
        assert_eq!(sample(640, 0, Some(cancelled)), QL_ERROR_CANCELLED);
        assert_eq!(sample(640, 0, None), QL_ERROR_INVALID_HANDLE);
    }
}
