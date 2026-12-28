use std::fs;
use std::io::{Seek, SeekFrom};
use std::os::windows::io::{FromRawHandle, RawHandle};

use windows::Win32::Foundation::{DuplicateHandle, DUPLICATE_SAME_ACCESS, GENERIC_READ, HANDLE};
use windows::Win32::Storage::FileSystem::{
    GetFileSizeEx, GetFileType, ReOpenFile, FILE_FLAGS_AND_ATTRIBUTES, FILE_SHARE_READ,
    FILE_TYPE_DISK,
};

use windows::Win32::System::Threading::GetCurrentProcess;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum NativeInputError {
    InvalidHandle,
    Io,
    LengthMismatch,
}

/// Validate a caller-owned disk-file handle and reopen it for independent sequential reads.
///
/// The raw value is never wrapped in `BorrowedHandle`: Win32 validates it before any Rust type is
/// constructed with a valid-handle precondition. `ReOpenFile` returns a separately owned handle
/// with its own file position, so seeking or reading cannot move the caller's position.
pub fn reopen_borrowed_disk_file(
    raw_handle: isize,
    expected_length: u64,
) -> Result<fs::File, NativeInputError> {
    if raw_handle == 0 || raw_handle == -1 {
        return Err(NativeInputError::InvalidHandle);
    }

    let source = HANDLE(raw_handle as RawHandle);
    let mut source_length = 0i64;
    // SAFETY: Win32 validates the raw value; neither API adopts it. The size output is local.
    let source_is_disk = unsafe { GetFileType(source) } == FILE_TYPE_DISK;
    let valid_source = source_is_disk && {
        // SAFETY: source_length is a live writable i64; Win32 rejects invalid handles.
        unsafe { GetFileSizeEx(source, &mut source_length) }.is_ok()
    };
    if !valid_source || source_length < 0 {
        return Err(NativeInputError::InvalidHandle);
    }
    // SAFETY: Win32 validates source and returns a distinct owned handle; no pointer is retained.
    let reopened = unsafe {
        ReOpenFile(
            source,
            GENERIC_READ.0,
            FILE_SHARE_READ,
            FILE_FLAGS_AND_ATTRIBUTES(0),
        )
    }
    .map_err(|_| NativeInputError::Io)?;

    // SAFETY: `ReOpenFile` returned a new owning handle. Moving it into `File` gives Rust the sole
    // responsibility for closing that handle and does not transfer ownership of `source`.
    let file = unsafe { fs::File::from_raw_handle(reopened.0 as RawHandle) };
    let metadata = file.metadata().map_err(|_| NativeInputError::Io)?;
    if !metadata.is_file() {
        return Err(NativeInputError::InvalidHandle);
    }
    if source_length as u64 != expected_length || metadata.len() != expected_length {
        return Err(NativeInputError::LengthMismatch);
    }
    Ok(file)
}

/// Duplicates share a cursor. The caller lends exclusive access until the export returns.
/// Restore on failure and unwind as well as checking restoration on the success path.
pub struct ArchiveOutput {
    pub file: fs::File,
    position: Option<u64>,
}

impl ArchiveOutput {
    pub fn restore(&mut self) -> std::io::Result<()> {
        if let Some(position) = self.position {
            self.file.seek(SeekFrom::Start(position))?;
            self.position = None;
        }
        Ok(())
    }
}

impl Drop for ArchiveOutput {
    fn drop(&mut self) {
        let _ = self.restore();
    }
}

/// The App already granted this handle write access. Opening it again would require
/// permission to write to the App's directory from the write-restricted ParserHost.
pub fn duplicate_disk_file_for_output(
    raw_handle: isize,
    expected_initial_length: u64,
) -> Result<ArchiveOutput, NativeInputError> {
    if raw_handle == 0 || raw_handle == -1 {
        return Err(NativeInputError::InvalidHandle);
    }

    let source = HANDLE(raw_handle as RawHandle);
    let mut source_length = 0i64;
    // SAFETY: This query validates the raw value without adopting caller ownership.
    let source_is_disk = unsafe { GetFileType(source) } == FILE_TYPE_DISK;
    let valid_source = source_is_disk && {
        // SAFETY: source_length is a live writable i64; Win32 rejects invalid handles.
        unsafe { GetFileSizeEx(source, &mut source_length) }.is_ok()
    };
    if !valid_source || source_length < 0 {
        return Err(NativeInputError::InvalidHandle);
    }
    if source_length as u64 != expected_initial_length {
        return Err(NativeInputError::LengthMismatch);
    }

    let mut duplicate = HANDLE::default();
    // SAFETY: Both process handles refer to this process. DuplicateHandle validates
    // the source, retains its exact access mask and does not take ownership of it.
    unsafe {
        let process = GetCurrentProcess();
        DuplicateHandle(
            process,
            source,
            process,
            &mut duplicate,
            0,
            false,
            DUPLICATE_SAME_ACCESS,
        )
    }
    .map_err(|_| NativeInputError::Io)?;

    // SAFETY: The successful call created a new owned handle, closed only by this File.
    let mut file = unsafe { fs::File::from_raw_handle(duplicate.0 as RawHandle) };
    let metadata = file.metadata().map_err(|_| NativeInputError::Io)?;
    if !metadata.is_file() {
        return Err(NativeInputError::InvalidHandle);
    }
    if metadata.len() != expected_initial_length {
        return Err(NativeInputError::LengthMismatch);
    }
    let position = file.stream_position().map_err(|_| NativeInputError::Io)?;
    Ok(ArchiveOutput {
        file,
        position: Some(position),
    })
}
